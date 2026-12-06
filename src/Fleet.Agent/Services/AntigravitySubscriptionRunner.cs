using System.Text.Json;

namespace Fleet.Agent.Services;

/// <summary>
/// Offline ACP turn driver for the interactive console entry. No process launcher.
/// A future qualified launcher would run the official <c>agy acp</c> on private stdio.
/// </summary>
internal static class AntigravitySubscriptionRunner
{
    // Fixture inputs only: these booleans are not provider attestations.
    internal sealed record OfflineEvidence(
        bool TrustedInstructions, bool ProSubscription, bool CreditsOff, int? IncludedQuota,
        string AccountGeneration, DateTimeOffset ValidFrom, DateTimeOffset ValidUntil);

    internal static async Task<string> RunOfflineAsync(TextReader fromAgent, TextWriter toAgent,
        OfflineEvidence? evidence, Func<string?> currentAccountGeneration, TimeProvider clock,
        string cwd, string syntheticPrompt, Action<string> onText,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        CheckAdmission();

        string? sessionId = null;
        var promptAttempted = false;
        try
        {
            await SendAsync(new
            {
                jsonrpc = "2.0", id = 1, method = "initialize",
                @params = new
                {
                    protocolVersion = 1, clientCapabilities = new { },
                    clientInfo = new { name = "fleet-offline-acp", version = "1" }
                }
            }, cancellationToken);
            var init = await ReadResultAsync(1);
            if (!init.TryGetProperty("protocolVersion", out var version) ||
                version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var number) || number != 1)
                throw Refuse("protocol");

            await SendAsync(new
            {
                jsonrpc = "2.0", id = 2, method = "session/new",
                @params = new { cwd, mcpServers = Array.Empty<object>() }
            }, cancellationToken);
            var session = await ReadResultAsync(2);
            sessionId = ReadString(session, "sessionId");
            if (string.IsNullOrWhiteSpace(sessionId) || !IsNeonHigh(session))
                throw Refuse("session_selection");

            cancellationToken.ThrowIfCancellationRequested();
            CheckAdmission();
            // A partial or failed write is ambiguous; never send this prompt again.
            promptAttempted = true;
            await SendAsync(new
            {
                jsonrpc = "2.0", id = 3, method = "session/prompt",
                @params = new { sessionId, prompt = new[] { new { type = "text", text = syntheticPrompt } } }
            }, cancellationToken);
            var terminal = await ReadResultAsync(3);
            cancellationToken.ThrowIfCancellationRequested();
            if (ReadString(terminal, "stopReason") != "end_turn")
                throw Refuse("terminal");
            return "end_turn";
        }
        catch when (promptAttempted)
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            try
            {
                await SendAsync(new { jsonrpc = "2.0", method = "session/cancel", @params = new { sessionId } },
                    cleanup.Token);
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or OperationCanceledException)
            {
                // Fixture transport may already have closed; preserve the original failure.
            }
            throw;
        }

        void CheckAdmission()
        {
            if (evidence is not { TrustedInstructions: true, ProSubscription: true, CreditsOff: true, IncludedQuota: > 0 })
                throw Refuse("admission");

            var now = clock.GetUtcNow();
            if (now < evidence.ValidFrom || now >= evidence.ValidUntil ||
                string.IsNullOrWhiteSpace(evidence.AccountGeneration) ||
                !string.Equals(evidence.AccountGeneration, currentAccountGeneration(), StringComparison.Ordinal))
                throw Refuse("account_proof");
        }

        async Task SendAsync<T>(T frame, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            await toAgent.WriteLineAsync(JsonSerializer.Serialize(frame).AsMemory(), token);
            await toAgent.FlushAsync(token);
        }

        async Task<JsonElement> ReadResultAsync(int expectedId)
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var line = await fromAgent.ReadLineAsync(cancellationToken);
                if (line is null)
                    throw Refuse("closed");
                JsonDocument doc;
                try { doc = JsonDocument.Parse(line); }
                catch (JsonException) { throw Refuse("invalid_frame"); }
                using (doc)
                {
                    var frame = doc.RootElement;
                    if (ReadString(frame, "jsonrpc") != "2.0")
                        throw Refuse("invalid_frame");
                    var hasId = frame.TryGetProperty("id", out var id);
                    if (frame.TryGetProperty("method", out var method))
                    {
                        if (method.ValueKind != JsonValueKind.String)
                            throw Refuse("invalid_frame");
                        if (method.GetString() == "session/request_permission" && hasId &&
                            id.ValueKind is JsonValueKind.Number or JsonValueKind.String)
                        {
                            await SendAsync(new
                            {
                                jsonrpc = "2.0", id, result = new { outcome = new { outcome = "cancelled" } }
                            }, cancellationToken);
                            throw Refuse("permission");
                        }
                        if (hasId || !promptAttempted || method.GetString() != "session/update" ||
                            !frame.TryGetProperty("params", out var args) ||
                            ReadString(args, "sessionId") != sessionId ||
                            !args.TryGetProperty("update", out var update) ||
                            ReadString(update, "sessionUpdate") != "agent_message_chunk" ||
                            !update.TryGetProperty("content", out var content) ||
                            ReadString(content, "type") != "text" ||
                            ReadString(content, "text") is not { } text)
                            throw Refuse("unexpected_update");
                        onText(text);
                        continue;
                    }
                    if (!hasId || id.ValueKind != JsonValueKind.Number ||
                        !id.TryGetInt32(out var responseId) || responseId != expectedId ||
                        frame.TryGetProperty("error", out _) ||
                        !frame.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.Object)
                        throw Refuse("rpc_result");
                    return result.Clone();
                }
            }
        }
    }

    private static bool IsNeonHigh(JsonElement session)
    {
        if (!session.TryGetProperty("configOptions", out var options) || options.ValueKind != JsonValueKind.Array)
            return false;
        var model = 0;
        var thought = 0;
        foreach (var option in options.EnumerateArray())
        {
            var category = ReadString(option, "category");
            if (category is not ("model" or "thought_level"))
                continue;
            if (ReadString(option, "type") != "select")
                return false;
            if (category == "model")
            {
                if (++model != 1 || ReadString(option, "currentValue") != "gemini-4-neon")
                    return false;
            }
            else if (++thought != 1 || ReadString(option, "currentValue") != "high")
                return false;
        }
        return model == 1 && thought == 1;
    }

    private static string? ReadString(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static InvalidOperationException Refuse(string reason) =>
        new($"antigravity_subscription_offline_{reason}");
}
