using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AmHitz.Server.Internal;

/// <summary>
/// Finishes expired jobs and deletes files that no open job needs. Only a server that devices poll writes to the
/// database; a spare server with mirrored data stays out of it. The write gate stops both, the database and the files.
/// </summary>
internal sealed class CleanupService(
    HostAccess host,
    FileStore files,
    Activity activity,
    IOptions<AmHitzServerOptions> options,
    TimeProvider time,
    ILogger<CleanupService> logger) : BackgroundService
{
    private const int TicksPerCleanup = 10;
    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(3);

    // The check of the PDF lies between storing the file and creating the job.
    private static readonly TimeSpan FreshFileAge = TimeSpan.FromMinutes(15);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            if (await host.IsAllowedAsync(AmHitzOperation.Cleanup, stoppingToken))
                files.DeleteForeignLeftovers();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "AmHitz: old print files could not be checked.");
        }

        using var timer = new PeriodicTimer(Tick);
        for (var tick = 1; await timer.WaitForNextTickAsync(stoppingToken); tick++)
        {
            activity.ReportInactive();
            if (tick % TicksPerCleanup != 0)
                continue;

            try
            {
                await CleanUpAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "AmHitz: cleanup failed, next attempt in {Seconds} seconds.", TicksPerCleanup * Tick.TotalSeconds);
            }
        }
    }

    public async Task CleanUpAsync(CancellationToken ct)
    {
        var hasFiles = files.GetFiles().Count > 0;
        if (!hasFiles && !activity.IsPolled || !await host.IsAllowedAsync(AmHitzOperation.Cleanup, ct))
            return;

        await using var db = await host.OpenAsync(ct);
        if (activity.IsPolled)
            await FinishJobsAsync(db, ct);
        if (!hasFiles)
            return;

        // A job that is created after the query has a fresh file.
        var before = time.GetUtcNow().UtcDateTime - FreshFileAge;
        var needed = await db.Jobs.AsNoTracking().Where(JobRules.IsOpenInDatabase).Select(j => j.FileName).ToListAsync(ct);
        files.DeleteUnused(needed.ToHashSet(), before);
    }

    private async Task FinishJobsAsync(ContextLease db, CancellationToken ct)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var open = await db.Jobs.AsTracking().Where(JobRules.IsOpenInDatabase).ToListAsync(ct);
        if (open.Count == 0)
            return;

        var devices = await db.Devices.AsNoTracking().Where(d => d.RevokedAt == null && d.TokenExpiresAt > now).ToListAsync(ct);
        var active = await host.GetActiveAsync(devices.Select(JobRules.Owner).Distinct().ToList(), ct);
        var valid = devices.Where(d => active.Contains(JobRules.Owner(d))).Select(d => d.Id).ToHashSet();
        foreach (var job in open)
        {
            var end = JobRules.End(job, now, options.Value, files.Exists);
            if (end is null && job.PrintRunId is null && !valid.Contains(job.DeviceId))
                end = (JobStatus.Failed, JobFailureReason.DeviceRemoved);
            if (end is not { } e)
                continue;

            JobRules.Finish(job, e.Status, e.Reason, now);
            try
            {
                await db.SaveAsync(ct);
            }
            catch (DbUpdateConcurrencyException)
            {
                // The client was faster; the next run decides again.
                db.Context.Entry(job).State = EntityState.Detached;
                continue;
            }

            files.Delete(job.FileName);
            activity.RaiseChanged(job.GroupId);
        }
    }
}
