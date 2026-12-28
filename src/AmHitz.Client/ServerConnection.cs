using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace AmHitz.Client;

/// <summary>Refusal or silence of the server. The message is meant for the user and contains neither token nor code.</summary>
/// <param name="status"><c>null</c> if there was no answer, or none that fits the contract.</param>
/// <param name="code"><c>null</c> if the answer does not come from AmHitz or the code is unknown.</param>
public sealed class ServerException(HttpStatusCode? status, ErrorCode? code, string message, Exception? inner = null)
    : Exception(message, inner)
{
    public HttpStatusCode? Status { get; } = status;

    public ErrorCode? Code { get; } = code;

    /// <summary>The answer has a code of AmHitz, even if this version does not know it. A proxy sends only the status.</summary>
    internal bool IsFromAmHitz => Code is not null || HasUnknownCode;

    internal bool HasUnknownCode { get; init; }

    /// <summary>There was a final answer, but not from AmHitz: for example a page of the application or a redirect.</summary>
    internal bool IsFromSomebodyElse
        => !IsFromAmHitz && (Status is null ? InnerException is JsonException or NotSupportedException : !IsTransient);

    /// <summary>The same call may succeed later.</summary>
    public bool IsTransient
        => Status is null or HttpStatusCode.Locked or HttpStatusCode.TooManyRequests or >= HttpStatusCode.InternalServerError;
}

/// <summary>Calls of the print contract, see <c>docs/reference/print-contract.md</c>.</summary>
internal sealed class ServerConnection : IDisposable
{
    private const long MaxFileSize = 512L * 1024 * 1024;
    private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan DownloadTimeout = TimeSpan.FromMinutes(5);

    private readonly ClientStore _store;
    private readonly HttpClient _http;

