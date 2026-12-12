using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Fleet.Agent.Prepare;

/// <summary>
/// Builds the Codex CLI's <c>~/.codex/config.toml</c>: the orchestrator-generated root settings
/// first, then one <c>[mcp_servers.&lt;name&gt;]</c> table per URL server with its
/// <c>enabled_tools</c> whitelist.
/// </summary>
public static class CodexConfigToml
{
    /// <summary>The prefix of an MCP tool grant: <c>mcp__&lt;server&gt;__&lt;tool&gt;</c>.</summary>
    public const string McpToolPrefix = "mcp__";

    public static string Build(string rootToml, byte[]? mcpJson, IReadOnlyList<string> allowedTools, bool mcpHeaderSupport, Action<string> warn)
    {
        var toml = new StringBuilder();
        if (mcpJson is not null)
        {
            using var document = JsonDocument.Parse(new UTF8Encoding(false).GetString(mcpJson));
            var servers = ParseServers(document.RootElement);
            var prefixes = servers.Select(server => McpToolPrefix + server.Key + "__").ToArray();
            // A flat grant can name two servers if one name extends another with "__".
            // Reject it for both rather than guessing which server the operator meant.
            var unambiguous = allowedTools.Where(tool => prefixes.Count(prefix =>
                tool.StartsWith(prefix, StringComparison.Ordinal)) == 1).ToArray();

            foreach (var (name, server) in servers)
            {
                if (server.ValueKind == JsonValueKind.Null)
                    throw new InvalidOperationException($"MCP server '{name}' is null");
                if (server.ValueKind != JsonValueKind.Object)
                    continue;
                if (!TryGetLast(server, "url", out var urlElement) || urlElement.ValueKind != JsonValueKind.String)
                    continue;
                var url = urlElement.GetString();
                if (string.IsNullOrEmpty(url))
                    continue;

                var headers = ParseHeaders(name, server);
                // Fail closed: do not turn an authenticated server into a header-less one.
                if (headers.Count > 0 && !mcpHeaderSupport)
                {
                    warn($"WARN: skipping MCP server '{name}' (headers unsupported by pinned codex CLI)");
                    continue;
                }

                var prefix = McpToolPrefix + name + "__";
                var enabled = unambiguous
                    .Where(t => t.Length > prefix.Length && t.StartsWith(prefix, StringComparison.Ordinal))
                    .Select(t => t[prefix.Length..])
                    .ToList();

                toml.Append("[mcp_servers.").Append(name).Append("]\n");
                toml.Append("url = ").Append(BasicString(url)).Append('\n');
                if (headers.Count > 0)
                {
                    var pairs = headers.Select(p => BasicString(p.Key) + " = " + BasicString(p.Value));
                    toml.Append("http_headers = { ").Append(string.Join(", ", pairs)).Append(" }\n");
                }
                // Omission means every advertised tool. An empty filter means none.
                toml.Append("enabled_tools = [").Append(string.Join(", ", enabled.Select(BasicString))).Append("]\n");
                toml.Append('\n');
            }
        }

        var tables = toml.ToString();
        return rootToml.Length > 0 && tables.Length > 0 ? rootToml + "\n" + tables : rootToml + tables;
    }

    private static List<KeyValuePair<string, JsonElement>> ParseServers(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Null)
            throw new InvalidOperationException(".mcp.json is null");
        if (root.ValueKind != JsonValueKind.Object
            || !TryGetLast(root, "mcpServers", out var servers)
            || servers.ValueKind != JsonValueKind.Object)
            return [];

        return DistinctProperties(servers);
    }

    private static List<KeyValuePair<string, string>> ParseHeaders(string serverName, JsonElement server)
    {
        if (!TryGetLast(server, "headers", out var headers)
            || headers.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return [];

        if (headers.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException($"MCP server '{serverName}' has headers that are not an object");

        var result = new List<KeyValuePair<string, string>>();
        foreach (var (key, value) in DistinctProperties(headers))
        {
            var text = value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : value.GetRawText();
            result.Add(new KeyValuePair<string, string>(key, text));
        }
        return result;
    }

    /// <summary>Deduplicates repeated keys keeping first-seen order and last-seen value (matching JSON.parse).</summary>
    private static List<KeyValuePair<string, JsonElement>> DistinctProperties(JsonElement obj)
    {
        var order = new List<string>();
        var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var prop in obj.EnumerateObject())
        {
            if (!values.ContainsKey(prop.Name))
                order.Add(prop.Name);
            values[prop.Name] = prop.Value;
        }
        return order.Select(k => new KeyValuePair<string, JsonElement>(k, values[k])).ToList();
    }

    private static string BasicString(string value)
    {
        var result = new StringBuilder().Append('"');
        // TOML escapes must be Unicode scalars, not the UTF-16 halves used by JSON.
        foreach (var rune in value.EnumerateRunes())
        {
            result.Append(rune.Value switch
            {
                '"' => "\\\"",
                '\\' => "\\\\",
                '\b' => "\\b",
                '\t' => "\\t",
                '\n' => "\\n",
                '\f' => "\\f",
                '\r' => "\\r",
                < 0x20 or 0x7f => "\\u" + rune.Value.ToString("X4", CultureInfo.InvariantCulture),
                _ => rune.ToString(),
            });
        }
        return result.Append('"').ToString();
    }

    private static bool TryGetLast(JsonElement obj, string name, out JsonElement value)
    {
        value = default;
        var found = false;
        foreach (var property in obj.EnumerateObject())
        {
            if (!property.NameEquals(name)) continue;
            value = property.Value;
            found = true;
        }
        return found;
    }
}
