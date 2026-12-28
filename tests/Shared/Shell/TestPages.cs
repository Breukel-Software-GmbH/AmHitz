using System.Collections.Concurrent;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace AmHitz.Tests;

/// <summary>Web server with pages that try to cross the limits of a shell, on Windows as on the Mac.</summary>
internal sealed class TestPages(X509Certificate2? certificate = null) : IAsyncDisposable
{
    /// <summary>
    /// <c>send</c> bypasses <c>window.amhitz</c> and uses the channel of the web view directly, as an attacker would.
    /// </summary>
    private const string Script = """
        <script>
            window.answers = [];
            window.fromFrame = [];
            window.changes = 0;
            const hello = { id: 'x1', method: 'hello', data: { versions: [1] } };
            window.chrome?.webview?.addEventListener('message', e => answers.push(e.data));
            window.addEventListener('message', e => fromFrame.push(e.data));
            window.addEventListener('pagehide', () => navigator.sendBeacon('/left'));
            fetch('/executed', { method: 'POST' });
            function send() {
                const mac = window.webkit?.messageHandlers?.amhitz;
                try {
                    if (mac) mac.postMessage(JSON.stringify(hello)).then(a => a && answers.push(JSON.parse(a)), () => { });
                    else chrome.webview.postMessage(hello);
                    return true;
                } catch { return false; }
            }
            function save() {
                const a = document.createElement('a');
                a.href = URL.createObjectURL(new Blob(['x'.repeat(200000)], { type: 'text/plain' }));
                a.download = 'report.txt';
                document.body.append(a);
                a.click();
            }
        </script>
        """;

    private static readonly byte[] Half = [.. Enumerable.Repeat((byte)'x', 100_000)];

    private WebApplication _app = null!;

    public string Address { get; private set; } = certificate is null ? "http://127.0.0.1:0/" : "https://127.0.0.1:0/";

    /// <summary>Paths of all requests.</summary>
    public ConcurrentBag<string> Requests { get; } = [];

    public static async Task<TestPages> StartAsync(X509Certificate2? certificate = null)
    {
        var pages = new TestPages(certificate);
        await pages.RestartAsync();
        return pages;
    }

    public async Task RestartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls(Address);
        if (certificate is not null)
            builder.WebHost.UseKestrelHttpsConfiguration().ConfigureKestrel(k => k.ConfigureHttpsDefaults(h => h.ServerCertificate = certificate));
        _app = builder.Build();
        _app.Use((context, next) =>
        {
            if (context.Request.Path != "/favicon.ico")
                Requests.Add(context.Request.Path);
            return next(context);
        });
        _app.MapGet("/", () => Html(""));
        _app.MapGet("/frame", (string target) => Html($"<iframe src=\"{target}\"></iframe>"));
        _app.MapGet("/inside", () => Html(
            """
            <script>
                send();
                setTimeout(() => parent.postMessage({ answers: answers.length, amhitz: 'amhitz' in window }, '*'), 500);
            </script>
            """));
        _app.MapGet("/locate", () => Html(
            """
            <script>
                navigator.geolocation.getCurrentPosition(() => parent.postMessage('allowed', '*'), e => parent.postMessage(`error ${e.code}`, '*'));
            </script>
            """));
        _app.MapGet("/redirect", (string target) => Results.Redirect(target));
        _app.MapGet("/file", async (HttpContext context, int pause = 0) =>
        {
            // With a pause the download is still running when its window already waits hidden; without, it ends before.
            context.Response.ContentType = "text/plain";
            context.Response.ContentLength = 2 * Half.Length;
            context.Response.Headers.ContentDisposition = "attachment; filename=report.txt";
            await context.Response.Body.WriteAsync(Half);
            await context.Response.Body.FlushAsync();
            await Task.Delay(pause);
            await context.Response.Body.WriteAsync(Half);
        });
        _app.MapPost("/left", () => { });
        _app.MapPost("/executed", () => { });
        await _app.StartAsync();
        Address = _app.Urls.Single() + "/";
    }

    public async Task StopAsync()
    {
        using var now = new CancellationTokenSource(TimeSpan.Zero);
        await _app.StopAsync(now.Token);
        await _app.DisposeAsync();
    }

    public ValueTask DisposeAsync() => _app.DisposeAsync();

    private static IResult Html(string content)
        => Results.Content($"<!DOCTYPE html><title>Test page</title>{Script}<body>{content}</body>", "text/html; charset=utf-8");
}
