using System.Text.Json;

namespace AmHitz.Shell.Internal;

/// <summary>
/// Answers messages of the web page (<c>docs/reference/bridge-contract.md</c>). The class knows neither window nor
/// browser: the shell passes sender and text of every message of the main document and delivers the answer. All calls
/// come from the window thread.
/// </summary>
internal sealed class Bridge(OriginBoundary boundary, ShellOptions options, IReadOnlyList<IShellModule> modules)
{
    private CancellationTokenSource _document = new();
    private bool _connected;

    private static string PlatformName
        => OperatingSystem.IsWindows() ? "Windows" : OperatingSystem.IsMacOS() ? "macOS" : Environment.OSVersion.Platform.ToString();

    /// <summary>A new document begins without negotiation; answers to the former one are dropped.</summary>
    public void StartDocument()
    {
        var former = _document;
        _document = new CancellationTokenSource();
        _connected = false;
        former.Cancel();
        former.Dispose();
    }

    /// <param name="sender">Address of the document that sent the message.</param>
    /// <returns>Answer as JSON; <c>null</c> if the message is dropped.</returns>
    public async Task<string?> ProcessAsync(string? sender, string text)
    {
        if (!boundary.IsAllowed(sender) || text.Length > BridgeContract.MaxMessageLength || Parse(text) is not { } message)
            return null;

        var document = _document.Token;
        string answer;
        try
        {
            answer = Serialize(new Answer(message.Id, true, await ExecuteAsync(message, document)));
        }
        catch (BridgeException ex)
        {
            answer = Refuse(message, ex.Code);
        }
        catch (Exception) when (!document.IsCancellationRequested)
        {
            // Details stay here: a message of the system could contain more than the page is meant to know.
            answer = Refuse(message, BridgeError.Failed);
        }
        catch (Exception)
        {
            return null;
        }

        return document.IsCancellationRequested ? null : answer;
    }

    /// <returns>Event as JSON; <c>null</c> if the page is not connected.</returns>
    public string? CreateEvent(string name) => _connected ? Serialize(new Event(name)) : null;

    private static Message? Parse(string text)
    {
        try
        {
            return JsonSerializer.Deserialize<Message>(text, BridgeData.Json) is { Id.Length: > 0 and <= BridgeContract.MaxIdLength } message
                ? message
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private async Task<object?> ExecuteAsync(Message message, CancellationToken document)
    {
        var data = message.Data ?? default;
        if (message.Method == BridgeContract.Hello)
            return Connect(BridgeData.Read<HelloData>(data));
        if (!_connected)
            throw new BridgeException(BridgeError.NotConnected);

        var module = modules.FirstOrDefault(m => m.Methods.Contains(message.Method)) ?? throw new BridgeException(BridgeError.UnknownMethod);
        return await module.InvokeAsync(message.Method, data, document);
    }

    private HelloAnswer Connect(HelloData hello)
    {
        _connected = hello.Versions.Contains(BridgeContract.Version);
        return _connected
            ? new HelloAnswer(BridgeContract.Version, new App(options.AppName, options.AppVersion), PlatformName, Environment.MachineName,
                [.. modules.SelectMany(m => m.Methods)])
            : throw new BridgeException(BridgeError.VersionUnsupported);
    }

    private static string Refuse(Message message, string code) => Serialize(new Refusal(message.Id, false, new Error(code)));

    private static string Serialize<T>(T value) => JsonSerializer.Serialize(value, BridgeData.Json);

    private sealed record Message(string Id, string Method, JsonElement? Data = null);

    private sealed record HelloData(int[] Versions);

    private sealed record HelloAnswer(int Version, App App, string Platform, string DeviceName, IReadOnlyList<string> Capabilities);

    private sealed record App(string Name, string Version);

    private sealed record Answer(string Id, bool Ok, object? Data);

    private sealed record Refusal(string Id, bool Ok, Error Error);

    private sealed record Error(string Code);

    private sealed record Event(
        [property: System.Text.Json.Serialization.JsonPropertyName("event")] string Name);
}
