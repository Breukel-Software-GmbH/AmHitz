namespace AmHitz.Server;

/// <summary>
/// Paired print client: one installation of one user in one group. If another user pairs the same installation, an entry
/// of its own is created. Tokens are stored only as hashes.
/// </summary>
public class PrintDevice
{
    public Guid Id { get; set; } = Guid.CreateVersion7();

    public string GroupId { get; set; } = string.Empty;

    public string UserId { get; set; } = string.Empty;

    /// <summary>Permanent id chosen by the client.</summary>
    public Guid InstallationId { get; set; }

    public string Name { get; set; } = string.Empty;

    public string? Platform { get; set; }

    public string? ClientVersion { get; set; }

    /// <summary>SHA-256 of the device token. Empty after a revocation.</summary>
    public string TokenHash { get; set; } = string.Empty;

    public DateTime TokenExpiresAt { get; set; }

    /// <summary>Successor from a renewal. It replaces the current token as soon as the client uses it.</summary>
    public string? NextTokenHash { get; set; }

    public DateTime? NextTokenExpiresAt { get; set; }

    public DateTime CreatedAt { get; set; }

    public DateTime? RevokedAt { get; set; }

    /// <summary>Written only now and then; the running server knows whether a device is active.</summary>
    public DateTime? LastSeenAt { get; set; }

    /// <summary>JSON list of <see cref="PrinterShare"/>.</summary>
    public string PrintersJson { get; set; } = "[]";
}

/// <summary>
/// Print job for a <see cref="PrintDevice"/>. The PDF file stays only temporarily with the accepting server and never
/// gets into the database. No foreign keys to device and user, so that the history remains readable.
/// </summary>
public class PrintJob
{
    public Guid Id { get; set; } = Guid.CreateVersion7();

    public string GroupId { get; set; } = string.Empty;

    public string UserId { get; set; } = string.Empty;

    public string UserName { get; set; } = string.Empty;

    public Guid DeviceId { get; set; }

    public string DeviceName { get; set; } = string.Empty;

    public string Printer { get; set; } = string.Empty;

    public PrintJobSource Source { get; set; }

    /// <summary>For display, never part of a path.</summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>Chosen by the caller. A repeated call returns the existing job.</summary>
    public Guid IdempotencyKey { get; set; }

    /// <summary>Random name in the storage of the accepting server.</summary>
    public string FileName { get; set; } = string.Empty;

    public string FileSha256 { get; set; } = string.Empty;

    public long FileSize { get; set; }

    public JobStatus Status { get; set; }

    public JobFailureReason? Reason { get; set; }

    /// <summary>Technical addition to <see cref="Reason"/>, for example the message of the client's operating system.</summary>
    public string? Detail { get; set; }

    public DateTime CreatedAt { get; set; }

    public DateTime ExpiresAt { get; set; }

    public string? DownloadTokenHash { get; set; }

    public DateTime? DownloadTokenExpiresAt { get; set; }

    public int DownloadAttempts { get; set; }

    public DateTime? AcceptedAt { get; set; }

    public DateTime? StartedAt { get; set; }

    /// <summary>
    /// Id under which the client has started printing. It is set only once per job. So even a client that has lost its
    /// local store does not print the same job a second time.
    /// </summary>
    public Guid? PrintRunId { get; set; }

    /// <summary>Final answer of the client. Without it, the outcome of a started job is unknown.</summary>
    public DateTime? AcknowledgedAt { get; set; }

    public DateTime? FinishedAt { get; set; }
}

public enum PrintJobSource
{
    Application = 0,
    Upload = 1,
    TestPage = 2,
}
