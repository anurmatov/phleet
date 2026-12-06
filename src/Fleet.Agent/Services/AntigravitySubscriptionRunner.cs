using System.Text.Json;
using Fleet.Shared;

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

    // Inputs and observations from the offline driver only. In particular, the observation of
    // effective instructions is not an ACP response field and is not available to the real command.
    internal sealed record OfflineSettings(string Model, string Effort, string Instructions,
        Func<string, string?> ObserveEffectiveInstructions, string AgentName,
        IReadOnlyList<Uri> TrustedMcpOrigins, IReadOnlyList<OfflineMcpServer> McpServers);

    internal sealed record OfflineMcpServer(string Name, Uri Endpoint, string AgentToken);

    internal static async Task<string> RunOfflineAsync(TextReader fromAgent, TextWriter toAgent,
        OfflineEvidence? evidence, Func<string?> currentAccountGeneration, TimeProvider clock,
        OfflineSettings settings, string cwd, string syntheticPrompt, Action<string> onText,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        CheckAdmission();
        if (string.IsNullOrWhiteSpace(settings.Instructions) ||
            !settings.Model.StartsWith("gemini-", StringComparison.Ordinal) ||
            settings.Effort is not ("low" or "medium" or "high" or "extra" or "max"))
            throw Refuse("configuration");
        var mcpServers = EncodeServers(settings);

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

            if (!Advertises(init, "agentCapabilities", "_meta", "antigravity", "systemPrompt", "append"))
                throw Refuse("instructions_unsupported");
            if (mcpServers.Length != 0 && !Advertises(init, "agentCapabilities", "mcpCapabilities", "http"))
                throw Refuse("mcp_unsupported");

            await SendAsync(new
            {
                jsonrpc = "2.0", id = 2, method = "session/new",
                @params = new
                {
                    cwd, mcpServers,
                    _meta = new { antigravity = new { systemPrompt = new { append = settings.Instructions } } }
                }
            }, cancellationToken);
            var session = await ReadResultAsync(2);
            sessionId = ReadString(session, "sessionId");
            if (string.IsNullOrWhiteSpace(sessionId))
                throw Refuse("session_selection");

            var nextId = 3;
            var options = session;
            await SelectAsync("model", settings.Model);
            await SelectAsync("thought_level", settings.Effort);
            if (ReadString(FindOption(options, "model"), "currentValue") != settings.Model ||
                ReadString(FindOption(options, "thought_level"), "currentValue") != settings.Effort)
                throw Refuse("session_selection");

            if (!string.Equals(settings.ObserveEffectiveInstructions(sessionId), settings.Instructions, StringComparison.Ordinal))
                throw Refuse("instructions_unverified");
            cancellationToken.ThrowIfCancellationRequested();
            CheckAdmission();
            // A partial or failed write is ambiguous; never send this prompt again.
            promptAttempted = true;
            await SendAsync(new
            {
                jsonrpc = "2.0", id = nextId, method = "session/prompt",
                @params = new { sessionId, prompt = new[] { new { type = "text", text = syntheticPrompt } } }
            }, cancellationToken);
            var terminal = await ReadResultAsync(nextId);
            cancellationToken.ThrowIfCancellationRequested();
            if (ReadString(terminal, "stopReason") != "end_turn")
                throw Refuse("terminal");
            return "end_turn";

            async Task SelectAsync(string category, string value)
            {
                var option = FindOption(options, category);
                if (ReadString(option, "currentValue") == value)
                    return;
                var configId = ReadString(option, "id");
                if (string.IsNullOrWhiteSpace(configId) || !option.TryGetProperty("options", out var choices) ||
                    choices.ValueKind != JsonValueKind.Array ||
                    !choices.EnumerateArray().Any(choice => ReadString(choice, "value") == value))
                    throw Refuse("session_selection");

                var id = nextId++;
                await SendAsync(new
                {
                    jsonrpc = "2.0", id, method = "session/set_config_option",
                    @params = new { sessionId, configId, value }
                }, cancellationToken);
                options = await ReadResultAsync(id);
                if ((ReadString(options, "sessionId") is { } reported && reported != sessionId) ||
                    ReadString(FindOption(options, category), "currentValue") != value)
                    throw Refuse("session_selection");
            }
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

    private static bool Advertises(JsonElement node, params string[] path)
    {
        foreach (var key in path)
            if (node.ValueKind != JsonValueKind.Object || !node.TryGetProperty(key, out node))
                return false;
        return node.ValueKind == JsonValueKind.True;
    }

    private static JsonElement FindOption(JsonElement session, string category)
    {
        if (!session.TryGetProperty("configOptions", out var options) || options.ValueKind != JsonValueKind.Array)
            throw Refuse("session_selection");
        JsonElement match = default;
        foreach (var option in options.EnumerateArray())
        {
            if (ReadString(option, "category") != category)
                continue;
            if (match.ValueKind != JsonValueKind.Undefined || ReadString(option, "type") != "select")
                throw Refuse("session_selection");
            match = option;
        }
        return match.ValueKind == JsonValueKind.Undefined ? throw Refuse("session_selection") : match;
    }

    private static object[] EncodeServers(OfflineSettings settings)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return settings.McpServers.Select(server =>
        {
            var endpoint = server.Endpoint;
            var token = server.AgentToken.Split('.');
            if (string.IsNullOrWhiteSpace(server.Name) || !names.Add(server.Name) ||
                !endpoint.IsAbsoluteUri || endpoint.Scheme != Uri.UriSchemeHttps ||
                endpoint.UserInfo.Length != 0 || endpoint.Fragment.Length != 0 ||
                !settings.TrustedMcpOrigins.Any(origin => origin.IsAbsoluteUri &&
                    origin.Scheme == endpoint.Scheme && origin.Port == endpoint.Port &&
                    origin.IdnHost.Equals(endpoint.IdnHost, StringComparison.OrdinalIgnoreCase)) ||
                token.Length != 4 || token[0] != AgentIdentityTokens.Version ||
                token[1] != AgentIdentityTokens.PurposeAgent || token[2] != settings.AgentName ||
                !AgentIdentityTokens.IsValidSubject(token[2]) || token[3].Length == 0 ||
                token[3].Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')))
                throw Refuse("mcp_configuration");

            return (object)new
            {
                type = "http", name = server.Name, url = endpoint.AbsoluteUri,
                headers = new[] { new { name = "Authorization", value = $"Bearer {server.AgentToken}" } }
            };
        }).ToArray();
    }

    private static string? ReadString(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static InvalidOperationException Refuse(string reason) =>
        new($"antigravity_subscription_offline_{reason}");
}
