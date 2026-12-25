using Fleet.Agent.Abstractions;
using Fleet.Agent.Configuration;
using Fleet.Agent.Interfaces;
using Fleet.Agent.Services;
using Fleet.Shared;
using Telegram.Bot.Types.Enums;

namespace Fleet.Agent.Tests;

/// <summary>
/// #843: a reply's [VIDEO:/path] and [FILE:/path] markers upload a local file through the agent's
/// own bot, confined to the working and temp directories, with a fixed notice for anything that
/// cannot be confirmed and no local path in the chat or the journal.
/// </summary>
public sealed class ReplyLocalFileMarkerTests : IDisposable
{
    private const long User = GoldenRow.Chat;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "reply-files-" + Guid.NewGuid().ToString("N"));

    public ReplyLocalFileMarkerTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private ReplyRig Rig(FormattingMode mode = FormattingMode.PlainText)
    {
        var root = Path.Combine(_root, "rig-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);
        return ReplyRig.Build(root, mode);
    }

    private string WorkDir(ReplyRig rig) => rig.AgentOptions.Value.WorkDir;

    private static async Task<string> FileAsync(string dir, string name, byte[] bytes)
    {
        var path = Path.Combine(dir, name);
        await File.WriteAllBytesAsync(path, bytes);
        return path;
    }

    private const string MarkdownCaption = "A **bold** claim, `code` and [the docs](https://example.com/docs).";

    // ── sending ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task A_video_marker_uploads_the_file_as_a_streamable_video_and_journals_it()
    {
        var rig = Rig(FormattingMode.LegacyHtml);
        var video = await FileAsync(WorkDir(rig), "clip.mp4", [0, 0, 0, 0x18, 0x66, 0x74, 0x79, 0x70]);

        await rig.Transport.SendReplyAsync(User, new AgentReply($"{MarkdownCaption}\n[VIDEO:{video}]"), OutboundOrigin.Human);

        var call = Assert.Single(rig.Bot.Calls);
        Assert.Equal(("sendVideo", ParseMode.Html, true, true), (call.Method, call.ParseMode, call.SupportsStreaming, call.Ok));
        Assert.Equal("A <b>bold</b> claim, <code>code</code> and <a href=\"https://example.com/docs\">the docs</a>.", call.Caption);
        Assert.Equal("clip.mp4", call.FileName);
        Assert.Equal(await File.ReadAllBytesAsync(video), call.Uploaded);

        var record = Assert.Single(rig.Spool!.Pending()).Record;
        Assert.Equal(("html", call.Caption), (record["textFormat"]!.GetValue<string>(), record["text"]!.GetValue<string>()));
        var attachment = Assert.Single(record["attachments"]!.AsArray())!;
        Assert.Equal(("video", "video/mp4"), (attachment["kind"]!.GetValue<string>(), attachment["mimeType"]!.GetValue<string>()));
        Assert.DoesNotContain(WorkDir(rig), record.ToJsonString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_file_marker_uploads_the_file_as_a_document_and_journals_it()
    {
        var rig = Rig();
        var pdf = await FileAsync(WorkDir(rig), "report.pdf", "%PDF-1.4 report"u8.ToArray());

        await rig.Transport.SendReplyAsync(User, new AgentReply($"[FILE:{pdf}]\nThe report."), OutboundOrigin.Human);

        var call = Assert.Single(rig.Bot.Calls);
        Assert.Equal(("sendDocument", "The report.", "report.pdf", true), (call.Method, call.Caption, call.FileName, call.Ok));
        Assert.Null(call.SupportsStreaming);
        Assert.Equal(await File.ReadAllBytesAsync(pdf), call.Uploaded);

        var record = Assert.Single(rig.Spool!.Pending()).Record;
        Assert.Equal("The report.", record["text"]!.GetValue<string>());
        var attachment = Assert.Single(record["attachments"]!.AsArray())!;
        Assert.Equal(("document", "application/pdf"), (attachment["kind"]!.GetValue<string>(), attachment["mimeType"]!.GetValue<string>()));
    }

    [Theory]
    [InlineData("VIDEO", "clip.mp4", "sendVideo")]
    [InlineData("FILE", "report.pdf", "sendDocument")]
    public async Task A_caption_telegram_refuses_as_html_is_uploaded_again_as_plain_text(string marker, string name, string method)
    {
        var rig = Rig(FormattingMode.LegacyHtml);
        rig.Bot.FailParseEntities = true;
        var path = await FileAsync(WorkDir(rig), name, [1, 2, 3]);

        await rig.Transport.SendReplyAsync(User, new AgentReply($"{MarkdownCaption}\n[{marker}:{path}]"), OutboundOrigin.Human);

        var calls = rig.Bot.Calls;
        Assert.Equal(2, calls.Count);
        Assert.Equal((method, ParseMode.Html, false), (calls[0].Method, calls[0].ParseMode, calls[0].Ok));
        Assert.Equal((method, default(ParseMode), true), (calls[1].Method, calls[1].ParseMode, calls[1].Ok));
        Assert.Equal("A bold claim, code and the docs (https://example.com/docs).", calls[1].Caption);
        // The file is opened again for the retry: the second upload carries every byte too.
        Assert.Equal(new byte[] { 1, 2, 3 }, calls[1].Uploaded);
        var record = Assert.Single(rig.Spool!.Pending()).Record;
        Assert.Equal(("plain", calls[1].Caption), (record["textFormat"]!.GetValue<string>(), record["text"]!.GetValue<string>()));
    }

    [Fact]
    public async Task Mixed_image_video_and_file_markers_send_in_order_each_with_its_own_caption()
    {
        var rig = Rig();
        var dir = WorkDir(rig);
        var image = await FileAsync(dir, "chart.png", [0x89, 0x50, 0x4E, 0x47]);
        var video = await FileAsync(dir, "clip.mp4", [1]);
        var pdf = await FileAsync(dir, "report.pdf", [2]);

        await rig.Transport.SendReplyAsync(User, new AgentReply(
            $"The chart:\n[IMAGE:{image}]\nThe clip:\n[VIDEO:{video}]\nThe report:\n[FILE:{pdf}]"), OutboundOrigin.Human);

        Assert.Equal(
            [("sendPhoto", "The chart:"), ("sendVideo", "The clip:"), ("sendDocument", "The report:")],
            rig.Bot.Calls.Select(c => (c.Method, c.Caption)).ToArray());
        Assert.All(rig.Bot.Calls, c => Assert.True(c.Ok));
        Assert.Equal(3, rig.Spool!.Pending().Count);
    }

    // ── refusals: nothing is uploaded, the chat gets one fixed sentence ───────

    [Theory]
    [InlineData("traversal")]
    [InlineData("file-link-escape")]
    [InlineData("directory-link-escape")]
    [InlineData("broken-link")]
    [InlineData("relative")]
    [InlineData("missing")]
    [InlineData("empty")]
    [InlineData("oversized")]
    [InlineData("proc")]
    public async Task A_file_that_may_not_be_sent_is_refused_before_any_upload(string shape)
    {
        foreach (var (marker, notice) in new[] { ("VIDEO", AgentTransport.VideoUnconfirmedNotice), ("FILE", AgentTransport.FileUnconfirmedNotice) })
        {
            var rig = Rig();
            var dir = WorkDir(rig);
            var path = await RefusedPathAsync(dir, shape);

            await rig.Transport.SendReplyAsync(User, new AgentReply($"Here it is:\n[{marker}:{path}]"), OutboundOrigin.Human);

            var calls = rig.Bot.Calls;
            Assert.DoesNotContain(calls, c => c.Method is "sendVideo" or "sendDocument");
            var noticeCall = Assert.Single(calls, c => c.Text == notice);
            Assert.True(noticeCall.Ok);
            Assert.DoesNotContain(calls, c => (c.Text ?? "").Contains(dir, StringComparison.Ordinal)
                || (c.Text ?? "").Contains("/etc", StringComparison.Ordinal) || (c.Text ?? "").Contains(marker, StringComparison.Ordinal));
            // The notice is not journaled; the reply's own words are.
            Assert.DoesNotContain(rig.Spool!.Pending(), e => e.Record["text"]?.GetValue<string>() == notice);
            Assert.DoesNotContain(rig.Spool!.Pending(), e => e.Record["attachments"] is { } a && a.AsArray().Count > 0);
        }
    }

    private static async Task<string> RefusedPathAsync(string dir, string shape)
    {
        switch (shape)
        {
            case "traversal":
                return dir + "/../../../../../../../../etc/passwd";
            case "file-link-escape":
            {
                var link = Path.Combine(dir, "innocent.pdf");
                File.CreateSymbolicLink(link, "/etc/passwd");
                return link;
            }
            case "directory-link-escape":
            {
                Directory.CreateSymbolicLink(Path.Combine(dir, "docs"), "/etc");
                return Path.Combine(dir, "docs", "passwd");
            }
            case "broken-link":
            {
                var link = Path.Combine(dir, "gone.pdf");
                File.CreateSymbolicLink(link, Path.Combine(dir, "never-written.pdf"));
                return link;
            }
            case "relative":
                return "report.pdf";
            case "missing":
                return Path.Combine(dir, "missing.pdf");
            case "empty":
                return await FileAsync(dir, "empty.pdf", []);
            case "oversized":
            {
                var path = Path.Combine(dir, "huge.mp4");
                await using (var stream = File.Create(path)) stream.SetLength(LocalReplyFile.MaxUploadBytes + 1);
                return path;
            }
            case "proc":
                return "/proc/self/environ";
            default:
                throw new ArgumentOutOfRangeException(nameof(shape), shape, null);
        }
    }

    [Fact]
    public async Task An_upload_that_throws_sends_the_fixed_notice_and_journals_nothing()
    {
        foreach (var (marker, notice) in new[] { ("VIDEO", AgentTransport.VideoUnconfirmedNotice), ("FILE", AgentTransport.FileUnconfirmedNotice) })
        {
            var rig = Rig();
            rig.Bot.TimeoutUpload = true;
            var path = await FileAsync(WorkDir(rig), "out.bin", [7, 7, 7]);

            await rig.Transport.SendReplyAsync(User, new AgentReply($"[{marker}:{path}]"), OutboundOrigin.Human);

            Assert.Equal([false, true], rig.Bot.Calls.Select(c => c.Ok).ToArray());
            Assert.Equal(notice, rig.Bot.Calls[1].Text);
            Assert.DoesNotContain(rig.Bot.Calls, c => (c.Text ?? "").Contains(WorkDir(rig), StringComparison.Ordinal));
            Assert.Empty(rig.Spool!.Pending());
        }
    }

    [Fact]
    public async Task A_file_exactly_at_the_upload_limit_is_sent()
    {
        var rig = Rig();
        var path = Path.Combine(WorkDir(rig), "max.bin");
        await using (var stream = File.Create(path)) stream.SetLength(LocalReplyFile.MaxUploadBytes);

        await rig.Transport.SendReplyAsync(User, new AgentReply($"[FILE:{path}]"), OutboundOrigin.Human);

        var call = Assert.Single(rig.Bot.Calls);
        Assert.Equal(("sendDocument", true, LocalReplyFile.MaxUploadBytes), (call.Method, call.Ok, call.Uploaded!.LongLength));
    }

    // ── review round 1 ───────────────────────────────────────────────────────

    /// <summary>
    /// A notice or a command's answer can echo what the user typed (/cancel_bg &lt;id&gt;): only a turn's
    /// reply may upload, so the echoed marker is plain text and nothing is sent.
    /// </summary>
    [Fact]
    public async Task A_marker_echoed_in_a_notice_or_command_answer_never_uploads()
    {
        var rig = Rig();
        var pdf = await FileAsync(WorkDir(rig), "report.pdf", [1, 2, 3]);

        await rig.Transport.SendTextAsync(User, $"Background task '[FILE:{pdf}]' not found. Use /cancel_bg to list active tasks.");
        await rig.Transport.SendTextAsync(User, $"Cancel requested for background task '[VIDEO:{pdf}]'.");

        Assert.Equal(["sendMessage", "sendMessage"], rig.Bot.Calls.Select(c => c.Method).ToArray());
        Assert.Contains($"[FILE:{pdf}]", rig.Bot.Calls[0].Text, StringComparison.Ordinal);
        Assert.Contains($"[VIDEO:{pdf}]", rig.Bot.Calls[1].Text, StringComparison.Ordinal);
    }

    /// <summary>
    /// A reply with a tool footer is sent as one HTML message. Its [VIDEO:]/[FILE:] markers are lifted
    /// out and sent after it, refused or confirmed like any other, and no path is in the text.
    /// </summary>
    [Fact]
    public async Task A_tool_footer_reply_sends_its_files_after_the_text_and_never_shows_a_path()
    {
        var rig = Rig();
        var dir = WorkDir(rig);
        var pdf = await FileAsync(dir, "report.pdf", [4, 5, 6]);

        await rig.Transport.SendReplyAsync(User, new AgentReply(
            $"Done.\n[FILE:{pdf}]\n[VIDEO:/etc/passwd]", ToolBlockHtml: "\n<blockquote>Read report.pdf</blockquote>"),
            OutboundOrigin.Human);

        var calls = rig.Bot.Calls;
        Assert.Equal(["sendMessage", "sendDocument", "sendMessage"], calls.Select(c => c.Method).ToArray());
        Assert.All(calls, c => Assert.True(c.Ok));
        Assert.Contains("Done.", calls[0].Text, StringComparison.Ordinal);
        Assert.DoesNotContain("[FILE:", calls[0].Text, StringComparison.Ordinal);
        Assert.DoesNotContain("[VIDEO:", calls[0].Text, StringComparison.Ordinal);
        Assert.DoesNotContain(dir, calls[0].Text, StringComparison.Ordinal);
        Assert.DoesNotContain("/etc/passwd", calls[0].Text, StringComparison.Ordinal);
        Assert.Equal(new byte[] { 4, 5, 6 }, calls[1].Uploaded);
        Assert.Null(calls[1].Caption);
        Assert.Equal(AgentTransport.VideoUnconfirmedNotice, calls[2].Text);

        var records = rig.Spool!.Pending().Select(e => e.Record).ToList();
        Assert.DoesNotContain(records, r => r.ToJsonString().Contains(dir, StringComparison.Ordinal));
        Assert.Single(records, r => r["attachments"] is { } a && a.AsArray().Count == 1);
    }

    /// <summary>
    /// `..` is the parent of what has been resolved, not a textual step: with current a link to
    /// nested/sub, current/../report.pdf is nested/report.pdf, never the root's file of the same name.
    /// </summary>
    [Fact]
    public async Task A_parent_step_after_a_link_reads_the_file_the_system_would()
    {
        var rig = Rig();
        var dir = WorkDir(rig);
        await FileAsync(dir, "report.pdf", "ROOT"u8.ToArray());
        Directory.CreateDirectory(Path.Combine(dir, "nested", "sub"));
        var nested = await FileAsync(Path.Combine(dir, "nested"), "report.pdf", "NESTED"u8.ToArray());
        Directory.CreateSymbolicLink(Path.Combine(dir, "current"), Path.Combine(dir, "nested", "sub"));
        var pointer = Path.Combine(dir, "pointer.pdf");
        File.CreateSymbolicLink(pointer, "current/../report.pdf");

        Assert.Equal(nested, LocalReplyFile.Resolve(pointer, [dir], out _));
        Assert.Equal(nested, LocalReplyFile.Resolve(Path.Combine(dir, "current", "..", "report.pdf"), [dir], out _));
        // What the system itself opens through the same path, for comparison.
        Assert.Equal("NESTED", await File.ReadAllTextAsync(pointer));

        await rig.Transport.SendReplyAsync(User, new AgentReply($"[FILE:{pointer}]"), OutboundOrigin.Human);
        Assert.Equal("NESTED"u8.ToArray(), Assert.Single(rig.Bot.Calls).Uploaded);
    }

    /// <summary>
    /// The plain-text retry opens the file again, so it is checked again: a file emptied, or swapped for
    /// a link out of the workspace, after the HTML attempt is never uploaded on the retry.
    /// </summary>
    [Theory]
    [InlineData("emptied")]
    [InlineData("swapped-for-escaping-link")]
    public async Task A_file_changed_before_the_plain_text_retry_is_not_uploaded(string change)
    {
        var rig = Rig(FormattingMode.LegacyHtml);
        rig.Bot.FailParseEntities = true;
        var path = await FileAsync(WorkDir(rig), "report.pdf", [1, 2, 3]);
        rig.Bot.OnUploadCaptionRefused = () =>
        {
            File.Delete(path);
            if (change == "emptied") File.WriteAllBytes(path, []);
            else File.CreateSymbolicLink(path, "/etc/passwd");
        };

        await rig.Transport.SendReplyAsync(User, new AgentReply($"{MarkdownCaption}\n[FILE:{path}]"), OutboundOrigin.Human);

        var calls = rig.Bot.Calls;
        Assert.Equal([("sendDocument", false), ("sendMessage", true)], calls.Select(c => (c.Method, c.Ok)).ToArray());
        Assert.Equal(AgentTransport.FileUnconfirmedNotice, calls[1].Text);
        Assert.Empty(rig.Spool!.Pending());
    }

    /// <summary>
    /// Review round 2: a regular file has no components below it. A link to regular.pdf/../sibling.pdf
    /// is broken to the system (ENOTDIR), so it is refused, never read as sibling.pdf; so is a
    /// trailing slash after a file.
    /// </summary>
    [Theory]
    [InlineData("link-through-a-file")]
    [InlineData("trailing-slash")]
    public async Task A_path_that_steps_through_a_regular_file_is_refused(string shape)
    {
        var rig = Rig();
        var dir = WorkDir(rig);
        var regular = await FileAsync(dir, "regular.pdf", "REGULAR"u8.ToArray());
        await FileAsync(dir, "sibling.pdf", "SIBLING"u8.ToArray());
        string marker;
        if (shape == "link-through-a-file")
        {
            marker = Path.Combine(dir, "pointer.pdf");
            File.CreateSymbolicLink(marker, "regular.pdf/../sibling.pdf");
            Assert.ThrowsAny<IOException>(() => File.ReadAllBytes(marker)); // ENOTDIR, as the system sees it
        }
        else
        {
            marker = regular + "/";
        }

        Assert.Null(LocalReplyFile.Resolve(marker, [dir], out _));
        await rig.Transport.SendReplyAsync(User, new AgentReply($"[FILE:{marker}]"), OutboundOrigin.Human);

        var call = Assert.Single(rig.Bot.Calls);
        Assert.Equal(("sendMessage", AgentTransport.FileUnconfirmedNotice), (call.Method, call.Text));
        Assert.Empty(rig.Spool!.Pending());
    }

    // ── where no Telegram send belongs ───────────────────────────────────────

    [Theory]
    [InlineData(0L)]
    [InlineData(1L << 56)]
    public async Task A_headless_or_reserved_conversation_gets_no_upload(long chatId)
    {
        var rig = Rig();
        var path = await FileAsync(WorkDir(rig), "clip.mp4", [1]);

        await rig.Transport.SendReplyAsync(chatId, new AgentReply($"[VIDEO:{path}] [FILE:{path}]"), OutboundOrigin.Human);

        Assert.Empty(rig.Bot.Calls);
    }

    [Fact]
    public void The_tool_block_journal_never_holds_a_video_or_file_path()
    {
        var rig = Rig();
        var pieces = rig.Transport.ToolBlockJournalPieces(
            "Done. [VIDEO:/workspace/out/clip.mp4] then [FILE:/tmp/report.pdf] and [IMAGE:/workspace/a.png] end");

        var joined = string.Concat(pieces);
        Assert.DoesNotContain("/workspace", joined, StringComparison.Ordinal);
        Assert.DoesNotContain("/tmp", joined, StringComparison.Ordinal);
        Assert.Contains("Done.", joined, StringComparison.Ordinal);
        Assert.Contains("end", joined, StringComparison.Ordinal);
    }

    // ── the confinement rule itself ──────────────────────────────────────────

    [Fact]
    public async Task Only_regular_files_strictly_inside_an_allowed_root_resolve()
    {
        var allowed = Path.Combine(_root, "allowed");
        var sibling = allowed + "-sibling";
        Directory.CreateDirectory(allowed);
        Directory.CreateDirectory(sibling);
        var inside = await FileAsync(allowed, "a.pdf", [1]);
        var beside = await FileAsync(sibling, "b.pdf", [1]);
        Directory.CreateDirectory(Path.Combine(allowed, "sub"));
        var linkedInside = Path.Combine(allowed, "sub", "link.pdf");
        File.CreateSymbolicLink(linkedInside, "../a.pdf");

        Assert.Equal(inside, LocalReplyFile.Resolve(inside, [allowed], out _));
        // A relative link resolves against its own directory, to a file that is still inside.
        Assert.Equal(inside, LocalReplyFile.Resolve(linkedInside, [allowed], out _));
        // A shared name prefix is not containment.
        Assert.Null(LocalReplyFile.Resolve(beside, [allowed], out var refusal));
        Assert.Equal("outside the working and temp directories", refusal);
        // The root is a directory, not a file.
        Assert.Null(LocalReplyFile.Resolve(allowed, [allowed], out _));
    }

    [Fact]
    public void A_link_loop_does_not_resolve()
    {
        var dir = Path.Combine(_root, "loop");
        Directory.CreateDirectory(dir);
        File.CreateSymbolicLink(Path.Combine(dir, "a"), Path.Combine(dir, "b"));
        File.CreateSymbolicLink(Path.Combine(dir, "b"), Path.Combine(dir, "a"));

        Assert.Null(LocalReplyFile.Resolve(Path.Combine(dir, "a"), [dir], out _));
    }
}