    public ServerConnection(ClientStore store, HttpMessageHandler? handler = null)
    {
        _store = store;

        // Redirects would carry the tokens to another address.
        _http = new HttpClient(handler ?? new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            ConnectTimeout = TimeSpan.FromSeconds(10),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        })
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
    }

    public void Dispose() => _http.Dispose();

    public Task<PairingResponse> PairAsync(Uri server, PairingRequest request, CancellationToken ct)
        => SendAsync(HttpMethod.Post, server, null, "pairing", request, null, ReadJsonAsync<PairingResponse>, CallTimeout, ct);

    public Task UnpairAsync(CancellationToken ct) => CallAsync(HttpMethod.Delete, "pairing", null, ct);

    public Task<DeviceTokenResponse> RenewTokenAsync(CancellationToken ct)
        => SendWithTokenAsync(HttpMethod.Post, "token", null, null, ReadJsonAsync<DeviceTokenResponse>, CallTimeout, ct);

    public Task SetPrintersAsync(IReadOnlyList<PrinterShare> printers, CancellationToken ct)
        => CallAsync(HttpMethod.Put, "printers", printers, ct);

    public Task<JobListResponse> GetJobsAsync(CancellationToken ct)
        => SendWithTokenAsync(HttpMethod.Get, "jobs", null, null, ReadJsonAsync<JobListResponse>, CallTimeout, ct);

    /// <summary>Accepts the job and loads the file. The length must match; the caller compares the checksum.</summary>
    public async Task<byte[]> DownloadAsync(Guid jobId, long size, CancellationToken ct)
    {
        if (size is <= 0 or > MaxFileSize)
            throw new ServerException(null, null, ClientText.Get("Error_FileSize"));

        var grant = await SendWithTokenAsync(HttpMethod.Post, $"jobs/{jobId}/accept", null, null, ReadJsonAsync<DownloadGrant>, CallTimeout, ct);
        return await SendWithTokenAsync(HttpMethod.Get, $"jobs/{jobId}/file", null, grant.DownloadToken, async (response, cancel) =>
        {
            var file = new byte[size];
            await using var stream = await response.Content.ReadAsStreamAsync(cancel);
            await stream.ReadExactlyAsync(file, cancel);
            return await stream.ReadAsync(new byte[1], cancel) == 0
                ? file
                : throw new ServerException(null, null, ClientText.Get("Error_FileSize"));
        }, DownloadTimeout, ct);
    }

    public Task StartAsync(Guid jobId, StartRequest start, CancellationToken ct)
        => CallAsync(HttpMethod.Post, $"jobs/{jobId}/start", start, ct);

    public Task AcknowledgeAsync(Guid jobId, ReceiptRequest receipt, CancellationToken ct)
        => CallAsync(HttpMethod.Post, $"jobs/{jobId}/receipt", receipt, ct);

    /// <summary>
    /// Calls without a result. Only 204 confirms them: any other success may come from a proxy or a sign-in page, and
    /// then the server knows nothing about the call.
    /// </summary>
    private Task CallAsync(HttpMethod method, string path, object? content, CancellationToken ct)
        => SendWithTokenAsync(method, path, content, null, (response, _) => response.StatusCode == HttpStatusCode.NoContent
            ? Task.FromResult(true)
            : throw new ServerException(null, null, ClientText.Get("Error_OtherServer")), CallTimeout, ct);

    private Task<T> SendWithTokenAsync<T>(HttpMethod method, string path, object? content, string? downloadToken,
        Func<HttpResponseMessage, CancellationToken, Task<T>> read, TimeSpan timeout, CancellationToken ct)
        => _store.Access is { } access
            ? SendAsync(method, access.Server, access.Token, path, content, downloadToken, read, timeout, ct)
            : Task.FromException<T>(new ServerException(
                HttpStatusCode.Unauthorized, ErrorCode.DeviceTokenInvalid, ClientText.Describe(ConnectionStatus.NotPaired)));

    private async Task<T> SendAsync<T>(HttpMethod method, Uri server, string? token, string path, object? content,
        string? downloadToken, Func<HttpResponseMessage, CancellationToken, Task<T>> read, TimeSpan timeout, CancellationToken ct)
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cancel.CancelAfter(timeout);
        using var request = new HttpRequestMessage(method, new Uri(server, $"{PrintContract.DevicePath.TrimStart('/')}/{path}"));
        request.Headers.Add(PrintContract.VersionHeader, PrintContract.Version.ToString(CultureInfo.InvariantCulture));
        if (token is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (downloadToken is not null)
            request.Headers.Add(PrintContract.DownloadTokenHeader, downloadToken);
        if (content is not null)
            request.Content = JsonContent.Create(content, content.GetType(), options: PrintContract.Json);

        try
        {
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancel.Token);
            if (!response.IsSuccessStatusCode)
                throw await ReadErrorAsync(response, cancel.Token);
            return await read(response, cancel.Token);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new ServerException(null, null, ClientText.Get("Error_Timeout"), ex);
        }
        catch (HttpRequestException ex) when (ex.HttpRequestError == HttpRequestError.SecureConnectionError)
        {
            throw new ServerException(null, null, ClientText.Get("Error_Certificate"), ex);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            throw new ServerException(null, null, ClientText.Get("Error_Unreachable"), ex);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            throw new ServerException(null, null, ClientText.Get("Error_OtherServer"), ex);
        }
    }

    private static async Task<T> ReadJsonAsync<T>(HttpResponseMessage response, CancellationToken ct)
        => await response.Content.ReadFromJsonAsync<T>(PrintContract.Json, ct) ?? throw new JsonException();

    private static async Task<ServerException> ReadErrorAsync(HttpResponseMessage response, CancellationToken ct)
    {
        ErrorResponse? error = null;
        try
        {
            error = await response.Content.ReadFromJsonAsync<ErrorResponse>(PrintContract.Json, ct);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or HttpRequestException or IOException)
        {
            // The answer does not come from AmHitz, but for example from a proxy.
        }

        ErrorCode? code = null;
        foreach (var known in Enum.GetValues<ErrorCode>())
        {
            if (JsonNamingPolicy.CamelCase.ConvertName(known.ToString()) == error?.Code)
                code = known;
        }

        var text = code is { } c ? AmHitzText.Describe(c)
            : error?.Code is null && response.StatusCode == HttpStatusCode.NotFound ? ClientText.Get("Error_OtherServer")
            : string.Format(CultureInfo.CurrentCulture, ClientText.Get("Error_Status"), (int)response.StatusCode);
        var detail = AmHitzText.Clean(error?.Detail);
        return new ServerException(response.StatusCode, code, detail.Length == 0 ? text : $"{text} ({detail})")
        {
            HasUnknownCode = code is null && !string.IsNullOrEmpty(error?.Code),
        };
    }
}
