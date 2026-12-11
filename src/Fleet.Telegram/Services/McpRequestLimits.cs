using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging;

namespace Fleet.Telegram.Services;

/// <summary>
/// Bounds on fleet-telegram's MCP POST bodies (#660), now that a <c>send_message</c> call can carry a photo
/// inline: at most <see cref="MaxBodyBytes"/> (413 beyond), read within <see cref="BodyDeadline"/> (408
/// after), and at most <see cref="LargeSlots"/> large bodies at once with no queue (503 for the next).
/// </summary>
/// <remarks>
/// <para>
/// A body is large when it declares more than <see cref="SmallBodyBytes"/> or declares no length at all
/// (chunked), whatever it turns out to hold. A fixed-length body of at most <see cref="SmallBodyBytes"/>
/// (ordinary text, a reaction) never takes a slot, so photos in flight cannot hold up text.
/// </para>
/// <para>
/// The body is read here, in full, into memory and handed to the MCP endpoint from there, so the limits
/// hold whatever the endpoint does. A slot is held until the request ends: the body, its decoded photo and
/// the upload all live that long. Refusals carry fixed codes and never echo the request.
/// </para>
/// </remarks>
public static class McpRequestLimits
{
    public const int MaxBodyBytes = 512 * 1024;
    public const int SmallBodyBytes = 16 * 1024;
    public const int LargeSlots = 4;
    public static readonly TimeSpan BodyDeadline = TimeSpan.FromSeconds(15);

    public const string TooLargeCode = "request_too_large";
    public const string TimeoutCode = "request_body_timeout";
    public const string BusyCode = "server_busy";
    public const string UnreadableCode = "request_body_unreadable";

    /// <param name="appliesTo">The requests whose bodies are bounded: the MCP endpoint's POSTs.</param>
    public static IApplicationBuilder UseMcpRequestLimits(this IApplicationBuilder app, Func<HttpContext, bool> appliesTo)
    {
        var logger = app.ApplicationServices.GetRequiredService<ILoggerFactory>().CreateLogger("Fleet.Telegram.RequestLimits");
        var slots = new SemaphoreSlim(LargeSlots, LargeSlots);

        return app.Use(async (context, next) =>
        {
            if (!appliesTo(context))
            {
                await next(context);
                return;
            }

            var declared = context.Request.ContentLength;
            if (declared > MaxBodyBytes)
            {
                await RefuseAsync(context, StatusCodes.Status413PayloadTooLarge, TooLargeCode);
                return;
            }

            // Belt and braces: the server refuses more than the cap on its own as well.
            if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size)
                size.MaxRequestBodySize = MaxBodyBytes;

            var large = declared is null || declared > SmallBodyBytes;
            if (large && !slots.Wait(0))
            {
                logger.LogWarning("{Code}: all {Slots} large-request slots are in use", BusyCode, LargeSlots);
                await RefuseAsync(context, StatusCodes.Status503ServiceUnavailable, BusyCode);
                return;
            }

            try
            {
                var (body, refusal) = await ReadBodyAsync(context, declared);
                if (refusal is { } r)
                {
                    await RefuseAsync(context, r.Status, r.Code);
                    return;
                }

                context.Request.Body = body!;
                await next(context);
            }
            finally
            {
                if (large) slots.Release();
            }
        });
    }

    private static async Task<(MemoryStream? Body, (int Status, string Code)? Refusal)> ReadBodyAsync(
        HttpContext context, long? declared)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        deadline.CancelAfter(BodyDeadline);

        var buffer = new MemoryStream((int)Math.Min(declared ?? SmallBodyBytes, MaxBodyBytes));
        var chunk = new byte[16 * 1024];
        try
        {
            int read;
            while ((read = await context.Request.Body.ReadAsync(chunk, deadline.Token)) > 0)
            {
                if (buffer.Length + read > MaxBodyBytes)
                    return (null, (StatusCodes.Status413PayloadTooLarge, TooLargeCode));
                buffer.Write(chunk, 0, read);
            }
        }
        catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested)
        {
            return (null, (StatusCodes.Status408RequestTimeout, TimeoutCode));
        }
        catch (BadHttpRequestException e)
        {
            return (null, (e.StatusCode == StatusCodes.Status413PayloadTooLarge ? e.StatusCode : StatusCodes.Status400BadRequest,
                e.StatusCode == StatusCodes.Status413PayloadTooLarge ? TooLargeCode : UnreadableCode));
        }
        catch (Exception e) when (e is IOException or OperationCanceledException)
        {
            // The caller went away mid-body: nobody is left to answer.
            return (null, (StatusCodes.Status400BadRequest, UnreadableCode));
        }

        buffer.Position = 0;
        return (buffer, null);
    }

    private static async Task RefuseAsync(HttpContext context, int status, string code)
    {
        if (context.Response.HasStarted || context.RequestAborted.IsCancellationRequested) return;
        context.Response.StatusCode = status;
        // The rest of an unread body is not worth draining (HTTP/1.x only: HTTP/2 has no such header).
        if (HttpProtocol.IsHttp11(context.Request.Protocol) || HttpProtocol.IsHttp10(context.Request.Protocol))
            context.Response.Headers.Connection = "close";
        try
        {
            await context.Response.WriteAsJsonAsync(new { error = code });
        }
        catch (Exception e) when (e is IOException or OperationCanceledException)
        {
            // The caller is gone.
        }
    }
}
