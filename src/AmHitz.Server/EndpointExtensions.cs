using AmHitz.Server.Internal;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;

namespace AmHitz.Server;

/// <summary>Endpoints of the print contract, see <c>docs/reference/print-contract.md</c>.</summary>
/// <remarks>
/// Every handler has a second parameter: a lambda with nothing but the <see cref="HttpContext"/> becomes a
/// <see cref="RequestDelegate"/>, and its result is dropped.
/// </remarks>
public static class EndpointExtensions
{
    private const long FormOverhead = 64 * 1024;

    /// <summary>
    /// Endpoints for print clients. They check the device token themselves and are therefore open to anonymous callers
    /// from the point of view of the host.
    /// </summary>
    public static RouteGroupBuilder MapAmHitzDevices(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup(PrintContract.DevicePath);
        group.AllowAnonymous();
        group.AddEndpointFilter(EndpointFilters.Errors(withMessage: false));
        group.AddEndpointFilter(EndpointFilters.RequireHttps);
        group.AddEndpointFilter(EndpointFilters.RequireContract);
        group.AddEndpointFilter(EndpointFilters.LimitBody);

        group.MapPost("/pairing", async (HttpContext http, CancellationToken ct) => Json(await Devices(http).PairAsync(
            await ReadAsync<PairingRequest>(http), http.Connection.RemoteIpAddress?.ToString() ?? string.Empty, ct)));

        var paired = group.MapGroup(string.Empty);
        paired.AddEndpointFilter(EndpointFilters.RequireDevice);

        paired.MapDelete("/pairing", async (HttpContext http, CancellationToken ct) =>
        {
            await Devices(http).RevokeAsync(http.DeviceId(), null, ct);
            return Results.NoContent();
        });
        paired.MapPost("/token", async (HttpContext http, CancellationToken ct)
            => Json(await Devices(http).RenewTokenAsync(http.DeviceId(), http.DeviceToken()!, ct)));
        paired.MapPut("/printers", async (HttpContext http, CancellationToken ct) =>
        {
            await Devices(http).SetPrintersAsync(http.DeviceId(), await ReadAsync<List<PrinterShare>>(http), ct);
            return Results.NoContent();
        });
        paired.MapGet("/jobs", async (HttpContext http, CancellationToken ct)
            => Json(await Devices(http).GetJobsAsync(http.DeviceId(), ct)));
        paired.MapPost("/jobs/{id:guid}/accept", async (HttpContext http, Guid id, CancellationToken ct)
            => Json(await Devices(http).AcceptAsync(http.DeviceId(), id, ct)));
        paired.MapGet("/jobs/{id:guid}/file", async (HttpContext http, Guid id, CancellationToken ct) =>
        {
            var token = http.Request.Headers[PrintContract.DownloadTokenHeader].ToString();
            return token.Length == 0
                ? throw new AmHitzException(ErrorCode.InvalidRequest)
                : Results.Stream(await Devices(http).OpenFileAsync(http.DeviceId(), id, token, ct), "application/pdf");
        });
        paired.MapPost("/jobs/{id:guid}/start", async (HttpContext http, Guid id, CancellationToken ct) =>
        {
            await Devices(http).StartAsync(http.DeviceId(), id, await ReadAsync<StartRequest>(http), ct);
            return Results.NoContent();
        });
        paired.MapPost("/jobs/{id:guid}/receipt", async (HttpContext http, Guid id, CancellationToken ct) =>
        {
            await Devices(http).AcknowledgeAsync(http.DeviceId(), id, await ReadAsync<ReceiptRequest>(http), ct);
            return Results.NoContent();
        });
        return group;
    }

