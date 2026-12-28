using Microsoft.Extensions.Options;

namespace AmHitz.Server.Internal;

/// <summary>
/// Open pairing codes and attempts. Both are short-lived and exist only in memory: after a restart the user
/// creates a new code.
/// </summary>
internal sealed class PairingCodes(IOptions<AmHitzServerOptions> options, TimeProvider time)
{
    private readonly Lock _lock = new();
    private readonly Dictionary<AmHitzIdentity, Entry> _open = [];
    private readonly Dictionary<string, (DateTime Begin, int Count)> _attempts = [];

    private sealed record Entry(AmHitzUser User, string CodeHash, DateTime ExpiresAt);

    private DateTime Now => time.GetUtcNow().UtcDateTime;

    public PairingCode Create(AmHitzUser user)
    {
        var code = Tokens.CreateCode();
        var expires = Now.AddMinutes(options.Value.PairingCodeMinutes);
        lock (_lock)
            _open[user.Identity] = new Entry(user, Tokens.HashCode(code), expires);
        return new PairingCode(code, expires);
    }

    /// <summary>Uses the code up.</summary>
    public AmHitzUser? Redeem(string code)
    {
        var hash = Tokens.HashCode(code);
        lock (_lock)
        {
            foreach (var expired in _open.Values.Where(e => e.ExpiresAt <= Now).ToList())
                _open.Remove(expired.User.Identity);

            var entry = _open.Values.FirstOrDefault(e => e.CodeHash == hash);
            if (entry is not null)
                _open.Remove(entry.User.Identity);
            return entry?.User;
        }
    }

    /// <summary>
    /// Counts an attempt before its outcome is known. Only wrong codes stay counted, see <see cref="Withdraw"/>.
    /// </summary>
    /// <param name="origin">Address of the caller.</param>
    /// <returns>Begin of the minute in which the attempt counts; <c>null</c>: too many attempts.</returns>
    public DateTime? CountAttempt(string origin)
    {
        lock (_lock)
        {
            var begin = Now.AddMinutes(-1);
            foreach (var old in _attempts.Where(a => a.Value.Begin <= begin).Select(a => a.Key).ToList())
                _attempts.Remove(old);

            var state = _attempts.TryGetValue(origin, out var known) ? known : (Begin: Now, Count: 0);
            if (state.Count >= options.Value.MaxPairingAttemptsPerMinute)
                return null;

            _attempts[origin] = (state.Begin, state.Count + 1);
            return state.Begin;
        }
    }

    /// <summary>The attempt was no wrong code.</summary>
    public void Withdraw(string origin, DateTime begin)
    {
        lock (_lock)
        {
            if (!_attempts.TryGetValue(origin, out var state) || state.Begin != begin)
                return;

            if (state.Count > 1)
                _attempts[origin] = (begin, state.Count - 1);
            else
                _attempts.Remove(origin);
        }
    }
}
