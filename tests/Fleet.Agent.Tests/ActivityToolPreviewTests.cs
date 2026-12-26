using Fleet.Agent.Services;

namespace Fleet.Agent.Tests;

/// <summary>
/// Issue #904: clean formatting of non-private <c>call_mcp_tool</c> invocations while keeping
/// secret scrubbing, truncation bounds, and private send/reaction tool suppression intact.
/// </summary>
public sealed class ActivityToolPreviewTests
{
    [Fact]
    public void CallMcpTool_FormatsServerAndTool_WithRedactedArguments()
    {
        var (withArgs, trunc1) = ActivityToolPreview.Format("call_mcp_tool",
            """{"ServerName":"fleet-temporal","ToolName":"temporal_start_workflow","Arguments":{"workflow_type":"Review","token":"secret_tok_99"}}""");
        Assert.False(trunc1);
        Assert.Equal("""fleet-temporal/temporal_start_workflow: {"workflow_type":"Review","token":"[REDACTED]"}""", withArgs);

        var (withQuery, trunc2) = ActivityToolPreview.Format("call_mcp_tool",
            """{"serverName":"fleet-memory","toolName":"memory_search","arguments":{"query":"deploy checklist","project":"fleet"}}""");
        Assert.False(trunc2);
        Assert.Equal("fleet-memory/memory_search: deploy checklist", withQuery);
    }

    [Theory]
    [InlineData("""{"ServerName":"fleet-memory","ToolName":"memory_list","Arguments":{}}""", "fleet-memory/memory_list")]
    [InlineData("""{"ServerName":"fleet-memory","ToolName":"memory_list"}""", "fleet-memory/memory_list")]
    [InlineData("""{"ServerName":"fleet-memory","ToolName":"memory_list","Arguments":null}""", "fleet-memory/memory_list")]
    [InlineData("""{"ToolName":"memory_list","Arguments":{}}""", "memory_list")]
    [InlineData("""{"ToolName":"get_item","Arguments":{"id":"abc"}}""", """get_item: {"id":"abc"}""")]
    public void CallMcpTool_HandlesEmptyAbsentArguments_AndMissingServerName(string args, string expected)
    {
        var (text, truncated) = ActivityToolPreview.Format("call_mcp_tool", args);
        Assert.False(truncated);
        Assert.Equal(expected, text);
    }

    [Fact]
    public void CallMcpTool_BoundsLongPreviews_AndScrubsCommandSecrets()
    {
        var longVal = new string('a', 400);
        var (bounded, truncated) = ActivityToolPreview.Format("call_mcp_tool",
            $$$"""{"ServerName":"fleet-ops","ToolName":"run","Arguments":{"command":"PASSWORD=topsecret99 echo {{{longVal}}}"}}""");

        Assert.True(truncated);
        Assert.True(bounded.Length <= ActivityToolPreview.MaxPreviewChars);
        Assert.StartsWith("fleet-ops/run: PASSWORD=[REDACTED] echo aaa", bounded, StringComparison.Ordinal);
        Assert.DoesNotContain("topsecret99", bounded, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"ServerName":"fleet-telegram","ToolName":"send_message","Arguments":{"chat_id":"-100123","text":"private-body"}}""")]
    [InlineData("""{"serverName":"fleet-comms","toolName":"send_to_owner","arguments":{"text":"private-body"}}""")]
    [InlineData("""{"ServerName":"fleet-comms","ToolName":"send_to_user","Arguments":{"user_id":"u_1","text":"private-body"}}""")]
    [InlineData("""{"ServerName":"fleet-comms","ToolName":"send_to_room","Arguments":{"room_id":"r_1","text":"private-body"}}""")]
    [InlineData("""{"ServerName":"fleet-comms","ToolName":"set_reaction","Arguments":{"event_id":"e1","emoji":"👍"}}""")]
    [InlineData("""{"ServerName":"fleet-telegram","ToolName":"send_to_ceo","Arguments":{"text":"private-body"}}""")]
    [InlineData("""{"ServerName":"fleet-telegram","ToolName":"send_attachment","Arguments":{"chat_id":"1","caption":"private-body"}}""")]
    public void CallMcpTool_PrivateSendAndReactionTools_ReturnToolNameOnly(string args)
    {
        var (text, truncated) = ActivityToolPreview.Format("call_mcp_tool", args);
        Assert.False(truncated);
        Assert.Equal("call_mcp_tool", text);
        Assert.DoesNotContain("private-body", text, StringComparison.Ordinal);
    }
}
