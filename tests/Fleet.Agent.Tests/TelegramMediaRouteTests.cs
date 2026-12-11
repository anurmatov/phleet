using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Fleet.Agent.Abstractions;
using Fleet.Agent.Configuration;
using Fleet.Agent.Interfaces;
using Fleet.Agent.Models;
using Fleet.Agent.Prepare;
using Fleet.Agent.Services;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Fleet.Agent.Tests;

/// <summary>
/// #648, the agent side of reply media: the <c>[IMAGE:]</c> and <c>[FILE:]</c> markers, the private
/// outbox, the request to <c>fleet-telegram</c> (against a fake route standing in for the service),
/// the outcomes and notices, the journal and the relay redaction, and the retired local tool (AC12).
/// Synthetic data only. Needs Linux with a separate tmpfs at <c>/dev/shm</c>, as an agent container has.
/// </summary>
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
public sealed class TelegramMediaRouteTests : IDisposable
{
    private const long User = GoldenRow.Chat;
    private const long Group = -1001000000001;
    private const long OtherGroup = -1001000000002;
    private const string Unknown = AgentTransport.MediaUnknownNotice;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "media-route-" + Guid.NewGuid().ToString("N"));
    private readonly List<ReplyRig> _rigs = [];

    internal static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jRZkAAAAASUVORK5CYII=");

    public void Dispose()
    {
        foreach (var rig in _rigs) rig.DeleteOutbox();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private ReplyRig Rig(string name, bool journal = true, Action<TelegramOptions>? telegram = null,
        bool privateShm = true, ILogger<AgentTransport>? logger = null)
    {
        var rig = ReplyRig.Build(Path.Combine(_root, name), journal: journal, extraAllowedGroups: [Group, OtherGroup],
            configureTelegram: telegram, privateShm: privateShm, logger: logger);
        _rigs.Add(rig);
        return rig;
    }

    private static Task Reply(ReplyRig rig, string text, long chat = User) =>
        rig.Transport.SendReplyAsync(chat, new AgentReply(text), OutboundOrigin.Human);

    private static IReadOnlyList<string> Texts(ReplyRig rig, long chat = User) =>
        rig.Bot.Calls.Where(c => c.Ok && c.Method == "sendMessage" && c.ChatId == chat).Select(c => c.Text!).ToList();

    private static List<JsonObject> Records(ReplyRig rig) =>
        rig.Spool!.Pending().Select(e => e.Record).OrderBy(r => r["telegram"]!["messageId"]!.GetValue<long>()).ToList();

    private static List<JsonObject> MediaRecords(ReplyRig rig) =>
        Records(rig).Where(r => r["attachments"] is JsonArray { Count: > 0 }).ToList();

    private static AgentProgress Result(string text) => new() { Summary = text, EventType = "result", FinalResult = text };

    // ── marker grammar and kind mapping ─────────────────────────────────────────

    [Theory]
    [InlineData(false, "a.png", "photo")]
    [InlineData(false, "a.jpg", "photo")]
    [InlineData(false, "a.jpeg", "photo")]
    [InlineData(false, "A.PNG", "photo")]
    [InlineData(true, "clip.mp4", "video")]
    [InlineData(true, "sound.mp3", "audio")]
    [InlineData(true, "sheet.pdf", "document")]
    [InlineData(true, "a.png", "document")]
    [InlineData(true, "a.jpg", "document")]
    [InlineData(true, "a.jpeg", "document")]
    public void Each_marker_maps_its_extension_to_one_kind(bool isFile, string name, string kind)
    {
        foreach (var reference in new[] { name, TelegramMediaOutbox.ContainerPrefix + name, $"  {name} " })
        {
            var request = MediaMarkers.Parse(isFile, reference, TelegramMediaOutbox.ContainerPrefix);
            Assert.Null(request.Fault);
            Assert.Equal((kind, name, (long?)null, false), (request.Kind, request.FileName, request.ChatId, request.Explicit));
        }
    }

    [Theory]
    [InlineData(false, "a.pdf")]
    [InlineData(false, "a.mp4")]
    [InlineData(false, "a.gif")]
    [InlineData(true, "a.gif")]
    [InlineData(true, "a.mov")]
    [InlineData(true, "a.txt")]
    [InlineData(true, "noextension")]
    [InlineData(false, "/workspace/a.png")]
    [InlineData(false, "/tmp/a.png")]
    [InlineData(false, "../a.png")]
    [InlineData(false, "dir/a.png")]
    [InlineData(false, "./a.png")]
    [InlineData(false, ".a.png")]
    [InlineData(false, "/dev/shm/agent-media-outbox/../a.png")]
    [InlineData(false, "/dev/shm/agent-media-outbox/sub/a.png")]
    [InlineData(false, "/dev/shm/agent-media-outbox//a.png")]
    [InlineData(false, "/dev/shm/agent-media-outbox/")]
    [InlineData(false, "/dev/shm/a.png")]
    [InlineData(false, "/DEV/SHM/agent-media-outbox/a.png")]
    [InlineData(false, "https://example.test/a.png")]
    [InlineData(false, "~/a.png")]
    [InlineData(false, "a b.png")]
    [InlineData(false, "a\\b.png")]
    public void Anything_but_a_staged_name_of_a_known_kind_is_invalid_media(bool isFile, string reference)
    {
        var request = MediaMarkers.Parse(isFile, reference, TelegramMediaOutbox.ContainerPrefix);
        Assert.Equal(TelegramMediaClient.InvalidMedia, request.Fault);
        Assert.Null(request.FileName);
    }

    [Theory]
    [InlineData("a.png chat_id=7003", 7003L)]
    [InlineData("a.png chat_id=-1001000000001", -1001000000001L)]
    [InlineData("a.png chat_id=007", 7L)]
    [InlineData("a.png chat_id=4503599627370495", 4503599627370495L)]
    [InlineData("a.png chat_id=-4503599627370495", -4503599627370495L)]
    [InlineData("/dev/shm/agent-media-outbox/a.png chat_id=42", 42L)]
    public void A_terminal_chat_id_selects_that_chat(string content, long chat)
    {
        var request = MediaMarkers.Parse(false, content, TelegramMediaOutbox.ContainerPrefix);
        Assert.Null(request.Fault);
        Assert.Equal((chat, true, "a.png"), (request.ChatId, request.Explicit, request.FileName));
    }

    [Theory]
    [InlineData("a.png chat_id=0")]
    [InlineData("a.png chat_id=-0")]
    [InlineData("a.png chat_id=+5")]
    [InlineData("a.png chat_id= 5")]
    [InlineData("a.png chat_id=")]
    [InlineData("a.png chat_id=-")]
    [InlineData("a.png chat_id=5x")]
    [InlineData("a.png chat_id=0x10")]
    [InlineData("a.png chat_id=1e3")]
    [InlineData("a.png chat_id=4503599627370496")]
    [InlineData("a.png chat_id=-4503599627370496")]
    [InlineData("a.png chat_id=72057594037927936")]
    [InlineData("a.png chat_id=72057594037927937")]
    [InlineData("a.png chat_id=9223372036854775808")]
    [InlineData("a.png chat_id=-9223372036854775809")]
    [InlineData("a.png chat_id=5 chat_id=6")]
    [InlineData("a.png chat_id=5chat_id=6")]
    [InlineData("a.png  chat_id=5")]
    [InlineData("a.png\tchat_id=5")]
    [InlineData("a.pngchat_id=5")]
    [InlineData("chat_id=5")]
    [InlineData("a.png CHAT_ID=5")]
    [InlineData("a.png Chat_Id=5")]
    [InlineData("a.png chat_id=5 a.png")]
    public void A_malformed_repeated_zero_overflowing_or_reserved_chat_id_is_refused_without_a_fallback(string content)
    {
        var request = MediaMarkers.Parse(false, content, TelegramMediaOutbox.ContainerPrefix);
        Assert.Equal(TelegramMediaClient.InvalidRequest, request.Fault);
        Assert.Null(request.ChatId);
        Assert.True(request.Explicit);
    }

    // ── one segmentation, one caption rule ──────────────────────────────────────

    [Theory]
    [InlineData("look [IMAGE:a.png]", "look", "")]
    [InlineData("[IMAGE:a.png]\nThe chart shows growth.", "The chart shows growth.", "")]
    [InlineData("intro [IMAGE:a.png] tail", "intro", "tail")]
    [InlineData("[reply_to: 5] look [IMAGE:a.png]", "look", "")]
    [InlineData("synthetic caption [FILE:sample.pdf]", "synthetic caption", "")]
    [InlineData("one [IMAGE:a.png] two [FILE:b.pdf] three", "one", "three")]
    [InlineData("note [IMAGE:a.png chat_id=-1001000000001] tail", null, "note\ntail")]
    [InlineData("note [IMAGE:a.png chat_id=oops] tail", null, "note\ntail")]
    [InlineData("[IMAGE:a.png]", null, "")]
    public void The_renderer_and_the_relay_cut_the_same_caption(string text, string? caption, string relay)
    {
        var layout = MediaMarkers.Split(AgentTransport.ExtractReplyToToken(text).text);
        Assert.Equal(caption, layout.Markers[0].Caption);
        Assert.Equal(relay, ProtocolSanitizer.RelayText(text, rendered: true));
        Assert.DoesNotContain("[IMAGE:", ProtocolSanitizer.RelayText(text, rendered: true));
        Assert.DoesNotContain("[FILE:", ProtocolSanitizer.RelayText(text, rendered: true));
    }

    [Theory]
    [InlineData("")]
    [InlineData("  plain answer with [brackets] and [image:lowercase] \n")]
    [InlineData("[reply_to: 7] no media here ")]
    public void A_text_without_a_marker_reaches_the_relay_unchanged(string text) =>
        Assert.Same(text, ProtocolSanitizer.RelayText(text, rendered: true));

    [Fact]
    public void A_headless_turn_processes_no_marker_so_the_relay_keeps_its_text_and_loses_only_markers()
    {
        Assert.Equal("synthetic caption", ProtocolSanitizer.RelayText("synthetic caption [FILE:sample.pdf]", rendered: false));
        Assert.Equal("a  b", ProtocolSanitizer.RelayText("a [IMAGE:x.png] b", rendered: false));
    }

    // ── the outbox (Linux, separate tmpfs at /dev/shm) ──────────────────────────

    [Fact]
    public void Without_the_private_ipc_proof_or_an_own_bot_the_outbox_is_off()
    {
        var directory = MediaOutboxes.Create("media-off");
        var outbox = new TelegramMediaOutbox(enabled: false, Path.GetFileName(directory));
        Assert.False(outbox.TryPrepare());
        Assert.Equal(OutboxReadStatus.Refused, outbox.Read("a.png", default).Status);
        Assert.False(Directory.Exists(directory));

        // The production constructor needs both the proof variable and a well-formed bot token.
        if (Environment.GetEnvironmentVariable(Fleet.Shared.LocalMediaProvisioning.PrivateShmVariable) != "1")
            Assert.False(new TelegramMediaOutbox(Microsoft.Extensions.Options.Options.Create(
                new TelegramOptions { BotToken = "123456789:abcdefghijklmnopqrstuvwxyzABCDE123456" })).Enabled);
        Assert.True(TelegramMediaOutbox.IsBotToken("123456789:abcdefghijklmnopqrstuvwxyzABCDE123456"));
        foreach (var bad in new[] { "", "123:short", "0123:abcdefghijklmnopqrstuvwxyzABCDE", "1:abc/def/ghijklmnopqrstuvwxyz", "1:abcdefghijklmnopqrstuvwxyz\n" })
            Assert.False(TelegramMediaOutbox.IsBotToken(bad));
    }

    [Fact]
    public void The_outbox_reads_one_bounded_snapshot_and_tells_missing_from_refused()
    {
        var directory = MediaOutboxes.Create("media-read");
        try
        {
            var outbox = new TelegramMediaOutbox(enabled: true, Path.GetFileName(directory));
            Assert.True(outbox.TryPrepare());
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(directory));

            var original = Path.Combine(directory, "original.png");
            File.WriteAllBytes(original, Png);
            File.CreateSymbolicLink(Path.Combine(directory, "linked.png"), original);
            Assert.Equal(0, Link(original, Path.Combine(directory, "hard.png")));
            Assert.Equal(0, Mkfifo(Path.Combine(directory, "fifo.png"), 0x180));
            File.WriteAllBytes(Path.Combine(directory, "empty.png"), []);
            File.WriteAllBytes(Path.Combine(directory, "large.png"), new byte[TelegramMediaOutbox.Limit + 1]);
            File.WriteAllBytes(Path.Combine(directory, "limit.png"), new byte[TelegramMediaOutbox.Limit]);
            Directory.CreateDirectory(Path.Combine(directory, "dir.png"));

            Assert.Equal(OutboxReadStatus.Missing, outbox.Read("absent.png", default).Status);
            foreach (var name in new[] { "linked.png", "hard.png", "fifo.png", "empty.png", "large.png", "dir.png", "../original.png", "/original.png" })
                Assert.Equal(OutboxReadStatus.Refused, outbox.Read(name, default).Status);
            Assert.Equal(TelegramMediaOutbox.Limit, outbox.Read("limit.png", default).Bytes!.Length);

            // The original file is single-link again once the hard link is gone.
            File.Delete(Path.Combine(directory, "hard.png"));
            Assert.Equal(Png, outbox.Read("original.png", default).Bytes);
        }
        finally
        {
            MediaOutboxes.Delete(directory);
        }
    }

    [Fact]
    public void A_file_replaced_after_it_was_opened_is_sent_as_it_was_read()
    {
        var directory = MediaOutboxes.Create("media-swap");
        var file = Path.Combine(directory, "a.png");
        var replacement = Png.ToArray();
        replacement[44] ^= 1;
        try
        {
            var outbox = new TelegramMediaOutbox(enabled: true, Path.GetFileName(directory), opened: () =>
            {
                File.Move(file, Path.Combine(directory, "old.png"));
                File.WriteAllBytes(file, replacement);
            });
            Assert.True(outbox.TryPrepare());
            File.WriteAllBytes(file, Png);

            Assert.Equal(Png, outbox.Read("a.png", default).Bytes);
            Assert.Equal(replacement, File.ReadAllBytes(file));
        }
        finally
        {
            MediaOutboxes.Delete(directory);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_symlinked_or_shared_outbox_directory_is_refused_and_left_alone(bool symlink)
    {
        var directory = MediaOutboxes.Create("media-unsafe");
        var outside = directory + "-outside";
        Directory.CreateDirectory(outside);
        File.WriteAllBytes(Path.Combine(outside, "a.png"), Png);
        try
        {
            if (symlink) Directory.CreateSymbolicLink(directory, outside);
            else Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.OtherRead);
            if (!symlink) File.WriteAllBytes(Path.Combine(directory, "a.png"), Png);

            var outbox = new TelegramMediaOutbox(enabled: true, Path.GetFileName(directory));
            Assert.False(outbox.TryPrepare());
            Assert.Equal(OutboxReadStatus.Refused, outbox.Read("a.png", default).Status);
            if (symlink) Assert.Equal(outside, new DirectoryInfo(directory).LinkTarget);
            else Assert.True(File.GetUnixFileMode(directory).HasFlag(UnixFileMode.OtherRead));
        }
        finally
        {
            if (symlink) File.Delete(directory);
            MediaOutboxes.Delete(directory);
            MediaOutboxes.Delete(outside);
        }
    }

    // ── the request (C1) ─────────────────────────────────────────────────────────

    [Fact]
    public async Task A_dm_reply_sends_one_photo_through_the_route_with_its_caption_and_never_through_the_sdk()
    {
        var rig = Rig("dm");
        rig.StageMedia("a.png", Png);

        await rig.RunTurnAsync(User, [Result("look [IMAGE:a.png]")]);

        var upload = Assert.Single(rig.Media.Uploads);
        Assert.Equal(HttpMethod.Post, upload.Method);
        Assert.Equal(FakeMediaRoute.Origin + "/v1/media", upload.Uri.AbsoluteUri);
        Assert.Equal("Bearer " + FakeMediaRoute.Token, upload.Authorization);
        Assert.StartsWith("multipart/form-data; boundary=", upload.ContentType, StringComparison.Ordinal);
        Assert.Equal(2, upload.Sections.Count);
        Assert.Equal("form-data; name=\"meta\"", upload.Sections[0].Disposition);
        Assert.Equal("application/json", upload.Sections[0].ContentType);
        Assert.Equal("form-data; name=\"file\"; filename=\"a.png\"", upload.Sections[1].Disposition);
        Assert.Equal("application/octet-stream", upload.Sections[1].ContentType);
        Assert.Equal(["caption", "chat_id", "file_name", "kind"], upload.Meta.Select(p => p.Key).Order(StringComparer.Ordinal));
        Assert.Equal(JsonValueKind.String, upload.Meta["chat_id"]!.GetValueKind());
        Assert.Equal((User, "photo", "a.png", "look"), (upload.ChatId, upload.Kind, upload.FileName, upload.Caption));
        Assert.Equal(Png, upload.Bytes);

        // The route uploaded it, not this agent's SDK client; the caption text also went out as
        // text, as the adjacent-text caption rule always did.
        Assert.DoesNotContain(rig.Bot.Calls, c => c.Method.StartsWith("sdk:", StringComparison.Ordinal));
        Assert.Equal(["look"], Texts(rig));
    }

    [Theory]
    [InlineData("[IMAGE:a.png]", "a.png", "photo")]
    [InlineData("[IMAGE:a.jpg]", "a.jpg", "photo")]
    [InlineData("[FILE:clip.mp4]", "clip.mp4", "video")]
    [InlineData("[FILE:sound.mp3]", "sound.mp3", "audio")]
    [InlineData("[FILE:sheet.pdf]", "sheet.pdf", "document")]
    [InlineData("[FILE:a.png]", "a.png", "document")]
    public async Task Each_kind_is_sent_once_and_journaled_as_that_kind_from_the_route_metadata(string marker, string name, string kind)
    {
        var rig = Rig("kind-" + kind + Path.GetExtension(name));
        var bytes = Fixture(name);
        rig.StageMedia(name, bytes);

        await Reply(rig, "the file " + marker);

        var upload = Assert.Single(rig.Media.Uploads);
        Assert.Equal((kind, name, "the file"), (upload.Kind, upload.FileName, upload.Caption));
        Assert.Equal(bytes, upload.Bytes);

        var record = Assert.Single(MediaRecords(rig));
        var sent = rig.Bot.Calls.Single(c => c.Method != "sendMessage");
        Assert.Equal(sent.SentId, record["telegram"]!["messageId"]!.GetValue<long>());
        Assert.Equal(User, record["telegram"]!["chatId"]!.GetValue<long>());
        Assert.Equal("the file", record["text"]!.GetValue<string>());
        var attachment = Assert.Single(record["attachments"]!.AsArray())!;
        Assert.Equal(kind, attachment["kind"]!.GetValue<string>());
        Assert.Equal(name, attachment["fileName"]!.GetValue<string>());
        Assert.Equal("out-uq", attachment["fileUniqueId"]!.GetValue<string>());
        Assert.Equal(bytes.Length, attachment["byteSize"]!.GetValue<long>());
        Assert.Equal(AgentTransport.InferMimeType(Path.GetExtension(name)), attachment["mimeType"]!.GetValue<string>());
    }

    [Fact]
    public async Task Exactly_eight_mebibytes_is_posted_and_one_byte_more_is_not()
    {
        var rig = Rig("limit");
        rig.StageMedia("limit.pdf", new byte[TelegramMediaOutbox.Limit]);
        rig.StageMedia("over.pdf", new byte[TelegramMediaOutbox.Limit + 1]);

        await Reply(rig, "[FILE:limit.pdf]");
        await Reply(rig, "[FILE:over.pdf]");

        Assert.Equal(TelegramMediaOutbox.Limit, Assert.Single(rig.Media.Uploads).Bytes.Length);
        Assert.Equal([AgentTransport.MediaRefusedNotice("invalid_media")], Texts(rig));
    }

    [Fact]
    public async Task An_explicit_chat_id_sends_there_without_a_caption_and_is_never_journaled_under_the_turn_chat()
    {
        var rig = Rig("explicit");
        rig.StageMedia("a.png", Png);

        await Reply(rig, $"for the team [IMAGE:a.png chat_id={Group}] see above");

        var upload = Assert.Single(rig.Media.Uploads);
        Assert.Equal(Group, upload.ChatId);
        Assert.Null(upload.Caption);
        Assert.False(upload.Meta.ContainsKey("caption"));
        // The text around it is not a caption: it is sent to the turn's chat as text.
        Assert.Equal(["for the team", "see above"], Texts(rig));
        Assert.Empty(MediaRecords(rig));
        Assert.DoesNotContain(Records(rig), r => r["telegram"]!["chatId"]!.GetValue<long>() == Group);
    }

    [Fact]
    public async Task An_explicit_chat_id_that_is_the_turn_chat_is_journaled_like_a_bound_marker()
    {
        var rig = Rig("explicit-same");
        rig.StageMedia("a.png", Png);

        await Reply(rig, $"[IMAGE:a.png chat_id={User}]");

        Assert.Equal(User, Assert.Single(rig.Media.Uploads).ChatId);
        Assert.Single(MediaRecords(rig));
    }

    // ── refused before any request ───────────────────────────────────────────────

    [Theory]
    [InlineData("[IMAGE:/workspace/example/a.png]", "invalid_media")]
    [InlineData("[IMAGE:/tmp/a.png]", "invalid_media")]
    [InlineData("[IMAGE:../a.png]", "invalid_media")]
    [InlineData("[IMAGE:dir/a.png]", "invalid_media")]
    [InlineData("[IMAGE:/dev/shm/agent-media-outbox/../a.png]", "invalid_media")]
    [InlineData("[IMAGE:a.gif]", "invalid_media")]
    [InlineData("[IMAGE:a.pdf]", "invalid_media")]
    [InlineData("[FILE:a.txt]", "invalid_media")]
    [InlineData("[IMAGE:a.png chat_id=0]", "invalid_request")]
    [InlineData("[IMAGE:a.png chat_id=-1001000000001 chat_id=7003]", "invalid_request")]
    [InlineData("[IMAGE:a.png chat_id=99999999999999999999]", "invalid_request")]
    [InlineData("[IMAGE:a.png chat_id=72057594037927936]", "invalid_request")]
    [InlineData("[IMAGE:a.png chat_id=@team]", "invalid_request")]
    public async Task A_refused_marker_makes_no_request_and_one_path_free_notice_in_the_turn_chat(string marker, string outcome)
    {
        var logs = new MediaLogSink<AgentTransport>();
        var rig = Rig("refused", logger: logs);
        rig.StageMedia("a.png", Png);

        await Reply(rig, "caption text " + marker);

        Assert.Empty(rig.Media.Uploads);
        Assert.Equal(["caption text", AgentTransport.MediaRefusedNotice(outcome)], Texts(rig));
        Assert.DoesNotContain(rig.Bot.Calls, c => c.ChatId != User);
        AssertPathFree(rig, logs);
    }

    [Theory]
    [InlineData("linked.png")]
    [InlineData("hard.png")]
    [InlineData("fifo.png")]
    [InlineData("empty.png")]
    public async Task A_link_a_fifo_or_an_empty_file_in_the_outbox_makes_no_request(string name)
    {
        var rig = Rig("unsafe-file");
        var original = rig.StageMedia("original.png", Png);
        File.CreateSymbolicLink(Path.Combine(rig.OutboxDirectory, "linked.png"), original);
        Assert.Equal(0, Link(original, Path.Combine(rig.OutboxDirectory, "hard.png")));
        Assert.Equal(0, Mkfifo(Path.Combine(rig.OutboxDirectory, "fifo.png"), 0x180));
        rig.StageMedia("empty.png", []);

        await Reply(rig, $"[IMAGE:{name}]");

        Assert.Empty(rig.Media.Uploads);
        Assert.Equal([AgentTransport.MediaRefusedNotice("invalid_media")], Texts(rig));
    }

    [Fact]
    public async Task An_unverified_outbox_makes_no_request()
    {
        var rig = Rig("unverified", privateShm: false);

        await Reply(rig, "look [IMAGE:a.png]");

        Assert.Empty(rig.Media.Uploads);
        Assert.Equal(["look", AgentTransport.MediaRefusedNotice("invalid_media")], Texts(rig));
        Assert.False(Directory.Exists(rig.OutboxDirectory));
    }

    [Fact]
    public async Task A_missing_file_gets_the_notice_it_always_got_and_no_request()
    {
        var rig = Rig("missing");

        await Reply(rig, "look [IMAGE:absent.png]");
        await Reply(rig, $"[FILE:absent.pdf chat_id={Group}]");

        Assert.Empty(rig.Media.Uploads);
        Assert.Equal(["look", "look\n" + AgentTransport.MediaMissingHint, AgentTransport.MediaMissingHint], Texts(rig));
        Assert.Equal("[image from agent — view in their direct chat]", AgentTransport.MediaMissingHint);
    }

    [Fact]
    public async Task A_headless_or_reserved_turn_processes_no_marker()
    {
        var rig = Rig("headless");
        rig.StageMedia("a.png", Png);

        await Reply(rig, "look [IMAGE:a.png]", chat: 0);
        await Reply(rig, "look [IMAGE:a.png]", chat: (1L << 56) + 5);
        await rig.Transport.SendPhotoAsync(0, "a.png", "look");

        Assert.Empty(rig.Media.Uploads);
        Assert.Empty(rig.Bot.Calls);
    }

    [Fact]
    public async Task SendPhotoAsync_goes_through_the_route_under_the_same_boundary_and_is_not_journaled()
    {
        var rig = Rig("send-photo");
        rig.StageMedia("a.png", Png);

        await rig.Transport.SendPhotoAsync(User, "a.png", "the chart");
        await rig.Transport.SendPhotoAsync(User, "/workspace/example/a.png", "the chart");

        var upload = Assert.Single(rig.Media.Uploads);
        Assert.Equal((User, "photo", "the chart"), (upload.ChatId, upload.Kind, upload.Caption));
        Assert.Equal([AgentTransport.MediaRefusedNotice("invalid_media")], Texts(rig));
        Assert.Empty(rig.Spool!.Pending());
    }

    // ── configuration: the anchor decides, zero requests otherwise (C3) ──────────

    public static TheoryData<string, string?, string?, string?> Unconfigured => new()
    {
        { "anchor missing", null, FakeMediaRoute.Origin, FakeMediaRoute.Token },
        { "url missing", FakeMediaRoute.Origin, null, FakeMediaRoute.Token },
        { "token missing", FakeMediaRoute.Origin, FakeMediaRoute.Origin, null },
        { "token blank", FakeMediaRoute.Origin, FakeMediaRoute.Origin, "" },
        { "token with a space", FakeMediaRoute.Origin, FakeMediaRoute.Origin, "fa1 x" },
        { "override host", FakeMediaRoute.Origin, "http://attacker.example:3800", FakeMediaRoute.Token },
        { "override port", FakeMediaRoute.Origin, "http://fleet-telegram:3801", FakeMediaRoute.Token },
        { "override scheme", FakeMediaRoute.Origin, "https://fleet-telegram:3800", FakeMediaRoute.Token },
        { "url with path", FakeMediaRoute.Origin, "http://fleet-telegram:3800/x", FakeMediaRoute.Token },
        { "url with query", FakeMediaRoute.Origin, "http://fleet-telegram:3800/?x=1", FakeMediaRoute.Token },
        { "url with credentials", FakeMediaRoute.Origin, "http://user:pw@fleet-telegram:3800", FakeMediaRoute.Token },
        { "anchor with path", "http://fleet-telegram:3800/v1", FakeMediaRoute.Origin, FakeMediaRoute.Token },
        { "anchor with route", "http://fleet-telegram:3800/v1/media", FakeMediaRoute.Origin, FakeMediaRoute.Token },
        { "anchor with query", "http://fleet-telegram:3800?a=b", FakeMediaRoute.Origin, FakeMediaRoute.Token },
        { "anchor with fragment", "http://fleet-telegram:3800#x", FakeMediaRoute.Origin, FakeMediaRoute.Token },
        { "anchor with credentials", "http://user@fleet-telegram:3800", FakeMediaRoute.Origin, FakeMediaRoute.Token },
        { "anchor not http", "ftp://fleet-telegram:3800", FakeMediaRoute.Origin, FakeMediaRoute.Token },
        { "anchor relative", "fleet-telegram:3800", FakeMediaRoute.Origin, FakeMediaRoute.Token },
        { "anchor two lines", FakeMediaRoute.Origin + "\n\n", FakeMediaRoute.Origin, FakeMediaRoute.Token },
        { "anchor crlf", FakeMediaRoute.Origin + "\r\n", FakeMediaRoute.Origin, FakeMediaRoute.Token },
        { "anchor padded", " " + FakeMediaRoute.Origin, FakeMediaRoute.Origin, FakeMediaRoute.Token },
        { "anchor empty", "", FakeMediaRoute.Origin, FakeMediaRoute.Token },
    };

    [Theory]
    [MemberData(nameof(Unconfigured))]
    public async Task Missing_or_mismatched_configuration_is_service_unconfigured_with_zero_requests(
        string _, string? anchor, string? url, string? token)
    {
        var rig = Rig("unconfigured", telegram: t => { t.MediaServiceUrl = url; t.MediaServiceToken = token; });
        if (anchor is null) File.Delete(rig.AnchorPath);
        else File.WriteAllText(rig.AnchorPath, anchor);
        rig.StageMedia("a.png", Png);

        await Reply(rig, "[IMAGE:a.png]");

        Assert.Empty(rig.Media.Uploads);
        Assert.Equal([AgentTransport.MediaRefusedNotice("service_unconfigured")], Texts(rig));
    }

    [Theory]
    [InlineData(FakeMediaRoute.Origin + "\n", FakeMediaRoute.Origin)]
    [InlineData(FakeMediaRoute.Origin + "/", FakeMediaRoute.Origin)]
    [InlineData("http://FLEET-TELEGRAM:3800", "http://fleet-telegram:3800/")]
    public async Task The_anchor_and_the_url_need_only_name_the_same_origin(string anchor, string url)
    {
        var rig = Rig("configured", telegram: t => t.MediaServiceUrl = url);
        File.WriteAllText(rig.AnchorPath, anchor);
        rig.StageMedia("a.png", Png);

        await Reply(rig, "[IMAGE:a.png]");

        Assert.Equal("http://fleet-telegram:3800/v1/media", Assert.Single(rig.Media.Uploads).Uri.AbsoluteUri);
    }

    [Fact]
    public async Task The_request_goes_to_the_anchor_origin_and_the_fixed_route_only()
    {
        var route = new FakeMediaRoute();
        var anchor = Anchor("https://media.example.test:8443/");
        using var client = new TelegramMediaClient(Telegram("https://MEDIA.example.test:8443"), anchor, route);

        var result = await client.SendAsync(User, "photo", "a.png", Png, null, default);

        Assert.Equal("sent", result.Outcome);
        Assert.Equal("https://media.example.test:8443/v1/media", Assert.Single(route.Uploads).Uri.AbsoluteUri);
    }

    // ── outcomes ─────────────────────────────────────────────────────────────────

    public static TheoryData<HttpStatusCode, string, string> Answers => new()
    {
        { HttpStatusCode.OK, """{"outcome":"sent","message_id":5,"date":1790762400,"file_id":"f","file_unique_id":"u"}""", "sent" },
        { HttpStatusCode.OK, """{"outcome":"sent","message_id":5,"date":1790762400,"file_id":"f"}""", "delivery_unknown" },
        { HttpStatusCode.OK, """{"outcome":"sent","message_id":0,"date":1790762400,"file_id":"f","file_unique_id":"u"}""", "delivery_unknown" },
        { HttpStatusCode.OK, """{"outcome":"sent","message_id":"5","date":1790762400,"file_id":"f","file_unique_id":"u"}""", "delivery_unknown" },
        { HttpStatusCode.OK, """{"outcome":"sent","message_id":5,"file_id":"f","file_unique_id":"u"}""", "delivery_unknown" },
        { HttpStatusCode.OK, """{"outcome":"sent","message_id":5,"date":1790762400,"file_id":"","file_unique_id":"u"}""", "delivery_unknown" },
        { HttpStatusCode.BadRequest, """{"outcome":"invalid_request"}""", "invalid_request" },
        { HttpStatusCode.Forbidden, """{"outcome":"agent_caller_required"}""", "agent_caller_required" },
        { HttpStatusCode.Forbidden, """{"outcome":"chat_denied"}""", "chat_denied" },
        { HttpStatusCode.Conflict, """{"outcome":"bot_unavailable"}""", "bot_unavailable" },
        { HttpStatusCode.RequestEntityTooLarge, """{"outcome":"invalid_media"}""", "invalid_media" },
        { HttpStatusCode.UnprocessableEntity, """{"outcome":"invalid_media"}""", "invalid_media" },
        { HttpStatusCode.BadGateway, """{"outcome":"telegram_rejected"}""", "telegram_rejected" },
        { HttpStatusCode.ServiceUnavailable, """{"outcome":"destination_unverified"}""", "destination_unverified" },
        { HttpStatusCode.GatewayTimeout, """{"outcome":"delivery_unknown"}""", "delivery_unknown" },
        // The parsed outcome wins over the status, and an unknown one may have uploaded.
        { HttpStatusCode.NotFound, """{"outcome":"chat_denied"}""", "chat_denied" },
        { HttpStatusCode.OK, """{"outcome":"something_new"}""", "delivery_unknown" },
        { HttpStatusCode.OK, """{"outcome":"service_unconfigured"}""", "delivery_unknown" },
        // No parsable outcome: a route that is not there, or anything else.
        { HttpStatusCode.NotFound, "", "service_unavailable" },
        { HttpStatusCode.MethodNotAllowed, "", "service_unavailable" },
        { HttpStatusCode.NotFound, "<html>not found</html>", "service_unavailable" },
        { HttpStatusCode.Unauthorized, """{"error":"agent_identity_invalid"}""", "delivery_unknown" },
        { HttpStatusCode.InternalServerError, "", "delivery_unknown" },
        { HttpStatusCode.OK, "not json", "delivery_unknown" },
        { HttpStatusCode.OK, """{"outcome":"chat_denied","outcome":"sent"}""", "delivery_unknown" },
        { HttpStatusCode.OK, """{"outcome":7}""", "delivery_unknown" },
        { HttpStatusCode.TemporaryRedirect, "", "delivery_unknown" },
    };

    [Theory]
    [MemberData(nameof(Answers))]
    public async Task Each_answer_maps_to_one_outcome_after_exactly_one_request(HttpStatusCode status, string body, string expected)
    {
        var route = new FakeMediaRoute { Respond = (_, _) => Task.FromResult(FakeMediaRoute.Json(status, body)) };
        using var client = new TelegramMediaClient(Telegram(), Anchor(), route);

        var result = await client.SendAsync(User, "photo", "a.png", Png, "look", default);

        Assert.Equal(expected, result.Outcome);
        Assert.Single(route.Uploads);
        if (expected == "sent")
            Assert.Equal((5L, 1790762400L, "f", "u"), (result.MessageId, result.Date, result.FileId, result.FileUniqueId));
    }

    public static TheoryData<string, string> Failures => new()
    {
        { "connect", "service_unavailable" },
        { "dns", "service_unavailable" },
        { "lost", "delivery_unknown" },
        { "reset", "delivery_unknown" },
        { "timeout", "delivery_unknown" },
        { "unexpected", "delivery_unknown" },
    };

    [Theory]
    [MemberData(nameof(Failures))]
    public async Task A_failure_before_sending_is_unavailable_and_any_other_is_unknown(string failure, string expected)
    {
        var route = new FakeMediaRoute
        {
            Respond = async (_, ct) =>
            {
                switch (failure)
                {
                    case "connect": throw new HttpRequestException(HttpRequestError.ConnectionError, "synthetic");
                    case "dns": throw new HttpRequestException(HttpRequestError.NameResolutionError, "synthetic");
                    case "lost": throw new HttpRequestException(HttpRequestError.ResponseEnded, "synthetic");
                    case "reset": throw new IOException("synthetic reset");
                    case "timeout": await Task.Delay(Timeout.Infinite, ct); break;
                }
                throw new InvalidOperationException("synthetic");
            },
        };
        using var client = new TelegramMediaClient(Telegram(), Anchor(), route, deadline: TimeSpan.FromMilliseconds(200));

        var result = await client.SendAsync(User, "photo", "a.png", Png, null, default);

        Assert.Equal(expected, result.Outcome);
        Assert.Single(route.Uploads);
    }

    [Theory]
    [InlineData(0L, "photo", "a.png", 1)]
    [InlineData(72057594037927937L, "photo", "a.png", 1)]
    [InlineData(User, "album", "a.png", 1)]
    [InlineData(User, "photo", "../a.png", 1)]
    [InlineData(User, "photo", "a.png", 1025)]
    public async Task A_request_the_route_would_refuse_is_not_made(long chat, string kind, string name, int captionLength)
    {
        var route = new FakeMediaRoute();
        using var client = new TelegramMediaClient(Telegram(), Anchor(), route);

        var result = await client.SendAsync(chat, kind, name, Png, new string('c', captionLength), default);

        Assert.Equal("invalid_request", result.Outcome);
        Assert.Empty(route.Uploads);
    }

    [Fact]
    public async Task A_caption_of_1024_characters_is_sent_whole()
    {
        var route = new FakeMediaRoute();
        using var client = new TelegramMediaClient(Telegram(), Anchor(), route);
        var caption = string.Concat(Enumerable.Repeat("é", 1024));

        Assert.Equal("sent", (await client.SendAsync(User, "photo", "a.png", Png, caption, default)).Outcome);
        Assert.Equal(caption, Assert.Single(route.Uploads).Caption);
    }

    [Fact]
    public async Task A_lost_response_is_one_request_and_the_unknown_notice_and_never_a_retry_or_a_record()
    {
        var logs = new MediaLogSink<AgentTransport>();
        var rig = Rig("lost", logger: logs);
        rig.Media.Respond = (_, _) => throw new HttpRequestException(HttpRequestError.ResponseEnded, "synthetic");
        rig.StageMedia("a.png", Png);

        await Reply(rig, "look [IMAGE:a.png]");

        Assert.Single(rig.Media.Uploads);
        Assert.Equal(["look", Unknown], Texts(rig));
        Assert.Equal("Media delivery could not be confirmed; not retried.", Unknown);
        Assert.Empty(MediaRecords(rig));
        AssertPathFree(rig, logs);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "", "service_unavailable")]
    [InlineData(HttpStatusCode.Forbidden, """{"outcome":"chat_denied"}""", "chat_denied")]
    [InlineData(HttpStatusCode.ServiceUnavailable, """{"outcome":"destination_unverified"}""", "destination_unverified")]
    public async Task A_definite_refusal_is_one_notice_with_the_outcome_code_only(HttpStatusCode status, string body, string outcome)
    {
        var rig = Rig("refusal");
        rig.Media.Respond = (_, _) => Task.FromResult(FakeMediaRoute.Json(status, body));
        rig.StageMedia("a.png", Png);

        await Reply(rig, $"[IMAGE:a.png chat_id={OtherGroup}]");

        Assert.Single(rig.Media.Uploads);
        Assert.Equal([$"[media not sent: {outcome}]"], Texts(rig));
        Assert.Empty(MediaRecords(rig));
    }

    [Fact]
    public async Task The_real_handler_reports_a_refused_connection_as_unavailable()
    {
        using var closed = new TcpListener(IPAddress.Loopback, 0);
        closed.Start();
        var port = ((IPEndPoint)closed.LocalEndpoint).Port;
        closed.Stop();
        var origin = $"http://127.0.0.1:{port}";
        using var client = new TelegramMediaClient(Telegram(origin), Anchor(origin), handler: null);

        Assert.Equal("service_unavailable", (await client.SendAsync(User, "photo", "a.png", Png, null, default)).Outcome);
    }

    /// <summary>AC11: a stand-in that reads the whole request and resets the connection.</summary>
    [Fact]
    public async Task The_real_handler_reports_a_reset_after_the_request_as_unknown_after_one_request()
    {
        using var standIn = new TcpListener(IPAddress.Loopback, 0);
        standIn.Start();
        var origin = $"http://127.0.0.1:{((IPEndPoint)standIn.LocalEndpoint).Port}";
        var connections = 0;
        var serving = Task.Run(async () =>
        {
            while (true)
            {
                using var socket = await standIn.AcceptSocketAsync();
                Interlocked.Increment(ref connections);
                await ReadRequestAsync(socket);
                socket.LingerState = new LingerOption(true, 0);
                socket.Close();
            }
        });
        using var client = new TelegramMediaClient(Telegram(origin), Anchor(origin), handler: null);

        var result = await client.SendAsync(User, "photo", "a.png", Png, "look", default);

        Assert.Equal("delivery_unknown", result.Outcome);
        await Task.Delay(200);
        Assert.Equal(1, Volatile.Read(ref connections));
        standIn.Stop();
        await Assert.ThrowsAnyAsync<Exception>(() => serving);
    }

    [Fact]
    public async Task The_real_handler_does_not_follow_a_redirect()
    {
        using var standIn = new TcpListener(IPAddress.Loopback, 0);
        standIn.Start();
        var origin = $"http://127.0.0.1:{((IPEndPoint)standIn.LocalEndpoint).Port}";
        var requests = 0;
        var serving = Task.Run(async () =>
        {
            while (true)
            {
                using var socket = await standIn.AcceptSocketAsync();
                Interlocked.Increment(ref requests);
                await ReadRequestAsync(socket);
                await socket.SendAsync(Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 307 Temporary Redirect\r\nLocation: {origin}/v1/media\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"));
                socket.Shutdown(SocketShutdown.Both);
            }
        });
        using var client = new TelegramMediaClient(Telegram(origin), Anchor(origin), handler: null);

        var result = await client.SendAsync(User, "photo", "a.png", Png, null, default);

        Assert.Equal("delivery_unknown", result.Outcome);
        await Task.Delay(200);
        Assert.Equal(1, Volatile.Read(ref requests));
        standIn.Stop();
        await Assert.ThrowsAnyAsync<Exception>(() => serving);
    }

    // ── the relay callback ───────────────────────────────────────────────────────

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_relay_directive_puts_the_caption_on_telegram_and_never_in_the_relay_result(bool uploaded)
    {
        var rig = Rig("relay-" + uploaded, journal: false);
        if (!uploaded)
            rig.Media.Respond = (_, _) => Task.FromResult(FakeMediaRoute.Json(HttpStatusCode.Forbidden, """{"outcome":"chat_denied"}"""));
        rig.StageMedia("sample.pdf", Fixture("sample.pdf"));

        var results = await RunRelayAsync(rig, Group, ["synthetic caption [FILE:sample.pdf]"]);

        var upload = Assert.Single(rig.Media.Uploads);
        Assert.Equal((Group, "document", "synthetic caption"), (upload.ChatId, upload.Kind, upload.Caption));
        Assert.Equal("", Assert.Single(results));
    }

    [Fact]
    public async Task The_relay_keeps_unrelated_text_and_every_answer_of_the_turn_without_markers_or_captions()
    {
        var rig = Rig("relay-mixed", journal: false);
        rig.StageMedia("a.png", Png);

        var results = await RunRelayAsync(rig, Group,
            ["first answer, no media", "Here is the chart:\n[IMAGE:a.png]\n\nNumbers are final."]);

        Assert.Equal("first answer, no media\nNumbers are final.", Assert.Single(results));
        Assert.Equal("Here is the chart:", Assert.Single(rig.Media.Uploads).Caption);
    }

    [Fact]
    public async Task A_headless_relay_turn_sends_nothing_and_keeps_its_text_without_markers()
    {
        var rig = Rig("relay-headless", journal: false);
        rig.StageMedia("sample.pdf", Fixture("sample.pdf"));

        var results = await RunRelayAsync(rig, 0, ["synthetic caption [FILE:sample.pdf]"]);

        Assert.Empty(rig.Media.Uploads);
        Assert.Equal("synthetic caption", Assert.Single(results));
    }

    private static async Task<List<string>> RunRelayAsync(ReplyRig rig, long chat, IReadOnlyList<string> answers)
    {
        var executor = Substitute.For<IAgentExecutor>();
        executor
            .ExecuteAsync(Arg.Any<string>(), Arg.Any<IReadOnlyList<MessageImage>?>(),
                Arg.Any<IReadOnlyList<MessageDocument>?>(), Arg.Any<CancellationToken>())
            .Returns(_ => ReplyRig.Yield([.. answers.Select(Result)]));
        var manager = rig.Manager(executor);
        var results = new List<string>();
        var done = new TaskCompletionSource();
        manager.OnTaskCompleted += (_, result, _, _, _, _, _, _) =>
        {
            lock (results) results.Add(result);
            done.TrySetResult();
        };

        await manager.StartTask(chat, "directive", "directive", isSessionTask: false, source: TaskSource.Relay,
            relaySender: "peer-agent", taskId: "wf/step");
        await done.Task.WaitAsync(TimeSpan.FromSeconds(10));
        // A second completion, if there were one, would have been raised by now.
        await Task.Delay(100);
        lock (results) return [.. results];
    }

    // ── AC12: the retired tool ───────────────────────────────────────────────────

    [Theory]
    [InlineData("codex")]
    [InlineData("gemini")]
    public void A_stale_grant_and_a_stale_entry_leave_no_local_media_server_in_the_provider_config(string provider)
    {
        var root = Path.Combine(_root, "prepare-" + provider);
        var paths = new PreparePaths(root, "/root");
        Directory.CreateDirectory(paths.AppDirectory);
        Directory.CreateDirectory(Path.GetDirectoryName(paths.McpJson)!);
        File.WriteAllText(paths.McpJson,
            """{"mcpServers":{"LOCAL-MEDIA":{"type":"http","url":"http://127.0.0.1:8092/local-media/v1/mcp"},"memory-example":{"type":"http","url":"https://example.test/mcp"},"local-media":{"type":"http","url":"http://127.0.0.1:8092/x"}}}""");
        File.WriteAllText(paths.Appsettings, JsonSerializer.Serialize(new
        {
            Agent = new { Name = "agent1", Role = "test", Model = "test", WorkDir = Path.GetDirectoryName(paths.McpJson), Provider = provider,
                AllowedTools = new[] { "mcp__local-media__send_media", "mcp__memory-example__search" } },
        }));

        Assert.Equal(0, EntrypointPrepare.Run(["config", "--root", root], TextWriter.Null, TextWriter.Null,
            key => key == "HOME" ? "/root" : null));

        var content = File.ReadAllText(provider == "codex" ? paths.CodexConfig : paths.AntigravityMcpConfig);
        Assert.Contains("memory-example", content);
        Assert.DoesNotContain("local-media", content, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(":8092", content);
    }

    [Fact]
    public void The_local_media_strip_keeps_everything_else_and_input_without_the_entry_verbatim()
    {
        var input = """{"a":1,"mcpServers":{"x":{"type":"http"},"Local-Media":{"type":"http"}},"a":2}"""u8.ToArray();
        Assert.Equal("""{"a":1,"a":2,"mcpServers":{"x":{"type":"http"}}}""", Encoding.UTF8.GetString(EntrypointPrepare.WithoutLocalMedia(input)!));

        var untouched = """{ "mcpServers": { "x": {"type":"http"} } }"""u8.ToArray();
        Assert.Same(untouched, EntrypointPrepare.WithoutLocalMedia(untouched));
        Assert.Null(EntrypointPrepare.WithoutLocalMedia(null));
        Assert.ThrowsAny<JsonException>(() => EntrypointPrepare.WithoutLocalMedia("{"u8.ToArray()));
    }

    [Fact]
    public void Claude_reads_the_workspace_mcp_file_and_nothing_the_agent_published()
    {
        var work = Path.Combine(_root, "claude-work");
        Directory.CreateDirectory(work);
        File.WriteAllText(Path.Combine(work, ".mcp.json"), """{"mcpServers":{}}""");
        var options = new AgentOptions { Name = "agent1", Role = "developer", WorkDir = work, Provider = "claude", Model = "claude-model-x",
            AllowedTools = ["mcp__local-media__send_media"] };
        var wrapped = Microsoft.Extensions.Options.Options.Create(options);
        var executor = new ClaudeExecutor(wrapped, NullLogger<ClaudeExecutor>.Instance,
            new PromptBuilder(wrapped, NullLogger<PromptBuilder>.Instance),
            new AgentHarness(options, Environment.GetEnvironmentVariable, NullLogger.Instance));

        var args = executor.BuildArgsForTests();

        // Always the checked snapshot (#648), byte-identical when nothing was removed.
        var loaded = executor.McpConfigPath()!;
        Assert.NotEqual(Path.Combine(work, ".mcp.json"), loaded);
        Assert.Contains($"--mcp-config \"{loaded}\"", args);
        Assert.Equal(2, args.Split("--mcp-config").Length);
        Assert.Equal(File.ReadAllBytes(Path.Combine(work, ".mcp.json")), File.ReadAllBytes(loaded));
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(loaded));

        // A later edit of the workspace file cannot bring the retired server into what Claude loads.
        File.WriteAllText(Path.Combine(work, ".mcp.json"),
            """{"mcpServers":{"local-media":{"type":"http","url":"http://127.0.0.1:8092/local-media/v1/mcp"}}}""");
        Assert.DoesNotContain("local-media", File.ReadAllText(loaded), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Claude_loads_no_local_media_server_with_a_stale_grant_and_a_stale_entry()
    {
        var work = Path.Combine(_root, "claude-stale");
        Directory.CreateDirectory(work);
        var workspaceFile = Path.Combine(work, ".mcp.json");
        File.WriteAllText(workspaceFile,
            """{"mcpServers":{"Local-Media":{"type":"http","url":"http://127.0.0.1:8092/local-media/v1/mcp"},"memory-example":{"type":"http","url":"https://example.test/mcp"}}}""");
        var options = new AgentOptions { Name = "agent1", Role = "developer", WorkDir = work, Provider = "claude", Model = "claude-model-x",
            AllowedTools = ["mcp__local-media__send_media", "mcp__memory-example__search"] };
        var wrapped = Microsoft.Extensions.Options.Options.Create(options);
        var executor = new ClaudeExecutor(wrapped, NullLogger<ClaudeExecutor>.Instance,
            new PromptBuilder(wrapped, NullLogger<PromptBuilder>.Instance),
            new AgentHarness(options, Environment.GetEnvironmentVariable, NullLogger.Instance));

        var args = executor.BuildArgsForTests();

        var loaded = executor.McpConfigPath()!;
        Assert.NotEqual(workspaceFile, loaded);
        Assert.Contains($"--mcp-config \"{loaded}\"", args);
        Assert.Equal(2, args.Split("--mcp-config").Length);
        var content = File.ReadAllText(loaded);
        Assert.Contains("memory-example", content);
        Assert.DoesNotContain("local-media", content, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(":8092", content);
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(loaded));
        // The read-only generated file itself is left as provisioning wrote it.
        Assert.Contains("Local-Media", File.ReadAllText(workspaceFile));

        // A file that cannot be checked is not loaded at all.
        File.WriteAllText(workspaceFile, "{");
        Assert.Null(executor.McpConfigPath());
        Assert.DoesNotContain("--mcp-config", executor.BuildArgsForTests());
    }

    [Fact]
    public async Task A_stale_grant_starts_no_local_media_listener()
    {
        // Nothing of the retired tool is left to register.
        var agentAssembly = typeof(AgentTransport).Assembly;
        Assert.DoesNotContain(agentAssembly.GetTypes(), t =>
            t.Namespace == "Fleet.Agent.Services.LocalMedia" || t.Name is "LocalMediaBot" or "LocalMediaListener" or "SendMediaTool" or "LocalMediaProviderConfig");

        var listening = IsListening(8092);
        var work = Path.Combine(_root, "graph");
        Directory.CreateDirectory(work);
        foreach (var token in new[] { "123456:AAHfakefakefakefakefakefakefakefakeff", "" })
        {
            var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Agent:Name"] = "fleet-agent1",
                ["Agent:Role"] = "generic-role",
                ["Agent:WorkDir"] = work,
                ["Agent:Provider"] = "claude",
                ["Agent:AllowedTools:0"] = "mcp__local-media__send_media",
                ["Telegram:BotToken"] = token,
            });
            builder.Services.AddLogging();
            builder.Services.AddAgentCoreServices(builder.Configuration);
            builder.Services.AddAgentDaemonServices(builder.Configuration);
            builder.Services.AddSingleton(Substitute.For<IAgentExecutor>());
            foreach (var d in builder.Services.Where(d => d.ImplementationType == typeof(WarmupService)).ToList())
                builder.Services.Remove(d);
            using var host = builder.Build();

            var hosted = host.Services.GetServices<IHostedService>().ToList();
            Assert.DoesNotContain(hosted, s => s.GetType().FullName!.Contains("LocalMedia", StringComparison.Ordinal));
            if (token.Length > 0)
            {
                // The bot agent's transport has the route client and the outbox instead.
                Assert.Contains(hosted, s => s is AgentTransport);
                Assert.NotNull(host.Services.GetService<TelegramMediaClient>());
                Assert.NotNull(host.Services.GetService<TelegramMediaOutbox>());
                continue;
            }

            // A host that starts (no bot, so nothing dials Telegram) binds nothing on the old port.
            await host.StartAsync();
            try
            {
                if (!listening) Assert.False(IsListening(8092));
            }
            finally
            {
                await host.StopAsync(TimeSpan.FromSeconds(5));
            }
        }
    }

    private static bool IsListening(int port)
    {
        try
        {
            using var probe = new TcpClient();
            probe.Connect(IPAddress.Loopback, port);
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    // ── no leakage ───────────────────────────────────────────────────────────────

    private void AssertPathFree(ReplyRig rig, MediaLogSink<AgentTransport> logs)
    {
        var said = string.Join("\n", rig.Bot.Calls.Where(c => c.Method == "sendMessage").Select(c => c.Text))
            + "\n" + string.Join("\n", logs.Lines);
        foreach (var secret in new[] { "a.png", rig.OutboxDirectory, "/workspace", "/tmp", "/dev/shm", "..",
                     FakeMediaRoute.Token, Convert.ToBase64String(Png) })
        {
            var notices = said.Replace("caption text", "", StringComparison.Ordinal);
            Assert.DoesNotContain(secret, notices, StringComparison.Ordinal);
        }
        Assert.DoesNotContain("caption text", string.Join("\n", logs.Lines), StringComparison.Ordinal);
    }

    // ── helpers ──────────────────────────────────────────────────────────────────

    private string Anchor(string origin = FakeMediaRoute.Origin)
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "anchor-" + Guid.NewGuid().ToString("N"));
        File.WriteAllText(path, origin);
        return path;
    }

    private static TelegramOptions Telegram(string url = FakeMediaRoute.Origin) =>
        new() { MediaServiceUrl = url, MediaServiceToken = FakeMediaRoute.Token };

    private static async Task ReadRequestAsync(Socket socket)
    {
        var received = new List<byte>();
        var buffer = new byte[8192];
        var expected = -1;
        while (expected < 0 || received.Count < expected)
        {
            var read = await socket.ReceiveAsync(buffer);
            if (read == 0) return;
            received.AddRange(buffer.AsSpan(0, read).ToArray());
            if (expected >= 0) continue;
            var text = Encoding.ASCII.GetString(received.ToArray());
            var end = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            if (end < 0) continue;
            var length = text[..end].Split("\r\n").Select(l => l.Split(':', 2))
                .Where(p => p.Length == 2 && p[0].Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                .Select(p => int.Parse(p[1].Trim(), System.Globalization.CultureInfo.InvariantCulture)).Single();
            expected = end + 4 + length;
        }
    }

    internal static byte[] Fixture(string name)
    {
        static byte[] Box(string name, byte[] body)
        {
            var data = new byte[8 + body.Length];
            BinaryPrimitives.WriteInt32BigEndian(data, data.Length);
            Encoding.ASCII.GetBytes(name).CopyTo(data, 4);
            body.CopyTo(data, 8);
            return data;
        }
        if (name.EndsWith(".mp4", StringComparison.Ordinal))
        {
            var track = new byte[25];
            "vide"u8.CopyTo(track.AsSpan(8));
            return [.. Box("ftyp", "isom\0\0\0\0"u8.ToArray()),
                .. Box("moov", Box("trak", Box("mdia", Box("hdlr", track)))), .. Box("mdat", [1])];
        }
        if (name.EndsWith(".mp3", StringComparison.Ordinal))
        {
            var bytes = new byte[834];
            byte[] header = [0xff, 0xfb, 0x90, 0x00];
            header.CopyTo(bytes, 0);
            header.CopyTo(bytes, 417);
            return bytes;
        }
        return name.EndsWith(".pdf", StringComparison.Ordinal) ? "%PDF-1.7\n1 0 obj\n<<>>\nendobj\n%%EOF\n"u8.ToArray() : Png;
    }

    [DllImport("libc", EntryPoint = "link")]
    private static extern int Link(string from, string to);
    [DllImport("libc", EntryPoint = "mkfifo")]
    private static extern int Mkfifo(string path, uint mode);
}

/// <summary>
/// Stands in for <c>fleet-telegram</c>'s <c>POST /v1/media</c> (#648): parses each request off the
/// wire as the route would, records it, and answers <c>sent</c> unless <see cref="Respond"/> says otherwise.
/// </summary>
internal sealed class FakeMediaRoute : HttpMessageHandler
{
    internal const string Origin = "http://fleet-telegram:3800";
    internal const string Token = "fa1.synthetic-agent-identity-token";

    private readonly List<MediaUpload> _uploads = [];
    private long _nextId = 9000;

    internal IReadOnlyList<MediaUpload> Uploads
    {
        get { lock (_uploads) return [.. _uploads]; }
    }

    /// <summary>The answer to one recorded upload; it may throw, as a network would.</summary>
    internal Func<MediaUpload, CancellationToken, Task<HttpResponseMessage>>? Respond { get; set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var upload = await MediaUpload.ReadAsync(request, ct);
        lock (_uploads) _uploads.Add(upload);
        return Respond is null ? Sent(Interlocked.Increment(ref _nextId)) : await Respond(upload, ct);
    }

    internal static HttpResponseMessage Sent(long messageId, long date = 1790762400) => Json(HttpStatusCode.OK,
        $$"""{"outcome":"sent","message_id":{{messageId}},"date":{{date}},"file_id":"out","file_unique_id":"out-uq"}""");

    internal static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
}

/// <summary>One request to the media route, as the route reads it off the wire.</summary>
internal sealed record MediaUpload(HttpMethod Method, Uri Uri, string? Authorization, string ContentType,
    IReadOnlyList<MediaSection> Sections)
{
    internal JsonObject Meta => JsonNode.Parse(Sections[0].Body)!.AsObject();
    internal long ChatId => long.Parse(Meta["chat_id"]!.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture);
    internal string Kind => Meta["kind"]!.GetValue<string>();
    internal string FileName => Meta["file_name"]!.GetValue<string>();
    internal string? Caption => Meta["caption"]?.GetValue<string>();
    internal byte[] Bytes => Sections[1].Body;

    internal static async Task<MediaUpload> ReadAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var contentType = request.Content!.Headers.ContentType!.ToString();
        var body = await request.Content.ReadAsByteArrayAsync(ct);
        var boundary = Microsoft.Net.Http.Headers.HeaderUtilities.RemoveQuotes(
            Microsoft.Net.Http.Headers.MediaTypeHeaderValue.Parse(contentType).Boundary).Value!;
        var reader = new MultipartReader(boundary, new MemoryStream(body)) { BodyLengthLimit = 16 * 1024 * 1024 };
        var sections = new List<MediaSection>();
        while (await reader.ReadNextSectionAsync(ct) is { } section)
        {
            using var copy = new MemoryStream();
            await section.Body.CopyToAsync(copy, ct);
            sections.Add(new MediaSection(section.ContentDisposition, section.ContentType, copy.ToArray()));
        }
        return new MediaUpload(request.Method, request.RequestUri!, request.Headers.Authorization?.ToString(), contentType, sections);
    }
}

