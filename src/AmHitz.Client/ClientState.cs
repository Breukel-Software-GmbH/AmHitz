using System.Text.Json.Serialization;

namespace AmHitz.Client;

public enum ConnectionStatus
{
    /// <summary>No token, or refused by the server. The client asks again only after a new pairing.</summary>
    NotPaired,
    Connecting,
    Connected,
    Disconnected,

    /// <summary>The server does not support the version of the contract. The client does not print.</summary>
    UpdateRequired,
}

/// <param name="Message">For the user, never contains token or code.</param>
public sealed record PrintClientState(
    ConnectionStatus Connection, string? Message = null, DateTime? LastContactAt = null, TimeSpan? RetryIn = null);

public sealed record Pairing(Uri Server, Guid DeviceId, string UserName, string GroupName, DateTime TokenExpiresAt);

public enum LocalJobStatus
{
    Received = 0,
    Downloaded = 1,

    /// <summary>Immediately before and during the handover to the printer. After a restart the outcome is unknown.</summary>
    HandingOver = 2,
    HandedOver = 3,
    Failed = 4,
}

/// <param name="PrintRunId">Stored before the server learns it.</param>
/// <param name="ReceiptPending">The result is certain, but the server has not confirmed it yet.</param>
public sealed record LocalJob(
    Guid Id,
    string Title,
    string Printer,
    DateTime ReceivedAt,
    LocalJobStatus Status = LocalJobStatus.Received,
    Guid? PrintRunId = null,
    JobFailureReason? Reason = null,
    string? Detail = null,
    bool ReceiptPending = false)
{
    [JsonIgnore]
    public bool IsFinished => Status is LocalJobStatus.HandedOver or LocalJobStatus.Failed;

    /// <summary>Reason and detail for the user.</summary>
    [JsonIgnore]
    public string? Message => AmHitzText.Describe(Reason, Detail);
}

public sealed class ClientAlreadyRunningException(Exception inner) : Exception(ClientText.Get("AlreadyRunning"), inner);
