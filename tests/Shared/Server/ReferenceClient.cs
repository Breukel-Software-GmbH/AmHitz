using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;

namespace AmHitz.Tests;

/// <summary>Where the reference client crashes.</summary>
public enum Crash
{
    None,
    BeforePrinting,
    AfterPrinting,
}

/// <summary>
/// Smallest client for the contract in <c>docs/reference/print-contract.md</c>. "Disk" and printer survive a crash,
/// nothing else does.
/// </summary>
public sealed class ReferenceClient(HttpClient http)
{
    private readonly Dictionary<Guid, (Guid PrintRunId, bool HandedOver)> _disk = [];

    public Guid InstallationId { get; init; } = Guid.NewGuid();

    public Guid Id { get; private set; }

    public string Token { get; set; } = string.Empty;

    /// <summary>What the printer has received.</summary>
    public List<byte[]> Prints { get; } = [];

    private static CancellationToken Ct => TestWorld.Ct;

    public async Task<PairingResponse> PairAsync(string code)
    {
        var pairing = await TestWorld.ReadAsync<PairingResponse>(await TryPairAsync(code));
        Assert.Equal(PrintContract.Version, pairing.Contract);
        (Id, Token) = (pairing.DeviceId, pairing.Token);
        return pairing;
    }

    public Task<HttpResponseMessage> TryPairAsync(string code)
        => SendAsync(HttpMethod.Post, "pairing", new PairingRequest(code, InstallationId, "Test computer", "Test", "1.0"));

    public async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, object? content = null, string? downloadToken = null)
    {
        using var request = new HttpRequestMessage(method, $"{PrintContract.DevicePath}/{path}");
        request.Headers.Add(PrintContract.VersionHeader, $"{PrintContract.Version}");
        if (Token.Length > 0)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        if (downloadToken is not null)
            request.Headers.Add(PrintContract.DownloadTokenHeader, downloadToken);
        if (content is not null)
            request.Content = JsonContent.Create(content, content.GetType(), options: PrintContract.Json);
        return await http.SendAsync(request, Ct);
    }

    public Task<HttpResponseMessage> TryPollAsync() => SendAsync(HttpMethod.Get, "jobs");

    public async Task SetPrintersAsync(params PrinterShare[] printers)
        => (await SendAsync(HttpMethod.Put, "printers", printers.ToList())).EnsureSuccessStatusCode();

    public async Task<IReadOnlyList<PendingJob>> PollAsync() => (await TestWorld.ReadAsync<JobListResponse>(await TryPollAsync())).Jobs;

    public Task<HttpResponseMessage> TryAcceptAsync(Guid jobId) => SendAsync(HttpMethod.Post, $"jobs/{jobId}/accept");

    public async Task<string> AcceptAsync(Guid jobId) => (await TestWorld.ReadAsync<DownloadGrant>(await TryAcceptAsync(jobId))).DownloadToken;

    public async Task<byte[]> DownloadAsync(Guid jobId)
    {
        var response = await SendAsync(HttpMethod.Get, $"jobs/{jobId}/file", downloadToken: await AcceptAsync(jobId));
        return await response.EnsureSuccessStatusCode().Content.ReadAsByteArrayAsync(Ct);
    }

    public Task<HttpResponseMessage> StartAsync(Guid jobId, Guid printRunId, string sha256)
        => SendAsync(HttpMethod.Post, $"jobs/{jobId}/start", new StartRequest(printRunId, sha256));

    public Task<HttpResponseMessage> AcknowledgeAsync(Guid jobId, bool handedOver, Guid? printRunId,
        JobFailureReason? reason = null, string? detail = null)
        => SendAsync(HttpMethod.Post, $"jobs/{jobId}/receipt", new ReceiptRequest(handedOver, printRunId, reason, detail));

    /// <summary>Processes all open jobs as the contract demands.</summary>
    public async Task WorkAsync(Crash crash = Crash.None)
    {
        foreach (var job in await PollAsync())
        {
            if (job.PrintRunId is not null)
            {
                // After a crash: only report what the disk knows. Nothing is printed again.
                if (!_disk.TryGetValue(job.Id, out var known) || known.PrintRunId != job.PrintRunId)
                    continue;

                var handedOver = known.HandedOver;
                (await AcknowledgeAsync(job.Id, handedOver, job.PrintRunId, handedOver ? null : JobFailureReason.OutcomeUnknown))
                    .EnsureSuccessStatusCode();
                continue;
            }

            var file = await DownloadAsync(job.Id);
            var sha256 = Convert.ToHexStringLower(SHA256.HashData(file));
            Assert.Equal((job.Sha256, job.Size), (sha256, file.Length));

            var run = Guid.NewGuid();
            _disk[job.Id] = (run, false);
            (await StartAsync(job.Id, run, sha256)).EnsureSuccessStatusCode();
            if (crash == Crash.BeforePrinting)
                return;

            Prints.Add(file);
            _disk[job.Id] = (run, true);
            if (crash == Crash.AfterPrinting)
                return;

            (await AcknowledgeAsync(job.Id, true, run)).EnsureSuccessStatusCode();
        }
    }
}