    /// <summary>
    /// Endpoints for the page of the signed-in user, optional. The user comes from <see cref="IAmHitzHost.GetUserAsync"/>.
    /// </summary>
    public static RouteGroupBuilder MapAmHitzUsers(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup(PrintContract.UserPath);
        group.AddEndpointFilter(EndpointFilters.Errors(withMessage: true));
        group.AddEndpointFilter(EndpointFilters.RequireRequestHeader);

        group.MapGet("/targets", async (HttpContext http, CancellationToken ct)
            => Json(await Service<IPrintService>(http).GetTargetsAsync((await UserAsync(http)).Identity, ct)));
        group.MapGet("/jobs", async (HttpContext http, CancellationToken ct)
            => Json(await Service<IPrintService>(http).GetJobsAsync((await UserAsync(http)).Identity, ct)));
        group.MapPost("/jobs/upload", (Delegate)UploadAsync);
        group.MapPost("/jobs/test-page", async (HttpContext http, CancellationToken ct) =>
        {
            var user = await UserAsync(http);
            var request = await ReadAsync<TestPageRequest>(http);
            return Json(await Service<IPrintService>(http).PrintTestPageAsync(user,
                new PrintRequest(request.DeviceId, request.Printer, request.IdempotencyKey, string.Empty), ct));
        });
        group.MapPost("/pairing-codes", async (HttpContext http, CancellationToken ct)
            => Json(await Service<IPrintDevices>(http).CreatePairingCodeAsync(await UserAsync(http), ct)));
        group.MapGet("/devices", async (HttpContext http, CancellationToken ct)
            => Json(await Service<IPrintDevices>(http).GetDevicesAsync((await UserAsync(http)).Identity, ct)));
        group.MapDelete("/devices/{id:guid}", async (HttpContext http, Guid id, CancellationToken ct) =>
        {
            await Service<IPrintDevices>(http).RevokeAsync((await UserAsync(http)).Identity, id, ct);
            return Results.NoContent();
        });
        return group;
    }

    /// <summary>
    /// Form with one file. Target and key are in the query so that they are checked before the content, which flows
    /// directly to the disk.
    /// </summary>
    private static async Task<IResult> UploadAsync(HttpContext http)
    {
        var user = await UserAsync(http);

        // Read here and not bound as parameters: a refusal of the binding has no code.
        var query = http.Request.Query;
        var printer = query["printer"].ToString();
        var title = query["title"].ToString();
        if (!Guid.TryParse(query["deviceId"], out var deviceId) || !Guid.TryParse(query["idempotencyKey"], out var idempotencyKey) || printer.Length == 0)
            throw new AmHitzException(ErrorCode.InvalidRequest);

        EndpointFilters.SetBodyLimit(http,
            http.RequestServices.GetRequiredService<IOptions<AmHitzServerOptions>>().Value.MaxUploadBytes + FormOverhead);
        if (!MediaTypeHeaderValue.TryParse(http.Request.ContentType, out var type)
            || !type.MediaType.Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase)
            || HeaderUtilities.RemoveQuotes(type.Boundary) is not { Length: > 0 and <= 200 } boundary)
        {
            throw new AmHitzException(ErrorCode.NoFile);
        }

        var reader = new MultipartReader(boundary.Value!, http.Request.Body);
        while (await reader.ReadNextSectionAsync(http.RequestAborted) is { } section)
        {
            if (!ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var disposition) || !disposition.IsFileDisposition())
                continue;

            var file = (disposition.FileNameStar.HasValue ? disposition.FileNameStar : HeaderUtilities.RemoveQuotes(disposition.FileName)).Value;
            // Only for check and display.
            var name = AmHitzText.Clean(file?.Split('/', '\\')[^1], 200);
            if (!name.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)
                || !string.Equals(section.ContentType?.Split(';')[0].Trim(), "application/pdf", StringComparison.OrdinalIgnoreCase))
            {
                throw new AmHitzException(ErrorCode.NotPdf);
            }

            return Json(await Service<IPrintService>(http).PrintUploadAsync(user,
                new PrintRequest(deviceId, printer, idempotencyKey, string.IsNullOrWhiteSpace(title) ? name : title),
                section.Body, http.RequestAborted));
        }

        throw new AmHitzException(ErrorCode.NoFile);
    }

    private static async ValueTask<AmHitzUser> UserAsync(HttpContext http)
        => await Service<IAmHitzHost>(http).GetUserAsync(http, http.RequestAborted) ?? throw new AmHitzException(ErrorCode.NotSignedIn);

    private static async Task<T> ReadAsync<T>(HttpContext http) where T : class
        => http.Request.HasJsonContentType()
            ? await http.Request.ReadFromJsonAsync<T>(PrintContract.Json, http.RequestAborted) ?? throw new AmHitzException(ErrorCode.InvalidRequest)
            : throw new AmHitzException(ErrorCode.InvalidRequest);

    private static IResult Json<T>(T value) => Results.Json(value, PrintContract.Json);

    private static DeviceService Devices(HttpContext http) => Service<DeviceService>(http);

    private static T Service<T>(HttpContext http) where T : notnull => http.RequestServices.GetRequiredService<T>();
}
