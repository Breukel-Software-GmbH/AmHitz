using System.Collections.Concurrent;
using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace AmHitz.Server.Internal;

/// <summary>Side of the users: printers, jobs, pairing codes and devices.</summary>
internal sealed class PrintService(
    HostAccess host,
    FileStore files,
    Activity activity,
    PairingCodes codes,
    DeviceService devices,
    IServiceProvider services,
    IOptions<AmHitzServerOptions> options,
    TimeProvider time) : IPrintService, IPrintDevices
{
    private const int ShownJobs = 50;

    /// <summary>Jobs that are being created, with their device. They count towards the limit of open jobs.</summary>
    private readonly ConcurrentDictionary<Guid, Guid> _creating = new();
    private readonly SemaphoreSlim _counting = new(1, 1);

    private DateTime Now => time.GetUtcNow().UtcDateTime;

    public async Task<IReadOnlyList<PrintTarget>> GetTargetsAsync(AmHitzIdentity user, CancellationToken ct = default)
    {
        var now = Now;
        List<PrintDevice> candidates;
        await using (var db = await host.OpenAsync(ct))
        {
            candidates = await db.Devices.AsNoTracking()
                .Where(d => d.GroupId == user.GroupId && d.RevokedAt == null && d.TokenExpiresAt > now)
                .ToListAsync(ct);
        }

        candidates = candidates.Where(d => activity.IsActive(d.Id)).ToList();
        var active = await host.GetActiveAsync(candidates.Select(JobRules.Owner).Distinct().ToList(), ct);
        return candidates
            .Where(d => active.Contains(JobRules.Owner(d)))
            .SelectMany(d => JobRules.Printers(d)
                .Where(p => JobRules.MayPrint(d, p, user))
                .Select(p => new PrintTarget(d.Id, d.Name, p.Name, d.UserId == user.UserId)))
            .OrderByDescending(t => t.IsOwn)
            .ThenBy(t => t.DeviceName, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(t => t.Printer, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    public async Task<IReadOnlyList<PrintJobInfo>> GetJobsAsync(AmHitzIdentity user, CancellationToken ct = default)
    {
        await using var db = await host.OpenAsync(ct);
        var jobs = await db.Jobs.AsNoTracking()
            .Where(j => j.GroupId == user.GroupId && j.UserId == user.UserId)
            .OrderByDescending(j => j.CreatedAt)
            .Take(ShownJobs)
            .ToListAsync(ct);
        return jobs.Select(ToInfo).ToList();
    }

    public Task<PrintJobInfo> PrintAsync(AmHitzUser user, PrintRequest request, Func<Stream, CancellationToken, Task> writePdf,
        CancellationToken ct = default)
        => CreateJobAsync(user, request, PrintJobSource.Application,
            _ => files.SaveAsync(writePdf, options.Value.MaxStorageBytes, ct), ct);

    public Task<PrintJobInfo> PrintUploadAsync(AmHitzUser user, PrintRequest request, Stream pdf, CancellationToken ct = default)
        => CreateJobAsync(user, request, PrintJobSource.Upload, async _ =>
        {
            var inspector = services.GetService<IPdfInspector>();
            if (inspector is null && !options.Value.AllowUninspectedUploads)
                throw new AmHitzException(ErrorCode.UploadsDisabled);

            var file = await files.SaveAsync((target, c) => pdf.CopyToAsync(target, c), options.Value.MaxUploadBytes, ct);
            try
            {
                if (inspector is not null)
                    await InspectAsync(inspector, file, ct);
                return file;
            }
            catch
            {
                files.Delete(file.Name);
                throw;
            }
        }, ct);

    public Task<PrintJobInfo> PrintTestPageAsync(AmHitzUser user, PrintRequest request, CancellationToken ct = default)
        => CreateJobAsync(user, string.IsNullOrWhiteSpace(request.Title) ? request with { Title = ServerText.Get("TestPage") } : request,
            PrintJobSource.TestPage, device => files.SaveAsync(
                (target, c) => target.WriteAsync(TestPage.Create(request.Printer, device.Name, time.GetLocalNow()), c).AsTask(),
                options.Value.MaxStorageBytes, ct), ct);

    public async Task<PairingCode> CreatePairingCodeAsync(AmHitzUser user, CancellationToken ct = default)
    {
        await host.EnsureAllowedAsync(AmHitzOperation.CreatePairingCode, ct);
        return codes.Create(user);
    }

    public async Task<IReadOnlyList<PrintDeviceInfo>> GetDevicesAsync(AmHitzIdentity user, CancellationToken ct = default)
    {
        await using var db = await host.OpenAsync(ct);
        var own = await db.Devices.AsNoTracking()
            .Where(d => d.GroupId == user.GroupId && d.UserId == user.UserId && d.RevokedAt == null)
            .OrderBy(d => d.Name)
            .ToListAsync(ct);
        return own.Select(d => new PrintDeviceInfo(d.Id, d.Name, d.Platform, d.ClientVersion, activity.IsActive(d.Id),
            activity.LastPoll(d.Id) ?? d.LastSeenAt, d.TokenExpiresAt, JobRules.Printers(d))).ToList();
    }

    public Task RevokeAsync(AmHitzIdentity owner, Guid deviceId, CancellationToken ct = default)
        => devices.RevokeAsync(deviceId, owner, ct);

    private async Task<PrintJobInfo> CreateJobAsync(AmHitzUser user, PrintRequest request, PrintJobSource source,
        Func<PrintDevice, Task<StoredFile>> createFile, CancellationToken ct)
    {
        var title = AmHitzText.Clean(request.Title, 200);
        if (request.IdempotencyKey == Guid.Empty || title.Length == 0)
            throw new AmHitzException(ErrorCode.InvalidRequest);
        await host.EnsureAllowedAsync(AmHitzOperation.CreateJob, ct);

        var identity = user.Identity;
        await using var db = await host.OpenAsync(ct);
        if (await FindExistingAsync(db, identity, request.IdempotencyKey, ct) is { } existing)
            return existing;

        if (!activity.TryCountRequest(identity))
            throw new AmHitzException(ErrorCode.TooManyJobs);

        var now = Now;
        var device = await db.Devices.AsNoTracking().FirstOrDefaultAsync(d => d.Id == request.DeviceId
            && d.GroupId == identity.GroupId && d.RevokedAt == null && d.TokenExpiresAt > now, ct);
        // The same answer for unknown, foreign and unshared printers.
        if (device is null || !activity.IsActive(device.Id) || !JobRules.MayPrint(device, request.Printer, identity)
            || !await host.IsActiveAsync(JobRules.Owner(device), ct))
        {
            throw new AmHitzException(ErrorCode.PrinterUnavailable);
        }

        var id = Guid.CreateVersion7();
        await ReserveAsync(db, device.Id, id, ct);
        try
        {
            return await CreateJobAsync(db, id, user, device, request, title, source, createFile, ct);
        }
        finally
        {
            // From here on the job itself counts, if it was stored.
            _creating.TryRemove(id, out _);
        }
    }

    /// <summary>Counting and setting aside is one step, so that simultaneous requests cannot take the same place.</summary>
    private async Task ReserveAsync(ContextLease db, Guid deviceId, Guid jobId, CancellationToken ct)
    {
        await _counting.WaitAsync(ct);
        try
        {
            // In this order: a job that leaves the list meanwhile is already in the database.
            var creating = _creating.Where(c => c.Value == deviceId).Select(c => c.Key).ToList();
            var open = await db.Jobs.Where(JobRules.IsOpenInDatabase).Where(j => j.DeviceId == deviceId).Select(j => j.Id).ToListAsync(ct);
            if (open.Union(creating).Count() >= options.Value.MaxOpenJobsPerDevice)
                throw new AmHitzException(ErrorCode.TooManyWaitingJobs);

            _creating[jobId] = deviceId;
        }
        finally
        {
            _counting.Release();
        }
    }

    private async Task<PrintJobInfo> CreateJobAsync(ContextLease db, Guid id, AmHitzUser user, PrintDevice device, PrintRequest request,
        string title, PrintJobSource source, Func<PrintDevice, Task<StoredFile>> createFile, CancellationToken ct)
    {
        files.EnsureSpace();

        var identity = user.Identity;
        var file = await createFile(device);
        var created = Now;
        var job = new PrintJob
        {
            Id = id,
            GroupId = identity.GroupId,
            UserId = identity.UserId,
            UserName = AmHitzText.Clean(user.DisplayName, 200),
            DeviceId = device.Id,
            DeviceName = device.Name,
            Printer = request.Printer,
            Source = source,
            Title = title,
            IdempotencyKey = request.IdempotencyKey,
            FileName = file.Name,
            FileSha256 = file.Sha256,
            FileSize = file.Size,
            CreatedAt = created,
            ExpiresAt = created.AddMinutes(options.Value.JobLifetimeMinutes),
        };

        try
        {
            db.Jobs.Add(job);
            await db.SaveAsync(ct);
        }
        catch (Exception ex)
        {
            files.Delete(file.Name);
            db.Context.ChangeTracker.Clear();
            // Two equal requests at once: the unique index lets only one pass.
            if (ex is DbUpdateException && await FindExistingAsync(db, identity, request.IdempotencyKey, ct) is { } simultaneous)
                return simultaneous;
            throw;
        }

        activity.RaiseChanged(identity.GroupId);
        return ToInfo(job);
    }

    private async Task<PrintJobInfo?> FindExistingAsync(ContextLease db, AmHitzIdentity user, Guid key, CancellationToken ct)
    {
        var job = await db.Jobs.AsNoTracking().FirstOrDefaultAsync(j => j.GroupId == user.GroupId && j.IdempotencyKey == key, ct);
        return job is null ? null
            : job.UserId == user.UserId ? ToInfo(job)
            : throw new AmHitzException(ErrorCode.IdempotencyKeyInUse);
    }

    private async Task InspectAsync(IPdfInspector inspector, StoredFile file, CancellationToken ct)
    {
        var limits = new PdfLimits(
            TimeSpan.FromSeconds(options.Value.UploadCheckSeconds), options.Value.MaxUnpackedMegabytes * 1024L * 1024);
        var result = await inspector.InspectAsync(files.GetPath(file.Name)!, limits, ct);
        if (result.Error is { } error)
            throw new AmHitzException(error);
        if (result.PageCount < 1)
            throw new AmHitzException(ErrorCode.PdfEmpty);
        if (result.PageCount > options.Value.MaxUploadPages)
        {
            throw new AmHitzException(ErrorCode.PdfTooManyPages,
                string.Create(CultureInfo.InvariantCulture, $"{result.PageCount} > {options.Value.MaxUploadPages}"));
        }
    }

    private PrintJobInfo ToInfo(PrintJob job)
    {
        var end = JobRules.End(job, Now, options.Value, files.Exists);
        var (status, reason, detail) = end is { } e ? (e.Status, e.Reason, null) : (job.Status, job.Reason, job.Detail);
        return new PrintJobInfo(job.Id, job.Title, job.DeviceName, job.Printer, status, reason,
            AmHitzText.Describe(reason, detail), job.CreatedAt, job.FinishedAt);
    }
}
