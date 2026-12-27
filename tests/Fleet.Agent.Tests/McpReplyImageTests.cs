using System.Text.Json;
using System.Text.Json.Nodes;
using Fleet.Agent.Abstractions;
using Fleet.Agent.Models;
using Fleet.Agent.Services;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Fleet.Agent.Tests;

public sealed class McpReplyImageTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"mcp-reply-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public void InvalidAndOversizeImagesAreDroppedWithoutLoggingBytesAndCountIsBounded()
    {
        const string rejected = "do-not-log-invalid-payload";
        var log = new CapturingLogger<TurnMcpImages>();
        var buffer = new TurnMcpImages(log);
        buffer.Capture([
            Block("image/png", rejected), Block("image/svg+xml", "AQ=="), Block("image/webp", ""),
            Block("image/png", Convert.ToBase64String(new byte[TurnMcpImages.MaxBytes + 1])),
            Block("image/png", "AQ=="), Block("image/jpeg", "Ag=="), Block("image/webp", "Aw=="),
            Block("image/png", "BA=="), Block("image/png", "BQ=="),
        ]);

        Assert.Equal(new byte[] { 1, 2, 3, 4 }, buffer.Images!.Select(image => Assert.Single(image.Bytes)).ToArray());
        Assert.Equal(["mcp-image.png", "mcp-image.jpg", "mcp-image.webp", "mcp-image.png"],
            buffer.Images!.Select(image => image.FileName));
        var warning = Assert.Single(log.Entries);
        Assert.Equal(LogLevel.Warning, warning.Level);
        Assert.DoesNotContain(rejected, warning.Message);
        Assert.DoesNotContain("BQ==", warning.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExplicitImagesAreStreamedToTheReplyChatAndNeverPersisted(bool tools)
    {
        var rig = ReplyRig.Build(_root, showStats: tools);
        var uploads = new List<byte[]>();
        rig.Bot.ObservePhoto = upload => uploads.Add(Assert.IsType<MemoryStream>(upload.Content).ToArray());
        const string text = "Here are the captures. [IMAGE:mcp:1][IMAGE:mcp][IMAGE:mcp:2][IMAGE:mcp:99]";
        var result = new AgentProgress
        {
            Summary = text, EventType = "result", FinalResult = text,
            Stats = tools ? GoldenRow.Stats() : null,
            McpImages = [new([3, 2, 1], "mcp-image.png"), new([6, 5, 4], "mcp-image.jpg")],
        };
        await rig.RunTurnAsync(GoldenRow.Chat, tools ? [ReplyRig.ToolStep("capture", "{}"), result] : [result]);

        Assert.Collection(uploads,
            bytes => Assert.Equal(new byte[] { 3, 2, 1 }, bytes),
            bytes => Assert.Equal(new byte[] { 6, 5, 4 }, bytes));
        Assert.All(rig.Bot.Calls, call =>
        {
            Assert.Equal(GoldenRow.Chat, call.ChatId);
            Assert.DoesNotContain("[IMAGE:mcp", call.Text ?? "");
        });
        var journaled = Assert.Single(rig.Spool!.Pending()).Record;
        Assert.Contains("Here are the captures.", journaled["text"]!.GetValue<string>());
        var journalJson = journaled.ToJsonString();
        Assert.DoesNotContain("[IMAGE:mcp", journalJson);
        Assert.DoesNotContain("AwIB", journalJson);
        Assert.DoesNotContain("BgUE", journalJson);
        Assert.True(journaled["attachments"] is null or JsonArray { Count: 0 });
        Assert.All(Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories), path =>
        {
            Assert.StartsWith(Path.Combine(_root, "spool") + Path.DirectorySeparatorChar, path);
            Assert.Equal(".json", Path.GetExtension(path));
        });
    }

    [Theory]
    [InlineData(false, "No attachment requested.", true)]
    [InlineData(true, "No attachment requested.", true)]
    [InlineData(false, "Unavailable [IMAGE:mcp:0][IMAGE:mcp:2][IMAGE:mcp:missing]", true)]
    [InlineData(true, "Unavailable [IMAGE:mcp:0][IMAGE:mcp:2][IMAGE:mcp:missing]", true)]
    [InlineData(false, "Unavailable [IMAGE:mcp]", false)]
    [InlineData(true, "Unavailable [IMAGE:mcp]", false)]
    public async Task NoMatchingMarkerNeverSendsPhotosOrLeaksMarkerText(bool tools, string text, bool captured)
    {
        var rig = ReplyRig.Build(_root);
        await rig.Transport.SendReplyAsync(GoldenRow.Chat,
            new AgentReply(text, ToolBlockHtml: tools ? "\n<blockquote expandable>capture</blockquote>" : "")
            {
                McpImages = captured ? [new([1], "mcp-image.png")] : null,
            }, OutboundOrigin.Human);
        var sent = Assert.Single(rig.Bot.Calls);
        Assert.Equal("sendMessage", sent.Method);
        Assert.DoesNotContain("[IMAGE:", sent.Text);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // #930: a photo alone is an answer, also after the agent reacted to a message
    public async Task NewCommandStreamsOnePhotoToTheOriginatingChat(bool reacted)
    {
        var rig = ReplyRig.Build(_root);
        var uploads = new List<byte[]>();
        rig.Bot.ObservePhoto = upload => uploads.Add(Assert.IsType<MemoryStream>(upload.Content).ToArray());
        await rig.RunTurnAsync(GoldenRow.Chat, [new AgentProgress
        {
            Summary = "capture ready", EventType = "result", FinalResult = "[IMAGE:mcp]",
            McpImages = [new([1, 2, 3], "mcp-image.png")], Reacted = reacted,
        }], source: TaskSource.NewCommand);

        Assert.Equal(GoldenRow.Chat, Assert.Single(rig.Bot.Calls, call => call.Method == "sendPhoto").ChatId);
        Assert.Equal(new byte[] { 1, 2, 3 }, Assert.Single(uploads));
    }

    [Fact]
    public async Task NoDestinationOrOperationalReplyCannotSendImages()
    {
        var rig = ReplyRig.Build(_root);
        var reply = new AgentReply("result [IMAGE:mcp]") { McpImages = [new([1], "mcp-image.png")] };
        await rig.Transport.SendReplyAsync(0, reply, OutboundOrigin.Human);
        await rig.Transport.SendReplyAsync(1L << 56, reply, OutboundOrigin.Human);
        Assert.Empty(rig.Bot.Calls);
        await rig.Transport.SendReplyAsync(GoldenRow.Chat, reply, OutboundOrigin.Relay);
        Assert.Equal("result", Assert.Single(rig.Bot.Calls).Text);
    }

    [Fact]
    public async Task HeadlessTaskCompletionOmitsMcpMarkers()
    {
        var rig = ReplyRig.Build(_root);
        const string text = "result[IMAGE:mcp]";
        var manager = rig.Manager([new AgentProgress
        {
            Summary = text, EventType = "result", FinalResult = text,
            McpImages = [new([1], "mcp-image.png")],
        }]);
        var completion = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        manager.OnTaskCompleted += (_, body, _, _, _, _, _, _) => completion.TrySetResult(body);
        _ = manager.StartTask(0, "question", "question", isSessionTask: false, source: TaskSource.Bridge);

        Assert.Equal("result", await completion.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Empty(rig.Bot.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NonTelegramSinkGetsOnlyComposedTextAndSerializationExcludesImageBytes(bool tools)
    {
        var sink = Substitute.For<IMessageSink>();
        var reply = new AgentReply("result[IMAGE:mcp]", ToolBlockHtml: tools ? "\n<b>capture</b>" : "")
        {
            McpImages = [new([1, 2, 3], "mcp-image.png")],
        };
        await sink.SendReplyByOriginAsync(0, reply, OutboundOrigin.Human);
        if (tools)
            await sink.Received(1).SendHtmlTextAsync(0, "result\n<b>capture</b>");
        else
            await sink.Received(1).SendTextAsync(0, "result");

        Assert.DoesNotContain("AQID", JsonSerializer.Serialize(reply));
        Assert.DoesNotContain("mcp-image.png", JsonSerializer.Serialize(reply));
    }

    private static JsonObject Block(string mime, string data) =>
        new() { ["type"] = "image", ["mimeType"] = mime, ["data"] = data };
}
