using System.Net;
using System.Text.Json;
using Fleet.PushRelay;
using Fleet.Shared.Push;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

var app = PushRelayApp.Create(args);
app.Run();

public static class PushRelayApp
{
    public static WebApplication Create(string[] args, Action<IServiceCollection>? configureServices = null)
    {
        var builder = WebApplication.CreateBuilder(args);
        builder.Services.Configure<PushRelayOptions>(builder.Configuration.GetSection(PushRelayOptions.Section));
        builder.Services.TryAddSingleton(TimeProvider.System);
        builder.Services.AddSingleton(sp =>
            new PushRelayRateLimiter(sp.GetRequiredService<IOptions<PushRelayOptions>>().Value, sp.GetRequiredService<TimeProvider>()));
        builder.Services.AddSingleton(sp =>
        {
            var opts = sp.GetRequiredService<IOptions<PushRelayOptions>>().Value;
            return new ApnsProviderToken(opts.ApnsKeyBase64, opts.ApnsKeyId, opts.ApnsTeamId);
        });
        builder.Services.AddHttpClient(ApnsClient.HttpClientName, c => c.Timeout = TimeSpan.FromSeconds(15))
            // Factory HTTP loggers log full request URIs containing the device token.
            .RemoveAllLoggers();
        builder.Services.AddSingleton(sp =>
        {
            var opts = sp.GetRequiredService<IOptions<PushRelayOptions>>().Value;
            return new ApnsClient(
                sp.GetRequiredService<IHttpClientFactory>().CreateClient(ApnsClient.HttpClientName),
                opts.ApnsHost,
                opts.ApnsTopic,
                sp.GetRequiredService<ApnsProviderToken>(),
                sp.GetRequiredService<TimeProvider>());
        });

        configureServices?.Invoke(builder.Services);

        var app = builder.Build();
        var options = app.Services.GetRequiredService<IOptions<PushRelayOptions>>().Value;
        if (options.DescribeFault() is { } fault)
        {
            Console.Error.WriteLine($"Fleet.PushRelay startup aborted, exiting 1: {fault}");
            Environment.Exit(1);
        }

        // Eagerly instantiate token signer to validate key once at startup.
        _ = app.Services.GetRequiredService<ApnsProviderToken>();

        ConfigurePipeline(app, options);
        return app;
    }

    internal static void ConfigurePipeline(WebApplication app, PushRelayOptions options)
    {
        if (options.TrustForwardedHeaders)
        {
            var forwarded = new ForwardedHeadersOptions
            {
                ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto,
                ForwardLimit = 1,
            };
            forwarded.KnownIPNetworks.Clear();
            forwarded.KnownProxies.Clear();
            app.UseForwardedHeaders(forwarded);
        }

        app.MapGet("/health", () => Results.Ok(new { status = "ok" }));

        app.MapPost("/v1/push", async (
            HttpContext http,
            PushRelayRateLimiter limiter,
            ApnsClient apns,
            ILogger<PushRelayOptions> logger,
            CancellationToken ct) =>
        {
            if (!limiter.TryAcquireIp(http.Connection.RemoteIpAddress, out var ipRetryAfter))
            {
                http.Response.Headers.RetryAfter = ipRetryAfter.ToString();
                return Results.Json(new { reason = "TooManyRequests" }, statusCode: StatusCodes.Status429TooManyRequests);
            }

            if (http.Request.ContentLength is > PushRelayContract.MaxBodyBytes)
                return Results.Json(new { reason = "PayloadTooLarge" }, statusCode: StatusCodes.Status413PayloadTooLarge);

            var raw = await ReadBoundedAsync(http.Request.Body, PushRelayContract.MaxBodyBytes, ct);
            if (raw is null)
                return Results.Json(new { reason = "PayloadTooLarge" }, statusCode: StatusCodes.Status413PayloadTooLarge);

            PushRelayRequest? request;
            try
            {
                request = JsonSerializer.Deserialize<PushRelayRequest>(raw, PushRelayContract.JsonOptions);
            }
            catch (JsonException)
            {
                return Results.Json(new { reason = "InvalidJson" }, statusCode: StatusCodes.Status400BadRequest);
            }

            if (!PushRelayContract.TryValidateAndBuild(request, out var normalizedToken, out var message, out var errorCode) || message is null)
                return Results.Json(new { reason = errorCode }, statusCode: StatusCodes.Status400BadRequest);

            if (!limiter.TryAcquireDevice(normalizedToken, out var devRetryAfter))
            {
                http.Response.Headers.RetryAfter = devRetryAfter.ToString();
                return Results.Json(new { reason = "TooManyRequests" }, statusCode: StatusCodes.Status429TooManyRequests);
            }

            var detailed = await apns.SendDetailedAsync(normalizedToken, message, ct);
            switch (detailed.Result.Outcome)
            {
                case ApnsOutcome.Accepted:
                    logger.LogInformation("Push relayed: kind={Kind} status=200", message.Kind);
                    return Results.Ok(new { status = PushRelayContract.AcceptedStatus });

                case ApnsOutcome.Unregistered:
                    var unregReason = detailed.Result.Reason is { } r && PushRelayContract.UnregisteredReasons.Contains(r)
                        ? r
                        : "Unregistered";
                    logger.LogInformation("Push relay unregistered: kind={Kind} status=410 reason={Reason}", message.Kind, unregReason);
                    return Results.Json(new { reason = unregReason }, statusCode: StatusCodes.Status410Gone);

                default:
                    if (detailed.UpstreamStatus == HttpStatusCode.TooManyRequests
                        || string.Equals(detailed.Result.Reason, "TooManyRequests", StringComparison.Ordinal))
                    {
                        http.Response.Headers.RetryAfter = ParseRetryAfter(detailed.RetryAfter) ?? "60";
                        logger.LogWarning("Push relay rate-limited upstream: kind={Kind} status=429", message.Kind);
                        return Results.Json(new { reason = "TooManyRequests" }, statusCode: StatusCodes.Status429TooManyRequests);
                    }

                    var upstreamReason = SanitizeReason(detailed.Result.Reason) ?? "UpstreamUnavailable";
                    logger.LogWarning("Push relay upstream error: kind={Kind} status=502 reason={Reason}", message.Kind, upstreamReason);
                    return Results.Json(new { reason = upstreamReason }, statusCode: StatusCodes.Status502BadGateway);
            }
        });
    }

    private static async Task<byte[]?> ReadBoundedAsync(Stream body, int maxBytes, CancellationToken ct)
    {
        using var ms = new MemoryStream(Math.Min(maxBytes, 1024));
        var buffer = new byte[1024];
        while (true)
        {
            var read = await body.ReadAsync(buffer, ct);
            if (read == 0) return ms.ToArray();
            if (ms.Length + read > maxBytes) return null;
            ms.Write(buffer, 0, read);
        }
    }

    private static string? ParseRetryAfter(string? raw) =>
        int.TryParse(raw?.Trim(), out var seconds) && seconds is >= 1 and <= 3600
            ? seconds.ToString()
            : null;

    private static string? SanitizeReason(string? reason) =>
        reason is { Length: > 0 and <= 64 } && reason.All(char.IsAsciiLetterOrDigit)
            ? reason
            : null;
}
