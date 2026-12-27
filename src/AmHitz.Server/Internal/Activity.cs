using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AmHitz.Server.Internal;

/// <summary>Runtime state of this server: which device polled when, how often a user prints, and who wants to know about changes.</summary>
internal sealed class Activity(IOptions<AmHitzServerOptions> options, TimeProvider time, ILogger<Activity> logger) : IAmHitzEvents
{
    private readonly ConcurrentDictionary<Guid, DateTime> _lastPoll = new();
    private readonly ConcurrentDictionary<Guid, string> _reportedActive = new();
    private readonly Dictionary<AmHitzIdentity, Queue<DateTime>> _requests = [];

    public event Action<string>? Changed;

    private DateTime Now => time.GetUtcNow().UtcDateTime;

    /// <summary>
    /// Only the server that devices poll finishes expired jobs. Otherwise a spare server with mirrored data would let
    /// both copies drift apart.
    /// </summary>
    public bool IsPolled => !_lastPoll.IsEmpty;

    public void RecordPoll(Guid deviceId, string groupId)
    {
        _lastPoll[deviceId] = Now;
        if (_reportedActive.TryAdd(deviceId, groupId))
            RaiseChanged(groupId);
    }

    /// <summary>Reports devices that have fallen silent, so that open pages hide their printers.</summary>
    public void ReportInactive()
    {
        foreach (var (deviceId, groupId) in _reportedActive)
        {
            if (!IsActive(deviceId) && _reportedActive.TryRemove(deviceId, out _))
                RaiseChanged(groupId);
        }
    }

    public void Forget(Guid deviceId)
    {
        _lastPoll.TryRemove(deviceId, out _);
        _reportedActive.TryRemove(deviceId, out _);
    }

    public bool IsActive(Guid deviceId) => LastPoll(deviceId) is { } poll && Now - poll <= options.Value.ActivePeriod;

    public DateTime? LastPoll(Guid deviceId) => _lastPoll.TryGetValue(deviceId, out var poll) ? poll : null;

    /// <summary>Counts refused attempts as well, because creating and checking documents already costs time.</summary>
    public bool TryCountRequest(AmHitzIdentity user)
    {
        lock (_requests)
        {
            var begin = Now.AddMinutes(-1);
            foreach (var (identity, times) in _requests.ToList())
            {
                while (times.TryPeek(out var oldest) && oldest <= begin)
                    times.Dequeue();
                if (times.Count == 0)
                    _requests.Remove(identity);
            }

            if (!_requests.TryGetValue(user, out var own))
                _requests[user] = own = new Queue<DateTime>();
            if (own.Count >= options.Value.MaxJobsPerUserAndMinute)
                return false;

            own.Enqueue(Now);
            return true;
        }
    }

    public void RaiseChanged(string groupId)
    {
        foreach (var subscriber in Changed?.GetInvocationList().Cast<Action<string>>() ?? [])
        {
            try
            {
                subscriber(groupId);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "AmHitz: a subscriber could not process a change.");
            }
        }
    }
}
