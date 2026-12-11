using System.Text.Json;
using Fleet.Agent.Configuration;
using Fleet.Agent.Prepare;
using Fleet.Shared;

namespace Fleet.Agent.Services.LocalMedia;

/// <summary>Publishes the reserved MCP server from the owned listener, never from static configuration.</summary>
public sealed class LocalMediaProviderConfig : IDisposable
{
    internal const string Name = "local-media";
    internal string? ClaudePath { get; private set; }

    internal void Publish(AgentOptions agent, Uri address, PreparePaths paths)
    {
        switch (AgentProviders.Normalize(agent.Provider))
        {
            case AgentProviders.Claude:
                var path = Path.GetTempFileName();
                try
                {
                    var declared = Path.Combine(agent.WorkDir, ".mcp.json");
                    var input = File.Exists(declared) ? File.ReadAllBytes(declared) : null;
                    EntrypointPrepare.WriteOwnerOnly(path,
                        System.Text.Encoding.UTF8.GetString(WithOwnedServer(input, address)!));
                    ClaudePath = path;
                }
                catch
                {
                    File.Delete(path);
                    throw;
                }
                break;
            case AgentProviders.Codex:
            case AgentProviders.Gemini:
                EntrypointPrepare.PublishLocalMedia(agent, paths, address);
                break;
        }
    }

    // The raw generated file is read-only. Remove any older or manually supplied entry before
    // building provider config. Only an in-process successful Kestrel bind may add it back.
    internal static byte[]? WithOwnedServer(byte[]? input, Uri? address)
    {
        if (input is null && address is null) return null;
        using var document = JsonDocument.Parse(input ?? "{}"u8.ToArray());
        var root = document.RootElement;
        var isObject = root.ValueKind == JsonValueKind.Object;
        JsonElement servers = default;
        if (isObject) root.TryGetProperty("mcpServers", out servers);
        if (!isObject || servers.ValueKind is not (JsonValueKind.Object or JsonValueKind.Null or JsonValueKind.Undefined))
        {
            if (address is not null)
                throw new InvalidDataException("malformed local media provider config");
            return input; // Existing provider parser owns errors on malformed config.
        }

        var hasServers = servers.ValueKind == JsonValueKind.Object;
        if (address is null && (!hasServers || !servers.EnumerateObject().Any(item => IsReserved(item.Name))))
            return input;

        // Copy the JSON verbatim in meaning, including repeated unrelated keys. Codex's
        // compatibility parser deliberately keeps the last value for those keys.
        using var output = new MemoryStream();
        using (var writer = new Utf8JsonWriter(output))
        {
            writer.WriteStartObject();
            foreach (var property in root.EnumerateObject())
                if (!property.NameEquals("mcpServers")) property.WriteTo(writer);
            writer.WriteStartObject("mcpServers");
            if (hasServers)
                foreach (var server in servers.EnumerateObject())
                    if (!IsReserved(server.Name)) server.WriteTo(writer);
            if (address is not null)
            {
                writer.WriteStartObject(Name);
                writer.WriteString("type", "http");
                writer.WriteString("url", address.AbsoluteUri);
                writer.WriteEndObject();
            }
            writer.WriteEndObject();
            writer.WriteEndObject();
        }
        return output.ToArray();

        static bool IsReserved(string name) => name.Equals(Name, StringComparison.OrdinalIgnoreCase);
    }

    public void Dispose()
    {
        if (ClaudePath is { } path)
        {
            ClaudePath = null;
            try { File.Delete(path); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