internal sealed record MediaSection(string? Disposition, string? ContentType, byte[] Body);

/// <summary>
/// Outbox directories for tests: unique children of <c>/dev/shm</c>, removed by their test and, for any
/// a test left behind, when the test process exits.
/// </summary>
internal static class MediaOutboxes
{
    private static readonly ConcurrentDictionary<string, bool> Made = new();

    static MediaOutboxes() => AppDomain.CurrentDomain.ProcessExit += (_, _) =>
    {
        foreach (var directory in Made.Keys) Delete(directory);
    };

    /// <summary>A path for a new outbox; the outbox itself creates the directory.</summary>
    internal static string Create(string prefix)
    {
        var directory = "/dev/shm/" + prefix + "-" + Guid.NewGuid().ToString("N");
        Made[directory] = true;
        return directory;
    }

    internal static void Delete(string directory)
    {
        try
        {
            var info = new DirectoryInfo(directory);
            if (info.LinkTarget is not null) info.Delete();
            else if (info.Exists) info.Delete(recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

/// <summary>Every line a logger was given, exceptions included, for the no-leakage checks.</summary>
internal sealed class MediaLogSink<T> : ILogger<T>
{
    private readonly List<string> _lines = [];

    internal IReadOnlyList<string> Lines
    {
        get { lock (_lines) return [.. _lines]; }
    }

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        lock (_lines) _lines.Add(formatter(state, exception) + (exception is null ? "" : "\n" + exception));
    }
}
