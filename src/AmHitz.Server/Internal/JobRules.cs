using System.Linq.Expressions;
using System.Text.Json;

namespace AmHitz.Server.Internal;

/// <summary>Rules shared by users, devices and cleanup.</summary>
internal static class JobRules
{
    public static readonly Expression<Func<PrintJob, bool>> IsOpenInDatabase =
        j => j.Status == JobStatus.Waiting || j.Status == JobStatus.Accepted || j.Status == JobStatus.Started;

    public static bool IsOpen(PrintJob job) => job.Status is JobStatus.Waiting or JobStatus.Accepted or JobStatus.Started;

    public static AmHitzIdentity Owner(PrintDevice device) => new(device.UserId, device.GroupId);

    public static List<PrinterShare> Printers(PrintDevice device)
        => JsonSerializer.Deserialize<List<PrinterShare>>(device.PrintersJson, PrintContract.Json) ?? [];

    public static bool MayPrint(PrintDevice device, string printer, AmHitzIdentity user)
        => Printers(device).Any(p => p.Name == printer && MayPrint(device, p, user));

    /// <summary>The owner of the device shares each printer with themselves or with the whole group.</summary>
    public static bool MayPrint(PrintDevice device, PrinterShare printer, AmHitzIdentity user)
        => device.GroupId == user.GroupId
            && (printer.Sharing == PrinterSharing.Group
                || printer.Sharing == PrinterSharing.Owner && device.UserId == user.UserId);

    /// <summary>
    /// End of an open job that comes about without the client; <c>null</c> while the job is running. The display uses
    /// the same rule and shows the end even if it is not in the database yet.
    /// </summary>
    public static (JobStatus Status, JobFailureReason? Reason)? End(
        PrintJob job, DateTime now, AmHitzServerOptions options, Func<string, bool> fileExists)
    {
        if (!IsOpen(job))
            return null;

        // After the start only the receipt counts; the file is no longer needed.
        if (job.PrintRunId is not null)
        {
            return job.StartedAt?.AddMinutes(options.ReceiptTimeoutMinutes) <= now
                ? (JobStatus.Failed, JobFailureReason.OutcomeUnknown)
                : null;
        }

        if (job.ExpiresAt <= now)
            return (JobStatus.Expired, null);

        return fileExists(job.FileName) ? null : (JobStatus.Failed, JobFailureReason.FileMissing);
    }

    public static void Finish(PrintJob job, JobStatus status, JobFailureReason? reason, DateTime now, string? detail = null)
    {
        job.Status = status;
        job.Reason = reason;
        job.Detail = AmHitzText.Clean(detail, 500) is { Length: > 0 } text ? text : null;
        job.FinishedAt = now;
        job.DownloadTokenHash = null;
        job.DownloadTokenExpiresAt = null;
    }
}
