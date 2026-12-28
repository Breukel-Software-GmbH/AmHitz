using Microsoft.AspNetCore.Http;

namespace AmHitz.Server;

/// <summary>
/// Ids of a user and a group in the host application. A group limits who can share printers with whom, for example a
/// department or a tenant. An application without groups uses the same id for everyone.
/// </summary>
public sealed record AmHitzIdentity(string UserId, string GroupId);

public sealed record AmHitzUser(AmHitzIdentity Identity, string DisplayName, string GroupName);

/// <summary>What AmHitz has to know about the users of the host application. Used in a scope of its own.</summary>
public interface IAmHitzHost
{
    /// <summary>The signed-in user of a request, or <c>null</c>. Used only by the user endpoints.</summary>
    ValueTask<AmHitzUser?> GetUserAsync(HttpContext context, CancellationToken ct);

    /// <summary>
    /// Which of these users and groups are still active. A user counts only if they still belong to that group. The
    /// ids must be returned exactly as they were passed.
    /// </summary>
    ValueTask<IReadOnlySet<AmHitzIdentity>> GetActiveAsync(IReadOnlyCollection<AmHitzIdentity> identities, CancellationToken ct);
}

public enum AmHitzOperation
{
    CreateJob,
    CreatePairingCode,
    Pair,

    /// <summary>Printer list, token renewal and time of the last contact.</summary>
    UpdateDevice,
    ProcessJob,
    RevokeDevice,

    /// <summary>Finishing expired jobs and deleting files that no job needs, in the background.</summary>
    Cleanup,

    /// <summary>Deletions through <see cref="IAmHitzMaintenance"/>.</summary>
    DeleteData,
}

/// <summary>
/// Lets the host refuse changes, for example on a standby server. The services ask it, not the endpoints; so it also
/// covers calls from inside the process. Used in a scope of its own.
/// </summary>
public interface IAmHitzWriteGate
{
    /// <returns><c>null</c>: allowed. Otherwise the reason; over HTTP this becomes status 423.</returns>
    ValueTask<string?> CheckAsync(AmHitzOperation operation, CancellationToken ct);
}

/// <param name="Timeout">Afterwards the caller gets <see cref="ErrorCode.PdfCheckTimedOut"/>.</param>
/// <param name="MaxUnpackedBytes">How much the compressed parts may contain in total.</param>
public sealed record PdfLimits(TimeSpan Timeout, long MaxUnpackedBytes);

/// <param name="Error"><c>null</c> if the file is readable.</param>
public sealed record PdfInspection(int PageCount, ErrorCode? Error = null);

/// <summary>Checks an uploaded PDF file before it is accepted. The package AmHitz.Server.PdfPig contains one.</summary>
public interface IPdfInspector
{
    Task<PdfInspection> InspectAsync(string path, PdfLimits limits, CancellationToken ct);
}

/// <summary>The server refuses an operation. The message is in the UI language of the caller.</summary>
public sealed class AmHitzException(ErrorCode code, string? detail = null)
    : Exception(detail is null ? AmHitzText.Describe(code) : $"{AmHitzText.Describe(code)} ({detail})")
{
    public ErrorCode Code { get; } = code;

    public string? Detail { get; } = detail;
}
