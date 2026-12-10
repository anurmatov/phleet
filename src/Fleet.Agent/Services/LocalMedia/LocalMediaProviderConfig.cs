using System.Text.Json;
using System.Text.Json.Nodes;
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
        var root = input is null ? new JsonObject() : JsonNode.Parse(input) as JsonObject;
        if (root is null || root["mcpServers"] is not (null or JsonObject))
        {
            if (address is not null)
                throw new InvalidDataException("malformed local media provider config");
            return input; // Existing provider parser owns errors on malformed config.
        }
        var servers = (JsonObject?)root["mcpServers"] ?? new JsonObject();
        var reserved = servers.Select(p => p.Key).Where(n => n.Equals(Name, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (reserved.Length == 0 && address is null) return input;
        foreach (var name in reserved) servers.Remove(name);
        if (address is not null)
            servers[Name] = new JsonObject { ["type"] = "http", ["url"] = address.AbsoluteUri };
        if (root["mcpServers"] is null) root["mcpServers"] = servers;
        return JsonSerializer.SerializeToUtf8Bytes(root);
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
