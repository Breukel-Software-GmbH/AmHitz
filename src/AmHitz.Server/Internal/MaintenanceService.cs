using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;

namespace AmHitz.Server.Internal;

internal sealed class MaintenanceService(HostAccess host, FileStore files, Activity activity, TimeProvider time) : IAmHitzMaintenance
{
    public async Task DeleteJobsAsync(DbContext context, string groupId, CancellationToken ct = default)
    {
        await host.EnsureAllowedAsync(AmHitzOperation.DeleteData, ct);
        await DeleteJobsAsync(context, j => j.GroupId == groupId, ct);
    }

    public async Task DeleteGroupAsync(DbContext context, string groupId, CancellationToken ct = default)
    {
        await host.EnsureAllowedAsync(AmHitzOperation.DeleteData, ct);
        await DeleteJobsAsync(context, j => j.GroupId == groupId, ct);
        await DeleteDevicesAsync(context, d => d.GroupId == groupId, ct);
    }

    public async Task DeleteUserAsync(DbContext context, string userId, CancellationToken ct = default)
    {
        await host.EnsureAllowedAsync(AmHitzOperation.DeleteData, ct);
        await DeleteDevicesAsync(context, d => d.UserId == userId, ct);
    }

    private async Task DeleteJobsAsync(DbContext context, Expression<Func<PrintJob, bool>> which, CancellationToken ct)
    {
        // The host may still roll back; whether the files are needed is decided by the cleanup.
        files.Discard(await context.Set<PrintJob>().Where(which).Where(JobRules.IsOpenInDatabase).Select(j => j.FileName).ToListAsync(ct));
        await context.Set<PrintJob>().Where(which).ExecuteDeleteAsync(ct);
    }

    private async Task DeleteDevicesAsync(DbContext context, Expression<Func<PrintDevice, bool>> which, CancellationToken ct)
    {
        // Nothing breaks if the host rolls back: the next poll reports the devices again.
        foreach (var id in await context.Set<PrintDevice>().Where(which).Select(d => d.Id).ToListAsync(ct))
            activity.Forget(id);

        // Not left to the cleanup: it finishes jobs only while devices poll, and this may have been the last one.
        var open = context.Set<PrintJob>().Where(JobRules.IsOpenInDatabase)
            .Where(j => context.Set<PrintDevice>().Where(which).Any(d => d.Id == j.DeviceId));
        files.Discard(await open.Select(j => j.FileName).ToListAsync(ct));
        await FinishAsync(open.Where(j => j.PrintRunId == null), JobFailureReason.DeviceRemoved, ct);
        await FinishAsync(open.Where(j => j.PrintRunId != null), JobFailureReason.OutcomeUnknown, ct);

        await context.Set<PrintDevice>().Where(which).ExecuteDeleteAsync(ct);
    }

    private Task FinishAsync(IQueryable<PrintJob> jobs, JobFailureReason reason, CancellationToken ct)
    {
        var now = time.GetUtcNow().UtcDateTime;
        return jobs.ExecuteUpdateAsync(s => s
            .SetProperty(j => j.Status, JobStatus.Failed)
            .SetProperty(j => j.Reason, reason)
            .SetProperty(j => j.FinishedAt, now)
            .SetProperty(j => j.DownloadTokenHash, (string?)null)
            .SetProperty(j => j.DownloadTokenExpiresAt, (DateTime?)null), ct);
    }
}
