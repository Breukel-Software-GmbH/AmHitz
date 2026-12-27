using System.Text.Json;

namespace AmHitz.Shell.Internal;

/// <summary>
/// Creates <c>window.amhitz</c> before the scripts of the page run. It is only a convenience for the page; what counts is
/// the check of every message in <see cref="Bridge"/>.
/// </summary>
internal static class BridgeScript
{
    /// <param name="connect">
    /// JavaScript function that gets the receiver of messages and returns the function that sends one.
    /// </param>
    public static string Create(OriginBoundary boundary, string connect) => $$"""
        (() => {
            if (window !== window.top || location.origin !== {{JsonSerializer.Serialize(boundary.Origin)}}) return;

            const pending = new Map();
            const handlers = new Map();
            let lastId = 0;
            const fail = code => Object.assign(new Error('AmHitz: ' + code), { code });

            const send = ({{connect}})(message => {
                if (!message.event) {
                    pending.get(message.id)?.(message);
                    return;
                }
                for (const handler of [...(handlers.get(message.event) ?? [])]) {
                    try { handler(); } catch (error) { console.error(error); }
                }
            });

            const invoke = (method, data, timeoutMs = 10000) => new Promise((resolve, reject) => {
                const id = String(++lastId);
                const finish = message => {
                    clearTimeout(timer);
                    pending.delete(id);
                    if (message.ok) resolve(message.data); else reject(fail(message.error.code));
                };
                const refuse = code => finish({ ok: false, error: { code } });
                const timer = setTimeout(() => refuse('timeout'), timeoutMs);
                pending.set(id, finish);
                try { send({ id, method, data }); } catch { refuse('invalid'); }
            });

            const on = (event, handler) => {
                if (!handlers.has(event)) handlers.set(event, new Set());
                handlers.get(event).add(handler);
                return () => handlers.get(event).delete(handler);
            };

            Object.defineProperty(window, 'amhitz', {
                value: Object.freeze({ connect: versions => invoke('hello', { versions }, 3000), invoke, on }),
            });
        })();
        """;
}
