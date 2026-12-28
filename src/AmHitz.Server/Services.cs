using Microsoft.EntityFrameworkCore;

namespace AmHitz.Server;

/// <param name="IdempotencyKey">Chosen by the caller, one for each intended print. A repeated call returns the existing job.</param>
/// <param name="Title">Shown to the users and as document name at the printer.</param>
public sealed record PrintRequest(Guid DeviceId, string Printer, Guid IdempotencyKey, string Title);

/// <summary>Printing from the application. All refusals are an <see cref="AmHitzException"/>.</summary>
public interface IPrintService
{
    /// <summary>Printers of active devices the user may use, own ones first.</summary>
    Task<IReadOnlyList<PrintTarget>> GetTargetsAsync(AmHitzIdentity user, CancellationToken ct = default);

    /// <summary>The latest jobs of the user, newest first.</summary>
    Task<IReadOnlyList<PrintJobInfo>> GetJobsAsync(AmHitzIdentity user, CancellationToken ct = default);

    /// <summary>Prints a document of the application, which itself has to check whether the user may see it.</summary>
    /// <param name="writePdf">Writes the PDF. Runs only after permission, limits and printer have been checked.</param>
    Task<PrintJobInfo> PrintAsync(AmHitzUser user, PrintRequest request, Func<Stream, CancellationToken, Task> writePdf,
        CancellationToken ct = default);

    /// <summary>Prints a file from the user. Checks size, signature and, through <see cref="IPdfInspector"/>, the content.</summary>
    Task<PrintJobInfo> PrintUploadAsync(AmHitzUser user, PrintRequest request, Stream pdf, CancellationToken ct = default);

    /// <summary>Prints a page to check printer and dimensions. An empty title gets a default.</summary>
    Task<PrintJobInfo> PrintTestPageAsync(AmHitzUser user, PrintRequest request, CancellationToken ct = default);
}

/// <summary>The paired devices of a user.</summary>
public interface IPrintDevices
{
    /// <summary>Only the latest code of a user counts. It works once and is valid for a few minutes.</summary>
    Task<PairingCode> CreatePairingCodeAsync(AmHitzUser user, CancellationToken ct = default);

    Task<IReadOnlyList<PrintDeviceInfo>> GetDevicesAsync(AmHitzIdentity user, CancellationToken ct = default);

    /// <summary>The token stops working at once; jobs that have not been started fail.</summary>
    Task RevokeAsync(AmHitzIdentity owner, Guid deviceId, CancellationToken ct = default);
}

/// <summary>
/// Deletions when the host removes its own data. They run in the passed context and so take part in its transaction.
/// Files are removed by the cleanup as soon as the deletion is committed. If the write gate refuses, nothing is deleted and
/// an <see cref="AmHitzException"/> is thrown.
/// </summary>
public interface IAmHitzMaintenance
{
    /// <summary>Deletes all jobs of the group and keeps the devices.</summary>
    Task DeleteJobsAsync(DbContext context, string groupId, CancellationToken ct = default);

    /// <summary>Deletes all jobs and devices of the group.</summary>
    Task DeleteGroupAsync(DbContext context, string groupId, CancellationToken ct = default);

    /// <summary>Deletes the devices of the user. The jobs stay as history; open ones on these devices fail.</summary>
    Task DeleteUserAsync(DbContext context, string userId, CancellationToken ct = default);
}

public interface IAmHitzEvents
{
    /// <summary>
    /// Jobs or printers of the group with this id have changed on this server. Called on any thread; an exception of one
    /// subscriber does not affect the others.
    /// </summary>
    event Action<string>? Changed;
}
