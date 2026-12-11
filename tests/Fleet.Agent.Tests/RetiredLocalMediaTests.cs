using System.Text;
using System.Text.Json;
using Fleet.Agent.Configuration;
using Fleet.Agent.Interfaces;
using Fleet.Agent.Prepare;
using Fleet.Agent.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Fleet.Agent.Tests;

/// <summary>
/// #660: the agent-local media tool is retired. A stale <c>mcp__local-media__send_media</c> grant
/// and stale <c>local-media</c> server entries (any case) start no listener and reach no provider:
/// not the Codex <c>config.toml</c>, not the Antigravity <c>mcp_config.json</c>, not the MCP
/// configuration Claude loads. The grant confers nothing, <c>send_message</c> included.
/// </summary>
public sealed class RetiredLocalMediaTests : IDisposable
{
    private const string StaleGrant = "mcp__local-media__send_media";
    private const string StaleUrl = "http://127.0.0.1:8092/local-media/v1/mcp";

    private static readonly string StaleMcpJson = $$$"""
        {"mcpServers":{
          "LOCAL-MEDIA":{"type":"http","url":"{{{StaleUrl}}}"},
          "memory-example":{"type":"http","url":"https://memory.example.test/mcp"},
          "Local-Media":{"type":"http","url":"{{{StaleUrl}}}"},
          "fleet-telegram":{"type":"http","url":"https://telegram.example.test/mcp"},
          "local-media":{"type":"http","url":"{{{StaleUrl}}}"}},
         "other":{"local-media":"kept"}}
        """;

    private const string CleanMcpJson =
        """{"mcpServers":{"memory-example":{"type":"http","url":"https://memory.example.test/mcp"}}}""";

    private readonly string _root = Path.Combine(TestTemp.Root, "retired-local-media-" + Guid.NewGuid().ToString("N"));

    public RetiredLocalMediaTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    // ── Codex and Gemini: prepare config ─────────────────────────────────────

