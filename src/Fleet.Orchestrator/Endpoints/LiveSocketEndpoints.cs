using Fleet.Orchestrator.Auth;
using Fleet.Orchestrator.Data;
using Fleet.Orchestrator.Services;
using System.Net.WebSockets;

namespace Fleet.Orchestrator.Endpoints;

/// <summary>
/// The WebSockets the dashboard holds open: agent state updates, one agent's container log, and the
/// owner's activity feed.
/// </summary>
public static class LiveSocketEndpoints
{
    public static IEndpointRouteBuilder MapLiveSocketEndpoints(this IEndpointRouteBuilder app)
    {
        // WebSocket: real-time agent state updates
        app.Map("/ws", async (HttpContext context, AgentRegistry registry) =>
        {
            if (!context.WebSockets.IsWebSocketRequest)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }

            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
            var authWatch = ControlSocketAccess.WatchAsync(context, socket, lifetime);
            try
            {
                registry.AddSocket(socket);
                await registry.BroadcastAllToSocket(socket);
                var buffer = new byte[256];
                while (socket.State == WebSocketState.Open)
                {
                    var result = await socket.ReceiveAsync(buffer, lifetime.Token);
                    if (result.MessageType == WebSocketMessageType.Close)
                        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Closed by client", lifetime.Token);
                }
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
            catch (WebSocketException) { }
            finally
            {
                // Every reconnect of a dashboard would otherwise leave its old socket registered.
                registry.RemoveSocket(socket);
                await lifetime.CancelAsync();
                await authWatch;
            }
        });

        // WebSocket: real-time container log streaming per agent
        app.Map("/ws/logs/{agentName}", async (string agentName, HttpContext context, ContainerInventory inventory, IAgentRuntime runtime) =>
        {
            if (!context.WebSockets.IsWebSocketRequest)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }
            var instance = await inventory.FindAgentAsync(agentName, context.RequestAborted);
            if (instance is null)
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            await SendLogsAsync(context, instance.Name!, instance.Env!.OfType<string>(),
                ct => runtime.FollowLogsAsync(instance.Id!, 200, ct));
        });

        // WebSocket: what changed on the owner's activity feed (#876). Server to client only.
        app.Map("/ws/activity", async (HttpContext context) =>
        {
            if (ActivityEndpoints.Refuse(context) is { } refused)
            {
                await refused.ExecuteAsync(context);
                return;
            }
            if (!context.WebSockets.IsWebSocketRequest)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }
            await SendActivityAsync(context, context.RequestServices.GetRequiredService<ActivityFeedService>());
        });

        return app;
    }

    private static async Task SendActivityAsync(HttpContext context, ActivityFeedService feed)
    {
        // Subscribed before the client sees the socket open: it reads the feed next, and nothing that
        // changes from here on may be missing from both.
        var frames = feed.Subscribe();
        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        var authWatch = ControlSocketAccess.WatchAsync(context, socket, lifetime);
        var receiver = Task.Run(async () =>
        {
            var buffer = new byte[64];
            try
            {
                while ((await socket.ReceiveAsync(buffer, lifetime.Token)).MessageType != WebSocketMessageType.Close) { }
            }
            catch { /* disconnect */ }
            finally { await lifetime.CancelAsync(); }
        }, CancellationToken.None);

        try
        {
            await foreach (var frame in frames.Reader.ReadAllAsync(lifetime.Token))
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                deadline.CancelAfter(TimeSpan.FromSeconds(5));
                await socket.SendAsync(frame, WebSocketMessageType.Text, endOfMessage: true, deadline.Token);
            }
        }
        catch (OperationCanceledException) { /* gone, revoked or not reading */ }
        catch (WebSocketException) { }
        finally
        {
            feed.Unsubscribe(frames);
            await lifetime.CancelAsync();
            await Task.WhenAll(receiver, authWatch);
        }
    }

    internal static async Task SendLogsAsync(
        HttpContext context, string container, IEnumerable<string> environment,
        Func<CancellationToken, IAsyncEnumerable<string>> follow)
    {
        var filter = await ContainerLogFilter.CreateAsync(environment,
            context.RequestServices.GetService<OrchestratorDbContext>(), context.RequestAborted);
        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);

        var authWatch = ControlSocketAccess.WatchAsync(context, socket, cts);
        // Receive loop — detect client-initiated close
        var receiver = Task.Run(async () =>
        {
            var buf = new byte[64];
            try
            {
                while (socket.State == WebSocketState.Open)
                {
                    var result = await socket.ReceiveAsync(buf, cts.Token);
                    if (result.MessageType == WebSocketMessageType.Close)
                        break;
                }
            }
            catch { /* disconnect */ }
            finally { cts.Cancel(); }
        }, CancellationToken.None);

        try
        {
            await foreach (var line in follow(cts.Token))
            {
                if (socket.State != WebSocketState.Open) break;
                var bytes = System.Text.Encoding.UTF8.GetBytes(filter.Filter(line));
                await socket.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, cts.Token);
            }
        }
        catch (OperationCanceledException) { /* client disconnected */ }
        catch (Exception ex)
        {
            var logger = context.RequestServices.GetRequiredService<ILogger<Program>>();
            logger.LogDebug(ex, "Log stream for {Container} ended", container);
        }

        await cts.CancelAsync();
        await Task.WhenAll(receiver, authWatch);
        if (socket.State == WebSocketState.Open)
            await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Stream ended", CancellationToken.None);
    }
}
