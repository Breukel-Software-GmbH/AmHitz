using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AmHitz.Server.Internal;

/// <summary>
/// Side of the print clients: pairing, device token and the course of a job. Order for each job: accept, load the file,
/// start, acknowledge. The start is allowed only once per job; so neither a crash nor a repetition leads to an unnoticed
/// second copy.
/// </summary>
internal sealed class DeviceService(
    HostAccess host,
    FileStore files,
    Activity activity,
    PairingCodes codes,
    IOptions<AmHitzServerOptions> options,
    TimeProvider time,
    ILogger<DeviceService> logger)
{
    private const int MaxPrinters = 50;
    private const int MaxPrinterName = 200;
    private const int MaxAttempts = 3;
    private static readonly TimeSpan LastSeenInterval = TimeSpan.FromMinutes(5);

    private DateTime Now => time.GetUtcNow().UtcDateTime;

    /// <param name="origin">Address of the caller, to slow down guessing codes.</param>
    public async Task<PairingResponse> PairAsync(PairingRequest request, string origin, CancellationToken ct)
    {
        // Counted before anything else, so that simultaneous attempts cannot pass the limit together.
        if (codes.CountAttempt(origin) is not { } attempt)
            throw new AmHitzException(ErrorCode.TooManyPairingAttempts);

        try
        {
            var response = await RedeemAsync(request, ct);
            codes.Withdraw(origin, attempt);
            return response;
        }
        catch (Exception ex) when (ex is not AmHitzException { Code: ErrorCode.PairingCodeInvalid })
        {
            codes.Withdraw(origin, attempt);
            throw;
        }
    }

    private async Task<PairingResponse> RedeemAsync(PairingRequest request, CancellationToken ct)
    {
        var name = AmHitzText.Clean(request.DeviceName, 100);
        if (name.Length == 0 || request.InstallationId == Guid.Empty)
            throw new AmHitzException(ErrorCode.InvalidRequest);
        // Before the code is used up.
        await host.EnsureAllowedAsync(AmHitzOperation.Pair, ct);

        if (codes.Redeem(request.Code ?? string.Empty) is not { } user)
            throw new AmHitzException(ErrorCode.PairingCodeInvalid);

        var identity = user.Identity;
        if (!await host.IsActiveAsync(identity, ct))
            throw new AmHitzException(ErrorCode.UserInactive);

        var token = Tokens.Create();
        PrintDevice? device = null;
        for (var attempt = 1; device is null; attempt++)
        {
            try
            {
                device = await SaveDeviceAsync(request, name, identity, token, ct);
            }
            catch (DbUpdateException) when (attempt < MaxAttempts)
            {
                // Two pairings of the same installation at once: the unique index lets only one create the entry. The
                // other one renews it, as if it had come later. The same applies if the token has just been renewed.
                // Any other cause fails again.
            }
        }

        logger.LogInformation("AmHitz: device {DeviceId} paired.", device.Id);
        activity.RaiseChanged(device.GroupId);
        return new PairingResponse(device.Id, token, device.TokenExpiresAt, user.DisplayName, user.GroupName,
            options.Value.PollIntervalSeconds, PrintContract.Version);
    }

    /// <summary>Pairing the same installation again renews the entry; the old token stops working.</summary>
    private async Task<PrintDevice> SaveDeviceAsync(
        PairingRequest request, string name, AmHitzIdentity identity, string token, CancellationToken ct)
    {
        await using var db = await host.OpenAsync(ct);
        var device = await db.Devices.AsTracking().FirstOrDefaultAsync(d => d.GroupId == identity.GroupId
            && d.UserId == identity.UserId && d.InstallationId == request.InstallationId, ct);
        if (device is null)
        {
            device = new PrintDevice
            {
                GroupId = identity.GroupId,
                UserId = identity.UserId,
                InstallationId = request.InstallationId,
                CreatedAt = Now,
            };
            db.Devices.Add(device);
        }

        device.Name = name;
        device.Platform = AmHitzText.Clean(request.Platform, 40);
        device.ClientVersion = AmHitzText.Clean(request.ClientVersion, 40);
        device.TokenHash = Tokens.Hash(token);
        device.TokenExpiresAt = Now.AddDays(options.Value.DeviceTokenDays);
        device.NextTokenHash = null;
        device.NextTokenExpiresAt = null;
        device.RevokedAt = null;
        await db.SaveAsync(ct);
        return device;
    }

    /// <summary>Id of the device as long as token, user and group are valid.</summary>
    public async Task<Guid?> AuthenticateAsync(string token, CancellationToken ct)
    {
        var hash = Tokens.Hash(token);
        return await RepeatAsync(() => AuthenticateOnceAsync(hash, ct));
    }

    private async Task<Guid?> AuthenticateOnceAsync(string hash, CancellationToken ct)
    {
        var now = Now;
        await using var db = await host.OpenAsync(ct);
        var device = await db.Devices.AsTracking().FirstOrDefaultAsync(d => d.RevokedAt == null
            && (d.TokenHash == hash && d.TokenExpiresAt > now || d.NextTokenHash == hash && d.NextTokenExpiresAt > now), ct);
        if (device is null || !await host.IsActiveAsync(JobRules.Owner(device), ct))
            return null;

        if (device.TokenHash != hash && await host.IsAllowedAsync(AmHitzOperation.UpdateDevice, ct))
        {
            // The client provably knows the new token; only now does the old one stop working.
            device.TokenHash = hash;
            device.TokenExpiresAt = device.NextTokenExpiresAt ?? device.TokenExpiresAt;
            device.NextTokenHash = null;
            device.NextTokenExpiresAt = null;
            await db.SaveAsync(ct);
        }

        return device.Id;
    }

    /// <param name="current">Token of the caller. If another one applies by now, the device was paired again, and the
    /// caller gets no successor.</param>
    public async Task<DeviceTokenResponse> RenewTokenAsync(Guid deviceId, string current, CancellationToken ct)
    {
        await host.EnsureAllowedAsync(AmHitzOperation.UpdateDevice, ct);
        var hash = Tokens.Hash(current);
        return await RepeatAsync(async () =>
        {
            await using var db = await host.OpenAsync(ct);
            var device = await FindAsync(db.Devices.AsTracking(), deviceId, ct);
            if (device.TokenHash != hash)
                throw new AmHitzException(ErrorCode.DeviceTokenInvalid);

            var token = Tokens.Create();
            var expires = Now.AddDays(options.Value.DeviceTokenDays);
            device.NextTokenHash = Tokens.Hash(token);
            device.NextTokenExpiresAt = expires;
            await db.SaveAsync(ct);
            return new DeviceTokenResponse(token, expires);
        });
    }

    /// <summary>Regular poll. It also shows that the device is active.</summary>
    public async Task<JobListResponse> GetJobsAsync(Guid deviceId, CancellationToken ct)
    {
        await using var db = await host.OpenAsync(ct);
        var device = await FindAsync(db.Devices.AsNoTracking(), deviceId, ct);
        var now = Now;

        if ((device.LastSeenAt is not { } seen || now - seen >= LastSeenInterval)
            && await host.IsAllowedAsync(AmHitzOperation.UpdateDevice, ct))
        {
            await db.Devices.Where(d => d.Id == deviceId).ExecuteUpdateAsync(s => s.SetProperty(d => d.LastSeenAt, now), ct);
        }

        var jobs = await db.Jobs.AsNoTracking()
            .Where(JobRules.IsOpenInDatabase)
            .Where(j => j.DeviceId == deviceId)
            .OrderBy(j => j.CreatedAt)
            .ToListAsync(ct);
        activity.RecordPoll(deviceId, device.GroupId);

        return new JobListResponse(
            options.Value.PollIntervalSeconds,
            device.TokenExpiresAt,
            PrintContract.Version,
            jobs
                .Where(j => JobRules.End(j, now, options.Value, files.Exists) is null)
                .Select(j => new PendingJob(j.Id, j.Title, j.Printer, j.Status, j.FileSize, j.FileSha256, j.ExpiresAt, j.PrintRunId))
                .ToList());
    }

    public async Task SetPrintersAsync(Guid deviceId, IReadOnlyList<PrinterShare> printers, CancellationToken ct)
    {
        if (printers.Count > MaxPrinters
            || printers.Any(p => p is null || string.IsNullOrWhiteSpace(p.Name) || p.Name.Length > MaxPrinterName || !Enum.IsDefined(p.Sharing))
            || printers.DistinctBy(p => p.Name).Count() != printers.Count)
        {
            throw new AmHitzException(ErrorCode.InvalidRequest);
        }

        await host.EnsureAllowedAsync(AmHitzOperation.UpdateDevice, ct);
        var json = JsonSerializer.Serialize(printers, PrintContract.Json);
        var changedGroup = await RepeatAsync(async () =>
        {
            await using var db = await host.OpenAsync(ct);
            var device = await FindAsync(db.Devices.AsTracking(), deviceId, ct);
            if (device.PrintersJson == json)
                return null;

            device.PrintersJson = json;
            await db.SaveAsync(ct);
            return device.GroupId;
        });
        if (changedGroup is not null)
            activity.RaiseChanged(changedGroup);
    }

    /// <summary>
    /// Accepts the job and releases the file for one download. If the download breaks off, the client gets a new token
    /// with another call; the number of attempts is limited.
    /// </summary>
    public async Task<DownloadGrant> AcceptAsync(Guid deviceId, Guid jobId, CancellationToken ct)
    {
        var token = Tokens.Create();
        var expires = Now.AddSeconds(options.Value.DownloadTokenSeconds);
        await ChangeAsync(deviceId, jobId, (device, job) =>
        {
            if (EnsureOpen(job) is { } refused)
                return refused;
            if (job.PrintRunId is not null)
                return new AmHitzException(ErrorCode.AlreadyStarted);

            // The sharing may have been withdrawn since the request.
            if (!JobRules.MayPrint(device, job.Printer, new AmHitzIdentity(job.UserId, job.GroupId)))
                return Fail(job, JobFailureReason.PrinterNotShared, ErrorCode.PrinterNotShared);
            if (job.DownloadAttempts >= options.Value.MaxDownloadAttempts)
                return Fail(job, JobFailureReason.TooManyDownloads, ErrorCode.TooManyDownloads);

            job.Status = JobStatus.Accepted;
            job.AcceptedAt ??= Now;
            job.DownloadAttempts++;
            job.DownloadTokenHash = Tokens.Hash(token);
            job.DownloadTokenExpiresAt = expires;
            return null;
        }, ct);
        return new DownloadGrant(token, expires);
    }

    /// <summary>Uses up the download token. It is valid for exactly this job and device, and only once.</summary>
    public async Task<FileStream> OpenFileAsync(Guid deviceId, Guid jobId, string downloadToken, CancellationToken ct)
    {
        var hash = Tokens.Hash(downloadToken);
        var job = await ChangeAsync(deviceId, jobId, (_, job) =>
        {
            if (EnsureOpen(job) is { } refused)
                return refused;
            if (job.DownloadTokenHash != hash || job.DownloadTokenExpiresAt <= Now)
                return new AmHitzException(ErrorCode.DownloadTokenInvalid);

            job.DownloadTokenHash = null;
            job.DownloadTokenExpiresAt = null;
            return null;
        }, ct);
        return files.OpenRead(job.FileName) ?? throw new AmHitzException(ErrorCode.FileMissing);
    }

    /// <summary>
    /// Must succeed immediately before the handover to the printer. The client stores the id locally before; after a
    /// lost answer it repeats the call with the same id.
    /// </summary>
    public Task StartAsync(Guid deviceId, Guid jobId, StartRequest start, CancellationToken ct)
        => ChangeAsync(deviceId, jobId, (_, job) =>
        {
            if (start.PrintRunId == Guid.Empty)
                return new AmHitzException(ErrorCode.InvalidRequest);
            if (EnsureOpen(job) is { } refused)
                return refused;
            if (job.PrintRunId is { } existing)
                return existing == start.PrintRunId ? null : new AmHitzException(ErrorCode.AlreadyStarted);
            if (!string.Equals(start.Sha256, job.FileSha256, StringComparison.OrdinalIgnoreCase))
                return new AmHitzException(ErrorCode.ChecksumMismatch);

            job.PrintRunId = start.PrintRunId;
            job.StartedAt = Now;
            job.Status = JobStatus.Started;
            return null;
        }, ct);

    /// <summary>
    /// Final answer. Repetitions with the same result are allowed, and so is a late answer to a job whose outcome
    /// already counts as unknown.
    /// </summary>
    public Task AcknowledgeAsync(Guid deviceId, Guid jobId, ReceiptRequest receipt, CancellationToken ct)
        => ChangeAsync(deviceId, jobId, (_, job) =>
        {
            var status = receipt.HandedOver ? JobStatus.HandedOver : JobStatus.Failed;
            if (job.PrintRunId != receipt.PrintRunId)
                return new AmHitzException(ErrorCode.ReceiptMismatch);
            if (receipt.HandedOver && job.PrintRunId is null)
                return new AmHitzException(ErrorCode.NotStarted);
            if (job.AcknowledgedAt is not null)
                return job.Status == status ? null : new AmHitzException(ErrorCode.ReceiptMismatch);
            if (!JobRules.IsOpen(job) && job.PrintRunId is null)
                return new AmHitzException(ErrorCode.AlreadyFinished);

            if (receipt.HandedOver)
                JobRules.Finish(job, status, null, Now);
            else
                JobRules.Finish(job, status, receipt.Reason ?? JobFailureReason.Other, Now, receipt.Detail);
            job.AcknowledgedAt = Now;
            return null;
        }, ct);

    /// <summary>Removes the pairing. The token stops working at once; jobs that have not been started fail.</summary>
    /// <param name="owner">Requires that the device belongs to this user.</param>
    public async Task RevokeAsync(Guid deviceId, AmHitzIdentity? owner, CancellationToken ct)
    {
        await host.EnsureAllowedAsync(AmHitzOperation.RevokeDevice, ct);
        var (groupId, open) = await RepeatAsync(async () =>
        {
            await using var db = await host.OpenAsync(ct);
            var device = await db.Devices.AsTracking().FirstOrDefaultAsync(d => d.Id == deviceId && d.RevokedAt == null, ct);
            if (device is null || owner is not null && JobRules.Owner(device) != owner)
                throw new AmHitzException(ErrorCode.DeviceNotFound);

            device.RevokedAt = Now;
            device.TokenHash = string.Empty;
            device.NextTokenHash = null;
            device.NextTokenExpiresAt = null;
            device.PrintersJson = "[]";
            await db.SaveAsync(ct);
            activity.Forget(deviceId);
            logger.LogInformation("AmHitz: device {DeviceId} revoked.", deviceId);

            return (device.GroupId, await db.Jobs.AsNoTracking()
                .Where(JobRules.IsOpenInDatabase)
                .Where(j => j.DeviceId == deviceId && j.PrintRunId == null)
                .Select(j => j.Id)
                .ToListAsync(ct));
        });

        foreach (var jobId in open)
        {
            await ChangeAsync(deviceId, jobId, (_, job) =>
            {
                if (JobRules.IsOpen(job) && job.PrintRunId is null)
                    JobRules.Finish(job, JobStatus.Failed, JobFailureReason.DeviceRemoved, Now);
                return null;
            }, ct, AmHitzOperation.RevokeDevice);
        }

        activity.RaiseChanged(groupId);
    }

    /// <summary>
    /// Changes the job in one step. The status fields are concurrency tokens: if another call was faster, the decision
    /// is made again with the new state. A refusal may finish the job; that is stored as well.
    /// </summary>
    private async Task<PrintJob> ChangeAsync(Guid deviceId, Guid jobId, Func<PrintDevice, PrintJob, AmHitzException?> change,
        CancellationToken ct, AmHitzOperation operation = AmHitzOperation.ProcessJob)
    {
        await host.EnsureAllowedAsync(operation, ct);
        for (var attempt = 1; ; attempt++)
        {
            await using var db = await host.OpenAsync(ct);
            var device = await FindAsync(db.Devices.AsNoTracking(), deviceId, ct);
            var job = await db.Jobs.AsTracking().FirstOrDefaultAsync(j => j.Id == jobId && j.DeviceId == deviceId, ct)
                ?? throw new AmHitzException(ErrorCode.JobNotFound);

            var refused = change(device, job);
            bool changed;
            try
            {
                changed = await db.SaveAsync(ct) > 0;
            }
            catch (DbUpdateConcurrencyException) when (attempt < MaxAttempts)
            {
                continue;
            }
            catch (DbUpdateConcurrencyException)
            {
                throw new AmHitzException(ErrorCode.ConcurrentChange);
            }

            if (changed)
            {
                if (!JobRules.IsOpen(job))
                    files.Delete(job.FileName);
                activity.RaiseChanged(job.GroupId);
            }

            return refused is null ? job : throw refused;
        }
    }

    /// <summary>
    /// Changes of a device. The hashes of its tokens are concurrency tokens: if another call was faster, the decision is
    /// made again with the new state.
    /// </summary>
    private static async Task<T> RepeatAsync<T>(Func<Task<T>> change)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await change();
            }
            catch (DbUpdateConcurrencyException) when (attempt < MaxAttempts)
            {
            }
            catch (DbUpdateConcurrencyException)
            {
                throw new AmHitzException(ErrorCode.ConcurrentChange);
            }
        }
    }

    /// <summary>The device may have been deleted between authentication and call.</summary>
    private static async Task<PrintDevice> FindAsync(IQueryable<PrintDevice> devices, Guid id, CancellationToken ct)
        => await devices.FirstOrDefaultAsync(d => d.Id == id, ct) ?? throw new AmHitzException(ErrorCode.DeviceNotFound);

    private AmHitzException? EnsureOpen(PrintJob job)
    {
        if (!JobRules.IsOpen(job))
            return new AmHitzException(ErrorCode.AlreadyFinished);
        if (JobRules.End(job, Now, options.Value, files.Exists) is not { } end)
            return null;

        JobRules.Finish(job, end.Status, end.Reason, Now);
        return new AmHitzException(end.Reason switch
        {
            JobFailureReason.OutcomeUnknown => ErrorCode.OutcomeUnknown,
            JobFailureReason.FileMissing => ErrorCode.FileMissing,
            _ => ErrorCode.JobExpired,
        });
    }

    private AmHitzException Fail(PrintJob job, JobFailureReason reason, ErrorCode code)
    {
        JobRules.Finish(job, JobStatus.Failed, reason, Now);
        return new AmHitzException(code);
    }
}