    [Theory]
    [InlineData("codex")]
    [InlineData("gemini")]
    public void Prepare_StaleGrantAndEntries_PublishNoLocalMediaServer(string provider)
    {
        var paths = new PreparePaths(_root, "/root");
        Directory.CreateDirectory(paths.AppDirectory);
        Directory.CreateDirectory(Path.GetDirectoryName(paths.McpJson)!);
        File.WriteAllText(paths.McpJson, StaleMcpJson);
        File.WriteAllText(paths.Appsettings, JsonSerializer.Serialize(new
        {
            Agent = new
            {
                Name = "agent1", Role = "test", Model = "test", Provider = provider,
                WorkDir = Path.GetDirectoryName(paths.McpJson),
                AllowedTools = new[] { StaleGrant, "mcp__fleet-telegram__send_to_ceo", "mcp__memory-example__memory_search" },
            },
        }));

        // A provider file from an earlier start that still publishes the endpoint.
        var config = provider == "codex" ? paths.CodexConfig : paths.AntigravityMcpConfig;
        Directory.CreateDirectory(Path.GetDirectoryName(config)!);
        File.WriteAllText(config, provider == "codex"
            ? $"[mcp_servers.local-media]\nurl = \"{StaleUrl}\"\n"
            : "{\"mcpServers\":{\"local-media\":{\"httpUrl\":\"" + StaleUrl + "\"}}}");

        var stderr = new StringWriter();
        Assert.Equal(0, EntrypointPrepare.Run(["config", "--root", _root], TextWriter.Null, stderr,
            key => key == "HOME" ? "/root" : null));

        var text = File.ReadAllText(config);
        Assert.DoesNotContain("local-media", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("8092", text, StringComparison.Ordinal);
        Assert.DoesNotContain("send_media", text, StringComparison.Ordinal);
        Assert.Contains("memory-example", text, StringComparison.Ordinal);
        Assert.Contains("fleet-telegram", text, StringComparison.Ordinal);
        if (provider == "codex")
        {
            // The stale grant enables nothing on the shared Telegram server.
            Assert.Contains("[mcp_servers.fleet-telegram]\nurl = \"https://telegram.example.test/mcp\"\nenabled_tools = [\"send_to_ceo\"]\n", text);
            Assert.DoesNotContain("send_message", text, StringComparison.Ordinal);
        }
        Assert.DoesNotContain("local-media", stderr.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void WithoutRetiredLocalMedia_ReturnsTheInputItselfWhenNoServerIsNamed()
    {
        var input = Encoding.UTF8.GetBytes(CleanMcpJson);
        Assert.Same(input, EntrypointPrepare.WithoutRetiredLocalMedia(input));
        Assert.Null(EntrypointPrepare.WithoutRetiredLocalMedia(null));

        // Not an object, or no server list: the provider's own parser owns those.
        foreach (var other in new[] { "[]", "null", """{"mcpServers":"x"}""", """{"other":{"local-media":{}}}""" })
        {
            var bytes = Encoding.UTF8.GetBytes(other);
            Assert.Same(bytes, EntrypointPrepare.WithoutRetiredLocalMedia(bytes));
        }
    }

    [Fact]
    public void WithoutRetiredLocalMedia_RemovesEveryCaseInEveryCopyOfTheServerList()
    {
        var input = $$$"""{"a":1,"mcpServers":{"Local-Media":{"url":"{{{StaleUrl}}}"},"x":{"url":"https://x.example.test"}},"mcpServers":{"LOCAL-MEDIA":{"url":"{{{StaleUrl}}}"},"y":{"url":"https://y.example.test"}""" + "}}";

        var output = Encoding.UTF8.GetString(EntrypointPrepare.WithoutRetiredLocalMedia(Encoding.UTF8.GetBytes(input))!);

        Assert.Equal("""{"a":1,"mcpServers":{"x":{"url":"https://x.example.test"}},"mcpServers":{"y":{"url":"https://y.example.test"}}}""", output);
    }

    [Fact]
    public void WithoutRetiredLocalMedia_MalformedJsonThrows() =>
        Assert.ThrowsAny<JsonException>(() => EntrypointPrepare.WithoutRetiredLocalMedia("""{"mcpServers":{"local-media":"""u8.ToArray()));

    // ── Claude: the configuration the child loads ───────────────────────────

    [Fact]
    public async Task Claude_StaleEntries_LoadsAnOwnerOnlyCopyWithoutTheServer()
    {
        var workspace = File.ReadAllText(WriteWorkspaceMcpJson(StaleMcpJson));
        string copy;
        await using (var executor = CreateClaudeExecutor())
        {
            copy = Assert.IsType<string>(McpConfigArgument(executor.BuildArgsForTests()));
            Assert.NotEqual(Path.Combine(_root, ".mcp.json"), copy);

            var text = File.ReadAllText(copy);
            Assert.DoesNotContain("local-media\":{", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("8092", text, StringComparison.Ordinal);
            Assert.Contains("memory-example", text, StringComparison.Ordinal);
            Assert.Contains("fleet-telegram", text, StringComparison.Ordinal);
            Assert.Contains("\"other\":{\"local-media\":\"kept\"}", text, StringComparison.Ordinal);
            if (!OperatingSystem.IsWindows())
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(copy));
            // The temporary name it was written under is gone.
            Assert.Equal([copy], Directory.GetFiles(Path.GetDirectoryName(copy)!, Path.GetFileName(copy) + "*"));

            // A later start replaces the copy at the same path.
            Assert.Equal(copy, McpConfigArgument(executor.BuildArgsForTests()));
        }

        Assert.False(File.Exists(copy));
        Assert.Equal(workspace, File.ReadAllText(Path.Combine(_root, ".mcp.json")));
    }

    [Fact]
    public async Task Claude_NoStaleEntry_LoadsAPrivateSnapshot_ThatALaterWorkspaceEditCannotChange()
    {
        var declared = WriteWorkspaceMcpJson(CleanMcpJson);
        await using var executor = CreateClaudeExecutor();

        // A clean file is loaded through the same private snapshot, byte for byte, never the workspace file.
        var copy = Assert.IsType<string>(McpConfigArgument(executor.BuildArgsForTests()));
        Assert.NotEqual(declared, copy);
        Assert.Equal(File.ReadAllBytes(declared), File.ReadAllBytes(copy));
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(copy));

        // Restoring a stale entry in the workspace before launch leaves it out of what the child loads.
        File.WriteAllText(declared, StaleMcpJson);
        Assert.DoesNotContain("8092", File.ReadAllText(copy), StringComparison.Ordinal);
        Assert.DoesNotContain("local-media\":{", File.ReadAllText(copy), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Claude_FileThatCannotBeChecked_IsNotLoaded()
    {
        WriteWorkspaceMcpJson($$"""{"mcpServers":{"local-media":{"type":"http","url":"{{StaleUrl}}"}""");
        await using var executor = CreateClaudeExecutor();
        Assert.Null(McpConfigArgument(executor.BuildArgsForTests()));
    }

    [Fact]
    public async Task Claude_NoFile_LoadsNone()
    {
        await using var executor = CreateClaudeExecutor();
        Assert.Null(McpConfigArgument(executor.BuildArgsForTests()));
    }

    private string WriteWorkspaceMcpJson(string text)
    {
        var path = Path.Combine(_root, ".mcp.json");
        File.WriteAllText(path, text);
        return path;
    }

    private ClaudeExecutor CreateClaudeExecutor()
    {
        var options = Options.Create(new AgentOptions
        {
            Name = "agent1", Role = "test", WorkDir = _root, Provider = "claude", Model = "test",
            AllowedTools = [StaleGrant],
        });
        return new ClaudeExecutor(options, NullLogger<ClaudeExecutor>.Instance, new PromptBuilder(options, NullLogger<PromptBuilder>.Instance));
    }

    private static string? McpConfigArgument(string args)
    {
        const string flag = "--mcp-config \"";
        var start = args.IndexOf(flag, StringComparison.Ordinal);
        if (start < 0) return null;
        start += flag.Length;
        return args[start..args.IndexOf('"', start)];
    }

    // ── no listener ──────────────────────────────────────────────────────────

    [Fact]
    public void StaleGrantAndBotToken_RegisterNoOtherHostedService()
    {
        var withGrant = HostedServiceTypes(grant: true);
        Assert.Equal(HostedServiceTypes(grant: false), withGrant);
        Assert.DoesNotContain(withGrant, type => type.Contains("Media", StringComparison.OrdinalIgnoreCase));
    }

    private string[] HostedServiceTypes(bool grant)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        var settings = new Dictionary<string, string?>
        {
            ["Agent:Name"] = "agent1", ["Agent:Role"] = "test", ["Agent:WorkDir"] = _root, ["Agent:Provider"] = "claude",
            ["Telegram:BotToken"] = "123456789:AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA",
            ["Telegram:AttachmentDir"] = Path.Combine(_root, "attachments"),
        };
        if (grant)
            settings["Agent:AllowedTools:0"] = StaleGrant;
        builder.Configuration.AddInMemoryCollection(settings);
        builder.Services.AddAgentCoreServices(builder.Configuration);
        builder.Services.AddAgentDaemonServices(builder.Configuration);
        using var host = builder.Build();
        return host.Services.GetServices<IHostedService>().Select(service => service.GetType().FullName!).ToArray();
    }

    [Fact]
    public void Assembly_HasNoLocalMediaTypes()
    {
        string[] retired = ["LocalMediaListener", "LocalMediaProviderConfig", "SendMediaTool", "OutboxFile", "MediaFormat", "LocalMediaBot"];
        var types = typeof(AgentTransport).Assembly.GetTypes();
        Assert.DoesNotContain(types, type => type.Namespace?.Contains("LocalMedia", StringComparison.Ordinal) == true);
        Assert.DoesNotContain(types, type => retired.Contains(type.Name));
        // The reserved server name stays, so stale entries keep being removed.
        Assert.Equal("local-media", EntrypointPrepare.RetiredLocalMediaServer);
    }
}
