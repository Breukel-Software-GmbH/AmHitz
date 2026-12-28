using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace AmHitz.Server.Internal;

/// <summary>Conditions of the endpoints and the translation of refusals into status code and body.</summary>
internal static class EndpointFilters
{
    private const long MaxJsonBody = 256 * 1024;
    private const string Bearer = "Bearer ";
    private static readonly object DeviceIdKey = new();

    private static readonly string[] ProxyHeaders =
    [
        "Forwarded",
        ForwardedHeadersDefaults.XForwardedForHeaderName,
        ForwardedHeadersDefaults.XForwardedProtoHeaderName,
        ForwardedHeadersDefaults.XOriginalProtoHeaderName,
    ];

    public static Guid DeviceId(this HttpContext context) => (Guid)context.Items[DeviceIdKey]!;

    public static string? DeviceToken(this HttpContext context)
        => context.Request.Headers.Authorization.ToString() is var header && header.StartsWith(Bearer, StringComparison.OrdinalIgnoreCase)
            ? header[Bearer.Length..].Trim()
            : null;

    /// <param name="withMessage">Adds a text for the user. Devices translate the code themselves.</param>
    public static Func<EndpointFilterInvocationContext, EndpointFilterDelegate, ValueTask<object?>> Errors(bool withMessage)
        => async (invocation, next) =>
        {
            invocation.HttpContext.Response.Headers.CacheControl = "no-store";
            try
            {
                return await next(invocation);
            }
            catch (AmHitzException ex)
            {
                return Error(ex.Code, ex.Detail);
            }
            catch (BadHttpRequestException ex)
            {
                return Error(ex.StatusCode == StatusCodes.Status413PayloadTooLarge ? ErrorCode.FileTooLarge : ErrorCode.InvalidRequest, null);
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException)
            {
                return Error(ErrorCode.InvalidRequest, null);
            }

            IResult Error(ErrorCode code, string? detail) => Results.Json(
                new ErrorResponse(JsonNamingPolicy.CamelCase.ConvertName(code.ToString()), detail, withMessage ? AmHitzText.Describe(code) : null),
                PrintContract.Json, statusCode: StatusCode(code));
        };

    /// <summary>
    /// Devices send their token. That is why HTTPS is mandatory outside of development. Behind a reverse proxy the scheme
    /// counts that the host has taken over from a proxy it trusts, never the header itself: anyone can send that one.
    /// </summary>
    public static ValueTask<object?> RequireHttps(EndpointFilterInvocationContext invocation, EndpointFilterDelegate next)
    {
        var http = invocation.HttpContext;
        var services = http.RequestServices;
        var required = services.GetRequiredService<IOptions<AmHitzServerOptions>>().Value.RequireHttps
            ?? !services.GetRequiredService<IHostEnvironment>().IsDevelopment();

        return !required || http.Request.IsHttps || IsDirectlyFromThisComputer(http)
            ? next(invocation)
            : throw new AmHitzException(ErrorCode.HttpsRequired);
    }

    /// <summary>
    /// Behind a proxy on the same computer every connection comes from there. Its headers give it away, whether the host
    /// has processed them or not. A proxy that sends none cannot be recognized; the guide therefore demands them.
    /// </summary>
    private static bool IsDirectlyFromThisComputer(HttpContext http)
        => http.Connection.RemoteIpAddress is { } address && IPAddress.IsLoopback(address)
            && !ProxyHeaders.Any(http.Request.Headers.ContainsKey);

    public static ValueTask<object?> RequireContract(EndpointFilterInvocationContext invocation, EndpointFilterDelegate next)
        => invocation.HttpContext.Request.Headers[PrintContract.VersionHeader].ToString() == $"{PrintContract.Version}"
            ? next(invocation)
            : throw new AmHitzException(ErrorCode.ContractUnsupported);

    public static ValueTask<object?> LimitBody(EndpointFilterInvocationContext invocation, EndpointFilterDelegate next)
    {
        SetBodyLimit(invocation.HttpContext, MaxJsonBody);
        return next(invocation);
    }

    /// <summary>The device is determined only by its token; no endpoint accepts the id of another one.</summary>
    public static async ValueTask<object?> RequireDevice(EndpointFilterInvocationContext invocation, EndpointFilterDelegate next)
    {
        var http = invocation.HttpContext;
        if (http.DeviceToken() is not { } token
            || await http.RequestServices.GetRequiredService<DeviceService>()
                .AuthenticateAsync(token, http.RequestAborted) is not { } deviceId)
        {
            http.Response.Headers.WWWAuthenticate = "Bearer";
            throw new AmHitzException(ErrorCode.DeviceTokenInvalid);
        }

        http.Items[DeviceIdKey] = deviceId;
        return await next(invocation);
    }

    /// <summary>
    /// Requires an own header on changing calls. A foreign page cannot set it without CORS approval, so a forged form
    /// triggers no print despite the sign-in cookie.
    /// </summary>
    public static ValueTask<object?> RequireRequestHeader(EndpointFilterInvocationContext invocation, EndpointFilterDelegate next)
    {
        var request = invocation.HttpContext.Request;
        return HttpMethods.IsGet(request.Method) || request.Headers.ContainsKey(PrintContract.RequestHeader)
            ? next(invocation)
            : throw new AmHitzException(ErrorCode.RequestHeaderMissing);
    }

    public static void SetBodyLimit(HttpContext context, long bytes)
    {
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
            limit.MaxRequestBodySize = bytes;
    }

    private static int StatusCode(ErrorCode code) => code switch
    {
        ErrorCode.NotSignedIn or ErrorCode.DeviceTokenInvalid => StatusCodes.Status401Unauthorized,
        ErrorCode.HttpsRequired or ErrorCode.PairingCodeInvalid or ErrorCode.UserInactive or ErrorCode.PrinterUnavailable
            or ErrorCode.PrinterNotShared or ErrorCode.DownloadTokenInvalid => StatusCodes.Status403Forbidden,
        ErrorCode.JobNotFound or ErrorCode.DeviceNotFound => StatusCodes.Status404NotFound,
        ErrorCode.IdempotencyKeyInUse or ErrorCode.AlreadyStarted or ErrorCode.NotStarted or ErrorCode.AlreadyFinished
            or ErrorCode.ReceiptMismatch or ErrorCode.ConcurrentChange => StatusCodes.Status409Conflict,
        ErrorCode.JobExpired or ErrorCode.FileMissing or ErrorCode.OutcomeUnknown => StatusCodes.Status410Gone,
        ErrorCode.FileTooLarge => StatusCodes.Status413PayloadTooLarge,
        ErrorCode.WriteRefused => StatusCodes.Status423Locked,
        ErrorCode.TooManyPairingAttempts or ErrorCode.TooManyJobs or ErrorCode.TooManyWaitingJobs
            or ErrorCode.TooManyDownloads => StatusCodes.Status429TooManyRequests,
        ErrorCode.StorageFull or ErrorCode.PdfCheckBusy => StatusCodes.Status503ServiceUnavailable,
        _ => StatusCodes.Status400BadRequest,
    };
}
