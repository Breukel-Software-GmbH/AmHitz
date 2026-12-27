using Microsoft.Extensions.Options;

namespace AmHitz.Server.Internal;

/// <summary>
/// Open pairing codes and failed attempts. Both are short-lived and exist only in memory: after a restart the user
/// creates a new code.
/// </summary>
internal sealed class PairingCodes(IOptions<AmHitzServerOptions> options, TimeProvider time)
{
    private readonly Lock _lock = new();
    private readonly Dictionary<AmHitzIdentity, Entry> _open = [];
    private readonly Dictionary<string, (DateTime Begin, int Count)> _failures = [];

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

    /// <param name="origin">Address of the caller.</param>
    public bool IsBlocked(string origin)
    {
        lock (_lock)
        {
            return _failures.TryGetValue(origin, out var state)
                && state.Begin > Now.AddMinutes(-1)
                && state.Count >= options.Value.MaxPairingAttemptsPerMinute;
        }
    }

    public void CountFailure(string origin)
    {
        lock (_lock)
        {
            var begin = Now.AddMinutes(-1);
            foreach (var old in _failures.Where(f => f.Value.Begin <= begin).Select(f => f.Key).ToList())
                _failures.Remove(old);

            _failures[origin] = _failures.TryGetValue(origin, out var state) ? (state.Begin, state.Count + 1) : (Now, 1);
        }
    }
}
