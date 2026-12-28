namespace AmHitz;

/// <summary>
/// Who may print on a printer. This is decided at the print client, in the shell also by the page of the application. The
/// server never changes it. The values are ordered from the most restricted to the widest sharing: the shell asks the
/// user before the page extends a sharing (None to Owner or Group, Owner to Group).
/// </summary>
public enum PrinterSharing
{
    None = 0,
    Owner = 1,
    Group = 2,
}

/// <summary>Proven steps. There is no "printed": the server only learns that the document was handed over.</summary>
public enum JobStatus
{
    /// <summary>From a newer server. The print client leaves such a job alone. Never stored or sent.</summary>
    Unknown = -1,
    Waiting = 0,
    Accepted = 1,
    Started = 2,
    HandedOver = 3,
    Failed = 4,
    Expired = 5,
}

/// <summary>Why a job ended without a confirmed handover.</summary>
public enum JobFailureReason
{
    Other = 0,

    /// <summary>The document may be lying in the printer.</summary>
    OutcomeUnknown = 1,

    /// <summary>The print client was stopped after the start and certainly before the handover.</summary>
    Interrupted = 2,
    PrinterNotShared = 3,
    PrinterMissing = 4,
    PrinterRejected = 5,
    FileUnreadable = 6,
    FileMissing = 7,
    TooManyDownloads = 8,
    DeviceRemoved = 9,
}

public sealed record PrinterShare(string Name, PrinterSharing Sharing);

// Records with a code or token do not reveal it as text: ASP.NET Core and others log arguments through ToString.

// ---------- Device endpoints ----------

public sealed record PairingRequest(
    string Code, Guid InstallationId, string DeviceName, string? Platform = null, string? ClientVersion = null)
{
    public override string ToString() => $"{nameof(PairingRequest)} {InstallationId}";
}

public sealed record PairingResponse(
    Guid DeviceId, string Token, DateTime TokenExpiresAt, string UserName, string GroupName, int PollIntervalSeconds, int Contract)
{
    public override string ToString() => $"{nameof(PairingResponse)} {DeviceId}";
}

public sealed record DeviceTokenResponse(string Token, DateTime ExpiresAt)
{
    public override string ToString() => nameof(DeviceTokenResponse);
}

/// <param name="PrintRunId">Set if printing has already been started. The client may then only send the receipt.</param>
public sealed record PendingJob(
    Guid Id, string Title, string Printer, JobStatus Status, long Size, string Sha256, DateTime ExpiresAt, Guid? PrintRunId);

public sealed record JobListResponse(
    int PollIntervalSeconds, DateTime TokenExpiresAt, int Contract, IReadOnlyList<PendingJob> Jobs);

public sealed record DownloadGrant(string DownloadToken, DateTime ExpiresAt)
{
    public override string ToString() => nameof(DownloadGrant);
}

public sealed record StartRequest(Guid PrintRunId, string Sha256);

/// <param name="HandedOver"><c>false</c>: failed or outcome unknown, see <paramref name="Reason"/>.</param>
public sealed record ReceiptRequest(
    bool HandedOver, Guid? PrintRunId = null, JobFailureReason? Reason = null, string? Detail = null);

/// <param name="Code">Name of an <see cref="ErrorCode"/> in camelCase. Newer servers may send unknown ones.</param>
/// <param name="Detail">Technical addition, never a token or code.</param>
/// <param name="Message">Text for the user in the language of the request; only on the user endpoints.</param>
public sealed record ErrorResponse(string? Code, string? Detail = null, string? Message = null);

// ---------- User endpoints ----------

/// <summary>Printer the user can print on right now.</summary>
public sealed record PrintTarget(Guid DeviceId, string DeviceName, string Printer, bool IsOwn);

/// <param name="Message">Description of <paramref name="Reason"/> in the current language, with details if there are any.</param>
public sealed record PrintJobInfo(
    Guid Id,
    string Title,
    string DeviceName,
    string Printer,
    JobStatus Status,
    JobFailureReason? Reason,
    string? Message,
    DateTime CreatedAt,
    DateTime? FinishedAt)
{
    public bool IsOpen => Status is JobStatus.Waiting or JobStatus.Accepted or JobStatus.Started;
}

public sealed record TestPageRequest(Guid DeviceId, string Printer, Guid IdempotencyKey);

public sealed record PairingCode(string Code, DateTime ExpiresAt)
{
    public override string ToString() => nameof(PairingCode);
}

public sealed record PrintDeviceInfo(
    Guid Id,
    string Name,
    string? Platform,
    string? ClientVersion,
    bool IsActive,
    DateTime? LastSeenAt,
    DateTime TokenExpiresAt,
    IReadOnlyList<PrinterShare> Printers)
{
    /// <summary>The device is connected and the printer is shared at least with its owner.</summary>
    public bool IsReady(string printer) => IsActive && Printers.Any(p => p.Name == printer && p.Sharing != PrinterSharing.None);
}
