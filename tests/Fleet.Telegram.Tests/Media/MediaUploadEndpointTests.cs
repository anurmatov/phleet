using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Fleet.Shared;
using Fleet.Shared.Mcp;
using Fleet.Telegram.Media;
using Fleet.Telegram.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Telegram.Bot;
using Telegram.Bot.Exceptions;
using Telegram.Bot.Requests;

namespace Fleet.Telegram.Tests.Media;

/// <summary>
/// <c>POST /v1/media</c> (#648), hosted for real: the identity middleware with real keys, the route,
/// the real orchestrator destination client against a stub orchestrator, and SDK bot clients with
/// their default request policy against a fake Bot API. Synthetic data only.
/// </summary>
public sealed class MediaUploadEndpointTests
{
    // ── AC1 / AC3: every kind is sent once, from the agent's own bot ─────────

    [Theory]
    [InlineData("photo", "picture.png", "png", "image/png", "sendPhoto", "photo-large-id", "photo-large-unique")]
    [InlineData("photo", "picture.jpg", "jpeg", "image/jpeg", "sendPhoto", "photo-large-id", "photo-large-unique")]
    [InlineData("video", "clip.mp4", "mp4", "video/mp4", "sendVideo", "video-id", "video-unique")]
    [InlineData("audio", "track.mp3", "mp3", "audio/mpeg", "sendAudio", "audio-id", "audio-unique")]
    [InlineData("document", "report.pdf", "pdf", "application/pdf", "sendDocument", "document-id", "document-unique")]
    [InlineData("document", "chart.png", "png", "image/png", "sendDocument", "document-id", "document-unique")]
    public async Task Each_kind_is_uploaded_once_with_the_agents_own_bot(
        string kind, string fileName, string format, string contentType, string method, string fileId, string uniqueId)
    {
        await using var rig = await Rig.StartAsync();
        var file = Synthetic.Of(format);

        var reply = await rig.PostAsync(Upload(kind, fileName, file, DmChat, Caption));

        Assert.Equal(HttpStatusCode.OK, reply.Status);
        Assert.Equal(["outcome", "message_id", "date", "file_id", "file_unique_id"],
            reply.Body.EnumerateObject().Select(p => p.Name));
        Assert.Equal("sent", reply.Outcome);
        Assert.Equal(4242, reply.Body.GetProperty("message_id").GetInt64());
        Assert.Equal(1767225600, reply.Body.GetProperty("date").GetInt64());
        Assert.Equal(fileId, reply.Body.GetProperty("file_id").GetString());
        Assert.Equal(uniqueId, reply.Body.GetProperty("file_unique_id").GetString());

        var sent = Assert.Single(rig.BotApi.Requests);
        Assert.Equal(AgentBotToken, sent.Token);
        Assert.Equal(method, sent.Method);
        Assert.Equal(DmChat.ToString(CultureInfo.InvariantCulture), sent.Fields["chat_id"]);
        Assert.Equal(Caption, sent.Fields["caption"]);
        Assert.Equal(["caption", "chat_id"], sent.Fields.Keys.Order());
        Assert.Equal(kind, sent.FileField);
        Assert.Equal(fileName, sent.FileName);
        Assert.Equal(contentType, sent.FileContentType);
        Assert.Equal(file, sent.File);

        // Checked twice: before the file was read and immediately before the upload.
        Assert.Equal(2, rig.Orchestrator.Requests.Count);
        Assert.All(rig.Orchestrator.Requests, check =>
        {
            Assert.Equal("POST", check.Method);
            Assert.Equal(MediaDestinationClient.RoutePath, check.PathAndQuery);
            Assert.Equal($"{{\"agent\":\"{Agent}\",\"chat_id\":{DmChat}}}", check.Body);
            Assert.Equal(("service", "fleet-telegram"), Subject(check.Authorization));
        });

        // The route is not a tool call: no receipt.
        rig.AssertNoReceipt();
    }

    [Fact]
    public async Task Without_a_caption_no_caption_field_is_sent_and_edge_values_are_accepted()
    {
        await using var rig = await Rig.StartAsync();
        var longestName = "a" + new string('b', 123) + ".png";
        Assert.Equal(128, longestName.Length);
        const long largestGroup = -((1L << 52) - 1);

        var plain = await rig.PostAsync(Upload("photo", longestName, Synthetic.Png(), largestGroup));
        var captioned = await rig.PostAsync(Upload("photo", "a.png", Synthetic.Png(), DmChat, new string('c', 1024)));

        Assert.Equal("sent", plain.Outcome);
        Assert.Equal("sent", captioned.Outcome);
        var requests = rig.BotApi.Requests.ToArray();
        Assert.Equal(["chat_id"], requests[0].Fields.Keys);
        Assert.Equal(largestGroup.ToString(CultureInfo.InvariantCulture), requests[0].Fields["chat_id"]);
        Assert.Equal(longestName, requests[0].FileName);
        Assert.Equal(1024, requests[1].Fields["caption"].Length);
    }

    [Fact]
    public async Task Exactly_8_MiB_is_sent_and_one_byte_more_is_refused_without_an_upload()
    {
        await using var rig = await Rig.StartAsync();
        var largest = Synthetic.Png(pixelBytes: MediaUploadEndpoint.MaxFileBytes - 57);
        var tooLarge = Synthetic.Png(pixelBytes: MediaUploadEndpoint.MaxFileBytes - 56);
        Assert.Equal(8 * 1024 * 1024, largest.Length);
        Assert.Equal(8 * 1024 * 1024 + 1, tooLarge.Length);

        var accepted = await rig.PostAsync(Upload("photo", "large.png", largest));
        var refused = await rig.PostAsync(Upload("photo", "large.png", tooLarge));

        Assert.Equal("sent", accepted.Outcome);
        Assert.Equal(largest, Assert.Single(rig.BotApi.Requests).File);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, refused.Status);
        Assert.Equal("invalid_media", refused.Outcome);
        Assert.Single(rig.BotApi.Requests);
    }

    /// <summary>A body over the route's cap is refused from its declared length, before anything is read.</summary>
    [Fact]
    public async Task A_body_over_the_route_cap_is_413_invalid_media()
    {
        await using var rig = await Rig.StartAsync();
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, new Uri(rig.Url).Port);
        var stream = tcp.GetStream();
        var head = "POST /v1/media HTTP/1.1\r\nHost: 127.0.0.1\r\n"
            + $"Authorization: Bearer {AgentBearer}\r\n"
            + "Content-Type: multipart/form-data; boundary=synthetic\r\n"
            + $"Content-Length: {MediaUploadEndpoint.MaxBodyBytes + 1}\r\n\r\n--synthetic\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head));

        var (status, body) = await ReadRawResponseAsync(stream);

        Assert.Equal(413, status);
        Assert.Equal("{\"outcome\":\"invalid_media\"}", body);
        Assert.Empty(rig.BotApi.Requests);
        Assert.Empty(rig.Orchestrator.Requests);
    }

    // ── AC4: validation ──────────────────────────────────────────────────────

    [Theory]
    [InlineData("photo", "picture.png", "pdf")]      // wrong magic bytes
    [InlineData("photo", "picture.png", "broken-png")]
    [InlineData("video", "clip.png", "png")]         // kind/extension mismatch
    [InlineData("audio", "track.mp4", "mp4")]
    [InlineData("photo", "report.pdf", "pdf")]
    [InlineData("photo", "picture.png", "empty")]    // empty file
    [InlineData("document", "anim.gif", "png")]      // unsupported extension
    [InlineData("document", "noextension", "pdf")]
    public async Task Invalid_media_is_422_without_an_upload(string kind, string fileName, string format)
    {
        await using var rig = await Rig.StartAsync();

        var reply = await rig.PostAsync(Upload(kind, fileName, Synthetic.Of(format)));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, reply.Status);
        Assert.Equal("{\"outcome\":\"invalid_media\"}", reply.Raw);
        Assert.Empty(rig.BotApi.Requests);
        // Refused after the pre-file check and before the second one.
        Assert.Single(rig.Orchestrator.Requests);
    }

    // ── step 2: strict meta ──────────────────────────────────────────────────

    public static TheoryData<string> InvalidMeta() => new()
    {
        """{"chat_id":123456789,"kind":"photo","file_name":"a.png"}""",
        """{"chat_id":"123456789","kind":"photo"}""",
        """{"chat_id":"123456789","file_name":"a.png"}""",
        """{"kind":"photo","file_name":"a.png"}""",
        """{"chat_id":"123456789","kind":"photo","file_name":"a.png","agent":"other-agent"}""",
        """{"chat_id":"123456789","kind":"photo","file_name":"a.png","bot":"other"}""",
        """{"chat_id":"123456789","kind":"photo","file_name":"a.png","caption":null}""",
        """{"chat_id":"123456789","kind":"photo","file_name":"a.png","caption":""}""",
        """{"chat_id":"123456789","kind":"photo","file_name":"a.png","caption":7}""",
        $$"""{"chat_id":"123456789","kind":"photo","file_name":"a.png","caption":"{{new string('c', 1025)}}"}""",
        """{"chat_id":"123456789","kind":"sticker","file_name":"a.png"}""",
        """{"chat_id":"123456789","kind":"Photo","file_name":"a.png"}""",
        """{"chat_id":"123456789","kind":"photo","file_name":".a.png"}""",
        """{"chat_id":"123456789","kind":"photo","file_name":"../a.png"}""",
        """{"chat_id":"123456789","kind":"photo","file_name":"dir/a.png"}""",
        """{"chat_id":"123456789","kind":"photo","file_name":"a b.png"}""",
        """{"chat_id":"123456789","kind":"photo","file_name":"a.png\n"}""",
        """{"chat_id":"123456789","kind":"photo","file_name":""}""",
        $$"""{"chat_id":"123456789","kind":"photo","file_name":"{{new string('a', 125)}}.png"}""",
        """{"chat_id":"0","kind":"photo","file_name":"a.png"}""",
        """{"chat_id":"-0","kind":"photo","file_name":"a.png"}""",
        """{"chat_id":"+123456789","kind":"photo","file_name":"a.png"}""",
        """{"chat_id":" 123456789","kind":"photo","file_name":"a.png"}""",
        """{"chat_id":"123456789 ","kind":"photo","file_name":"a.png"}""",
        """{"chat_id":"1.5","kind":"photo","file_name":"a.png"}""",
        """{"chat_id":"","kind":"photo","file_name":"a.png"}""",
        """{"chat_id":"4503599627370496","kind":"photo","file_name":"a.png"}""",
        """{"chat_id":"-4503599627370496","kind":"photo","file_name":"a.png"}""",
        """{"chat_id":"72057594037927936","kind":"photo","file_name":"a.png"}""",
        """{"chat_id":"99999999999999999999","kind":"photo","file_name":"a.png"}""",
        """{"chat_id":"١٢٣","kind":"photo","file_name":"a.png"}""",
        """{"chat_id":"1","chat_id":"2","kind":"photo","file_name":"a.png"}""",
        """{"chat_id":"123456789","kind":"photo","file_name":"a.png",}""",
        """{"chat_id":"123456789","kind":"photo","file_name":"a.png"} // note""",
        """{"chat_id":"123456789","kind":"photo","file_name":"a.png""",
        """["123456789","photo","a.png"]""",
        "null",
        "",
        "{\"chat_id\":\"123456789\",\"kind\":\"photo\",\"file_name\":\"a.png\"" + new string(' ', 4100) + "}",
    };

    [Theory]
    [MemberData(nameof(InvalidMeta))]
    public async Task Malformed_or_unknown_meta_is_400_before_anything_else(string meta)
    {
        await using var rig = await Rig.StartAsync();

        var reply = await rig.PostAsync(UploadWithMeta(meta, "a.png", Synthetic.Png()));

        Assert.Equal(HttpStatusCode.BadRequest, reply.Status);
        Assert.Equal("{\"outcome\":\"invalid_request\"}", reply.Raw);
        Assert.Empty(rig.BotApi.Requests);
        Assert.Empty(rig.Orchestrator.Requests);
    }

    public static TheoryData<string> InvalidStructure() => new()
    {
        "file-first", "meta-only", "trailing-part", "meta-text-plain", "meta-latin1", "meta-with-filename",
        "meta-misnamed", "file-misnamed", "file-other-filename", "file-no-filename", "file-image-type",
        "not-multipart", "no-boundary", "garbage",
    };

    [Theory]
    [MemberData(nameof(InvalidStructure))]
    public async Task A_body_that_is_not_meta_then_file_is_400_without_an_upload(string shape)
    {
        await using var rig = await Rig.StartAsync();
        var png = Synthetic.Png();
        var meta = Encoding.UTF8.GetBytes(MetaJson(DmChat.ToString(CultureInfo.InvariantCulture), "photo", "a.png"));
        var goodMeta = new RawPart("form-data; name=\"meta\"", "application/json", meta);
        var goodFile = new RawPart("form-data; name=\"file\"; filename=\"a.png\"", "application/octet-stream", png);

        HttpContent content = shape switch
        {
            "file-first" => Raw(goodFile, goodMeta),
            "meta-only" => Raw(goodMeta),
            "trailing-part" => Raw(goodMeta, goodFile, goodFile),
            "meta-text-plain" => Raw(goodMeta with { ContentType = "text/plain" }, goodFile),
            "meta-latin1" => Raw(goodMeta with { ContentType = "application/json; charset=iso-8859-1" }, goodFile),
            "meta-with-filename" => Raw(goodMeta with { Disposition = "form-data; name=\"meta\"; filename=\"meta.json\"" }, goodFile),
            "meta-misnamed" => Raw(goodMeta with { Disposition = "form-data; name=\"metadata\"" }, goodFile),
            "file-misnamed" => Raw(goodMeta, goodFile with { Disposition = "form-data; name=\"photo\"; filename=\"a.png\"" }),
            "file-other-filename" => Raw(goodMeta, goodFile with { Disposition = "form-data; name=\"file\"; filename=\"b.png\"" }),
            "file-no-filename" => Raw(goodMeta, goodFile with { Disposition = "form-data; name=\"file\"" }),
            "file-image-type" => Raw(goodMeta, goodFile with { ContentType = "image/png" }),
            "not-multipart" => new ByteArrayContent(meta) { Headers = { ContentType = new MediaTypeHeaderValue("application/json") } },
            "no-boundary" => WithContentType(Raw(goodMeta, goodFile), "multipart/form-data"),
            "garbage" => WithContentType(new ByteArrayContent(png), "multipart/form-data; boundary=synthetic"),
            _ => throw new ArgumentOutOfRangeException(nameof(shape)),
        };

        var reply = await rig.PostAsync(content);

        Assert.Equal(HttpStatusCode.BadRequest, reply.Status);
        Assert.Equal("{\"outcome\":\"invalid_request\"}", reply.Raw);
        Assert.Empty(rig.BotApi.Requests);
    }

    /// <summary>The contract's own bytes, framed by hand rather than by HttpClient, are accepted.</summary>
    [Fact]
    public async Task A_hand_framed_body_in_the_contract_shape_is_sent()
    {
        await using var rig = await Rig.StartAsync();
        var meta = Encoding.UTF8.GetBytes(MetaJson(GroupChat.ToString(CultureInfo.InvariantCulture), "document", "notes.pdf", Caption));

        var reply = await rig.PostAsync(Raw(
            new RawPart("form-data; name=\"meta\"", "application/json", meta),
            new RawPart("form-data; name=\"file\"; filename=\"notes.pdf\"", "application/octet-stream", Synthetic.Pdf())));

        Assert.Equal("sent", reply.Outcome);
        var sent = Assert.Single(rig.BotApi.Requests);
        Assert.Equal("sendDocument", sent.Method);
        Assert.Equal(GroupChat.ToString(CultureInfo.InvariantCulture), sent.Fields["chat_id"]);
    }

    // ── AC8: identity ────────────────────────────────────────────────────────

    [Fact]
    public async Task Without_a_verified_agent_bearer_the_route_refuses_and_uploads_nothing()
    {
        await using var rig = await Rig.StartAsync();

        var none = await rig.PostAsync(Upload("photo", "a.png", Synthetic.Png()), bearer: "");
        var forged = await rig.PostAsync(Upload("photo", "a.png", Synthetic.Png()),
            bearer: AgentIdentityTokens.Mint(OtherKey, AgentIdentityTokens.PurposeAgent, Agent));
        var legacy = await rig.PostAsync(Upload("photo", "a.png", Synthetic.Png()), bearer: "",
            query: $"?agent={Agent}", headers: new() { ["X-Agent-Name"] = Agent });
        var notAToken = await rig.PostAsync(Upload("photo", "a.png", Synthetic.Png()), bearer: Agent);
        var service = await rig.PostAsync(Upload("photo", "a.png", Synthetic.Png()),
            bearer: AgentIdentityTokens.Mint(Key, AgentIdentityTokens.PurposeService, "fleet-orchestrator"));
        var operatorLike = await rig.PostAsync(Upload("photo", "a.png", Synthetic.Png()),
            bearer: AgentIdentityTokens.Mint(Key, AgentIdentityTokens.PurposeService, "operator"));

        Assert.Equal(HttpStatusCode.Unauthorized, none.Status);
        Assert.Equal("agent_identity_required", none.Body.GetProperty("error").GetString());
        Assert.Equal(HttpStatusCode.Unauthorized, forged.Status);
        Assert.Equal("agent_identity_invalid", forged.Body.GetProperty("error").GetString());
        Assert.Equal(HttpStatusCode.Unauthorized, legacy.Status);
        Assert.Equal(HttpStatusCode.Unauthorized, notAToken.Status);
        Assert.Equal(HttpStatusCode.Forbidden, service.Status);
        Assert.Equal("{\"outcome\":\"agent_caller_required\"}", service.Raw);
        Assert.Equal(HttpStatusCode.Forbidden, operatorLike.Status);
        Assert.Equal("agent_caller_required", operatorLike.Outcome);

        Assert.Empty(rig.BotApi.Requests);
        Assert.Empty(rig.Orchestrator.Requests);
    }

    /// <summary>The route's own check, for a host whose middleware resolved no caller.</summary>
    [Fact]
    public async Task A_request_no_middleware_resolved_is_401_at_the_route()
    {
        await using var rig = await Rig.StartAsync(identityMiddleware: false);

        var reply = await rig.PostAsync(Upload("photo", "a.png", Synthetic.Png()));

        Assert.Equal(HttpStatusCode.Unauthorized, reply.Status);
        Assert.Equal("{\"error\":\"agent_identity_required\"}", reply.Raw);
        Assert.Empty(rig.BotApi.Requests);
    }

    [Fact]
    public async Task No_query_or_header_can_choose_another_agent_or_bot()
    {
        await using var rig = await Rig.StartAsync();

        var reply = await rig.PostAsync(Upload("photo", "a.png", Synthetic.Png()),
            query: $"?agent={OtherAgent}&agent_name={OtherAgent}", headers: new() { ["X-Agent-Name"] = OtherAgent });

        Assert.Equal("sent", reply.Outcome);
        Assert.Equal(AgentBotToken, Assert.Single(rig.BotApi.Requests).Token);
        Assert.All(rig.Orchestrator.Requests, check => Assert.Contains($"\"agent\":\"{Agent}\"", check.Body));
    }

    // ── AC9: the agent's own bot or nothing ──────────────────────────────────

    [Fact]
    public async Task An_agent_without_its_own_bot_gets_409_and_the_notifier_is_never_used()
    {
        await using var rig = await Rig.StartAsync(agentHasBot: false);

        var reply = await rig.PostAsync(Upload("photo", "a.png", Synthetic.Png()));

        Assert.Equal(HttpStatusCode.Conflict, reply.Status);
        Assert.Equal("{\"outcome\":\"bot_unavailable\"}", reply.Raw);
        Assert.Empty(rig.BotApi.Requests);
        Assert.DoesNotContain(rig.BotApi.Requests, r => r.Token == NotifierToken);
        Assert.Empty(rig.Orchestrator.Requests);
    }

    [Fact]
    public async Task Another_agents_bot_is_never_borrowed()
    {
        await using var rig = await Rig.StartAsync(agentHasBot: false, otherAgentHasBot: true);

        var reply = await rig.PostAsync(Upload("photo", "a.png", Synthetic.Png()));

        Assert.Equal("bot_unavailable", reply.Outcome);
        Assert.Empty(rig.BotApi.Requests);
    }

    // ── AC5 / AC6 / AC7: the live destination check ─────────────────────────

    [Fact]
    public async Task A_chat_outside_the_allowlist_is_403_chat_denied_before_the_file_is_read()
    {
        await using var rig = await Rig.StartAsync();
        rig.Orchestrator.Reply = _ => Deny;

        var reply = await rig.PostAsync(Upload("photo", "a.png", Synthetic.Png(), GroupChat));

        Assert.Equal(HttpStatusCode.Forbidden, reply.Status);
        Assert.Equal("{\"outcome\":\"chat_denied\"}", reply.Raw);
        Assert.Empty(rig.BotApi.Requests);
        Assert.Equal($"{{\"agent\":\"{Agent}\",\"chat_id\":{GroupChat}}}", Assert.Single(rig.Orchestrator.Requests).Body);
    }

    /// <summary>The body is a stream: the first check is made while the file section has not been sent yet.</summary>
    [Fact]
    public async Task The_first_check_runs_before_any_file_byte_has_arrived()
    {
        await using var rig = await Rig.StartAsync();
        var meta = MetaJson(DmChat.ToString(CultureInfo.InvariantCulture), "photo", "a.png");
        byte[] upToFile =
        [
            .. Encoding.ASCII.GetBytes("--synthetic\r\nContent-Disposition: form-data; name=\"meta\"\r\nContent-Type: application/json\r\n\r\n"),
            .. Encoding.UTF8.GetBytes(meta),
            .. Encoding.ASCII.GetBytes("\r\n--synthetic\r\n"),
        ];
        byte[] fileOnward =
        [
            .. Encoding.ASCII.GetBytes("Content-Disposition: form-data; name=\"file\"; filename=\"a.png\"\r\nContent-Type: application/octet-stream\r\n\r\n"),
            .. Synthetic.Png(),
            .. Encoding.ASCII.GetBytes("\r\n--synthetic--\r\n"),
        ];
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, new Uri(rig.Url).Port);
        var stream = tcp.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes("POST /v1/media HTTP/1.1\r\nHost: 127.0.0.1\r\n"
            + $"Authorization: Bearer {AgentBearer}\r\nContent-Type: multipart/form-data; boundary=synthetic\r\n"
            + $"Content-Length: {upToFile.Length + fileOnward.Length}\r\n\r\n"));
        await stream.WriteAsync(upToFile);

        await Eventually(() => rig.Orchestrator.Requests.Count == 1);
        Assert.Empty(rig.BotApi.Requests);
        await stream.WriteAsync(fileOnward);
        var (status, body) = await ReadRawResponseAsync(stream);

        Assert.Equal(200, status);
        Assert.Equal("sent", JsonDocument.Parse(body).RootElement.GetProperty("outcome").GetString());
        Assert.Equal(2, rig.Orchestrator.Requests.Count);
        Assert.Equal(Synthetic.Png(), Assert.Single(rig.BotApi.Requests).File);
    }

    [Fact]
    public async Task Removal_between_the_two_checks_is_chat_denied_with_no_upload()
    {
        await using var rig = await Rig.StartAsync();
        rig.Orchestrator.Reply = call => call == 0 ? Allow : Deny;

        var reply = await rig.PostAsync(Upload("photo", "a.png", Synthetic.Png()));

        Assert.Equal(HttpStatusCode.Forbidden, reply.Status);
        Assert.Equal("chat_denied", reply.Outcome);
        Assert.Equal(2, rig.Orchestrator.Requests.Count);
        Assert.Empty(rig.BotApi.Requests);
    }

    [Fact]
    public async Task A_failed_second_check_is_destination_unverified_with_no_upload()
    {
        await using var rig = await Rig.StartAsync();
        rig.Orchestrator.Reply = call => call == 0 ? Allow : new Answer(500, "{}");

        var reply = await rig.PostAsync(Upload("photo", "a.png", Synthetic.Png()));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, reply.Status);
        Assert.Equal("destination_unverified", reply.Outcome);
        Assert.Empty(rig.BotApi.Requests);
    }

    public static TheoryData<string> FailedChecks() => new()
    {
        "500", "404", "503", "403", "401", "redirect", "abort",
        "not-json", "empty", "string-allowed", "number-allowed", "null-allowed", "extra-key", "array", "duplicate",
    };

    [Theory]
    [MemberData(nameof(FailedChecks))]
    public async Task An_orchestrator_without_a_clean_answer_is_destination_unverified(string failure)
    {
        await using var rig = await Rig.StartAsync();
        rig.Orchestrator.Reply = _ => failure switch
        {
            "500" => new Answer(500, "{\"allowed\":true}"),
            "404" => new Answer(404, ""),
            "503" => new Answer(503, "{\"error\":\"database_unavailable\"}"),
            "403" => new Answer(403, "{\"error\":\"service_not_permitted\"}"),
            "401" => new Answer(401, "{\"error\":\"agent_identity_required\"}"),
            "redirect" => new Redirect("/elsewhere"),
            "abort" => new Abort(),
            "not-json" => new Answer(200, "allowed"),
            "empty" => new Answer(200, ""),
            "string-allowed" => new Answer(200, "{\"allowed\":\"true\"}"),
            "number-allowed" => new Answer(200, "{\"allowed\":1}"),
            "null-allowed" => new Answer(200, "{\"allowed\":null}"),
            "extra-key" => new Answer(200, "{\"allowed\":true,\"agent\":\"example-agent\"}"),
            "array" => new Answer(200, "[true]"),
            "duplicate" => new Answer(200, "{\"allowed\":false,\"allowed\":true}"),
            _ => throw new ArgumentOutOfRangeException(nameof(failure)),
        };

        var reply = await rig.PostAsync(Upload("photo", "a.png", Synthetic.Png()));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, reply.Status);
        Assert.Equal("{\"outcome\":\"destination_unverified\"}", reply.Raw);
        Assert.Empty(rig.BotApi.Requests);
        // One check, never followed anywhere.
        var check = Assert.Single(rig.Orchestrator.Requests);
        Assert.Equal(MediaDestinationClient.RoutePath, check.PathAndQuery);
    }

    [Fact]
    public async Task An_orchestrator_that_never_answers_is_destination_unverified_after_5_s()
    {
        await using var rig = await Rig.StartAsync();
        rig.Orchestrator.Reply = _ => new Hang();
        var clock = Stopwatch.StartNew();

        var reply = await rig.PostAsync(Upload("photo", "a.png", Synthetic.Png()));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, reply.Status);
        Assert.Equal("destination_unverified", reply.Outcome);
        Assert.InRange(clock.Elapsed, TimeSpan.FromSeconds(4.5), TimeSpan.FromSeconds(15));
        Assert.Empty(rig.BotApi.Requests);
    }

    [Fact]
    public async Task An_unreachable_orchestrator_is_destination_unverified()
    {
        await using var rig = await Rig.StartAsync(orchestratorUrl: ClosedPortUrl());

        var reply = await rig.PostAsync(Upload("photo", "a.png", Synthetic.Png()));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, reply.Status);
        Assert.Equal("destination_unverified", reply.Outcome);
        Assert.Empty(rig.BotApi.Requests);
    }

    /// <summary>The DI seam another test project uses: a stub destination client replaces the orchestrator check.</summary>
    [Fact]
    public async Task A_stub_destination_client_replaces_the_orchestrator_check()
    {
        var stub = new ScriptedDestinations(MediaDestinationVerdict.Allowed, MediaDestinationVerdict.Denied);
        await using var rig = await Rig.StartAsync(destinations: stub);

        var reply = await rig.PostAsync(Upload("video", "clip.mp4", Synthetic.Mp4(), GroupChat));

        Assert.Equal("chat_denied", reply.Outcome);
        Assert.Equal([(Agent, GroupChat), (Agent, GroupChat)], stub.Calls);
        Assert.Empty(rig.Orchestrator.Requests);
        Assert.Empty(rig.BotApi.Requests);
    }

    // ── AC10: one Bot API request, whatever it answers ───────────────────────

    [Fact]
    public async Task An_upload_accepted_then_dropped_is_delivery_unknown_after_exactly_one_request()
    {
        await using var rig = await Rig.StartAsync();

        // A first upload leaves a pooled connection, so the drop happens on a reused one.
        Assert.Equal("sent", (await rig.PostAsync(Upload("photo", "a.png", Synthetic.Png()))).Outcome);
        rig.BotApi.Reply = _ => new Drop();
        var reply = await rig.PostAsync(Upload("photo", "a.png", Synthetic.Png(), caption: Caption));

        Assert.Equal(HttpStatusCode.GatewayTimeout, reply.Status);
        Assert.Equal("{\"outcome\":\"delivery_unknown\"}", reply.Raw);
        await Task.Delay(200);
        Assert.Equal(2, rig.BotApi.Requests.Count);
        Assert.Equal(Synthetic.Png(), rig.BotApi.Requests.Last().File);
    }

    [Fact]
    public async Task A_429_with_retry_after_is_telegram_rejected_after_exactly_one_request()
    {
        await using var rig = await Rig.StartAsync();
        rig.BotApi.Reply = _ => new Answer(429,
            "{\"ok\":false,\"error_code\":429,\"description\":\"Too Many Requests: retry after 1\",\"parameters\":{\"retry_after\":1}}");
        var clock = Stopwatch.StartNew();

        var reply = await rig.PostAsync(Upload("photo", "a.png", Synthetic.Png()));

        Assert.Equal(HttpStatusCode.BadGateway, reply.Status);
        Assert.Equal("{\"outcome\":\"telegram_rejected\"}", reply.Raw);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(1), "the SDK must not wait out retry_after");
        await Task.Delay(1500);
        Assert.Single(rig.BotApi.Requests);
    }

    public static TheoryData<int, string, string> BotAnswers() => new()
    {
        { 400, "{\"ok\":false,\"error_code\":400,\"description\":\"Bad Request: chat not found\"}", "telegram_rejected" },
        { 403, "{\"ok\":false,\"error_code\":403,\"description\":\"Forbidden: bot was blocked by the user\"}", "telegram_rejected" },
        { 413, "{\"ok\":false,\"error_code\":413,\"description\":\"Request Entity Too Large\"}", "telegram_rejected" },
        { 500, "{\"ok\":false,\"error_code\":500,\"description\":\"Internal Server Error\"}", "telegram_rejected" },
        { 502, "<html>bad gateway</html>", "delivery_unknown" },
        { 500, "{\"ok\":false,\"error_code\":400,\"description\":\"mismatched status\"}", "delivery_unknown" },
        { 400, "{\"ok\":false,\"error_code\":302,\"description\":\"out of range\"}", "delivery_unknown" },
        { 400, "{\"ok\":true,\"error_code\":400}", "delivery_unknown" },
        { 200, "{\"ok\":false,\"error_code\":400,\"description\":\"refused with 200\"}", "delivery_unknown" },
        { 200, "not json", "delivery_unknown" },
        { 200, "{\"ok\":true}", "delivery_unknown" },
        { 200, "{\"ok\":true,\"result\":{\"message_id\":0,\"date\":1767225600,\"chat\":{\"id\":123456789,\"type\":\"private\"},\"photo\":[{\"file_id\":\"f\",\"file_unique_id\":\"u\",\"width\":1,\"height\":1}]}}", "delivery_unknown" },
        { 200, "{\"ok\":true,\"result\":{\"message_id\":5,\"date\":1767225600,\"chat\":{\"id\":42,\"type\":\"private\"},\"photo\":[{\"file_id\":\"f\",\"file_unique_id\":\"u\",\"width\":1,\"height\":1}]}}", "delivery_unknown" },
        { 200, "{\"ok\":true,\"result\":{\"message_id\":5,\"date\":1767225600,\"chat\":{\"id\":123456789,\"type\":\"private\"}}}", "delivery_unknown" },
        { 200, "{\"ok\":true,\"result\":{\"message_id\":5,\"date\":1767225600,\"chat\":{\"id\":123456789,\"type\":\"private\"},\"photo\":[]}}", "delivery_unknown" },
        { 200, "{\"ok\":true,\"result\":{\"message_id\":5,\"date\":1767225600,\"chat\":{\"id\":123456789,\"type\":\"private\"},\"photo\":[{\"file_id\":\"\",\"file_unique_id\":\"u\",\"width\":1,\"height\":1},{\"file_id\":\"f\",\"file_unique_id\":\"u\",\"width\":1,\"height\":1}]}}", "delivery_unknown" },
        { 200, "{\"ok\":true,\"result\":{\"message_id\":5,\"date\":1767225600,\"chat\":{\"id\":123456789,\"type\":\"private\"},\"document\":{\"file_id\":\"f\",\"file_unique_id\":\"u\"}}}", "delivery_unknown" },
    };

    [Theory]
    [MemberData(nameof(BotAnswers))]
    public async Task Every_Bot_API_answer_maps_to_one_outcome_after_one_request(int status, string body, string outcome)
    {
        await using var rig = await Rig.StartAsync();
        rig.BotApi.Reply = _ => new Answer(status, body);

        var reply = await rig.PostAsync(Upload("photo", "a.png", Synthetic.Png()));

        Assert.Equal(outcome, reply.Outcome);
        Assert.Equal(outcome == "telegram_rejected" ? HttpStatusCode.BadGateway : HttpStatusCode.GatewayTimeout, reply.Status);
        Assert.Single(rig.BotApi.Requests);
        rig.AssertNoReceipt();
    }

    // ── AC17: nothing private in the logs ────────────────────────────────────

    [Fact]
    public async Task Logs_carry_only_agent_kind_bytes_and_outcome()
    {
        await using var rig = await Rig.StartAsync();
        const string fileName = "synthetic-private-name.pdf";
        var file = Synthetic.Pdf();

        Assert.Equal("sent", (await rig.PostAsync(Upload("document", fileName, file, DmChat, Caption))).Outcome);
        rig.BotApi.Reply = _ => new Answer(400, "{\"ok\":false,\"error_code\":400,\"description\":\"Bad Request: " + Caption + "\"}");
        Assert.Equal("telegram_rejected", (await rig.PostAsync(Upload("document", fileName, file, DmChat, Caption))).Outcome);
        rig.BotApi.Reply = _ => new Drop();
        Assert.Equal("delivery_unknown", (await rig.PostAsync(Upload("document", fileName, file, DmChat, Caption))).Outcome);
        rig.Orchestrator.Reply = _ => Deny;
        Assert.Equal("chat_denied", (await rig.PostAsync(Upload("document", fileName, file, DmChat, Caption))).Outcome);
        Assert.Equal("invalid_request", (await rig.PostAsync(UploadWithMeta(
            $$"""{"chat_id":"1","kind":"document","file_name":"{{fileName}}","caption":"{{Caption}}","x":1}""", fileName, file))).Outcome);
        await rig.PostAsync(Upload("document", fileName, file, DmChat, Caption), bearer: "");

        var lines = rig.Logs.Lines.ToArray();
        Assert.Contains(lines, l => l.Contains($"telegram_media: agent={Agent} kind=document bytes={file.Length} outcome=sent"));
        Assert.Contains(lines, l => l.Contains("outcome=telegram_rejected"));
        Assert.Contains(lines, l => l.Contains("outcome=delivery_unknown"));
        Assert.Contains(lines, l => l.Contains($"telegram_media: agent={Agent} kind=document bytes=0 outcome=chat_denied"));

        var serviceToken = AgentIdentityTokens.Mint(Key, AgentIdentityTokens.PurposeService, "fleet-telegram");
        string[] secrets =
        [
            Caption, fileName, AgentBearer, serviceToken, AgentBotToken, NotifierToken,
            Convert.ToBase64String(file), Encoding.ASCII.GetString(file), Synthetic.PdfMarker,
            Convert.ToHexString(file[..16]),
        ];
        foreach (var secret in secrets)
            Assert.DoesNotContain(lines, l => l.Contains(secret, StringComparison.Ordinal));
    }

    // ── support ──────────────────────────────────────────────────────────────

    private const string Agent = "example-agent";
    private const string OtherAgent = "other-agent";
    private const long DmChat = 123456789;
    private const long GroupChat = -1001234567890;
    private const string AgentBotToken = "111111:synthetic-agent-bot-token";
    private const string OtherBotToken = "222222:synthetic-other-bot-token";
    private const string NotifierToken = "999999:synthetic-notifier-token";
    private const string Caption = "synthetic caption 7f3a";

    private static readonly byte[] Key = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();
    private static readonly byte[] OtherKey = Enumerable.Range(101, 32).Select(i => (byte)i).ToArray();
    private static readonly string AgentBearer = AgentIdentityTokens.Mint(Key, AgentIdentityTokens.PurposeAgent, Agent);

    internal static string KeyText(byte[] key) =>
        Convert.ToBase64String(key).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    internal static readonly Answer Allow = new(200, "{\"allowed\":true}");
    internal static readonly Answer Deny = new(200, "{\"allowed\":false}");

    internal static (string Purpose, string Subject) Subject(string authorization)
    {
        Assert.True(AgentIdentityTokens.TryVerify(AgentIdentityTokens.BearerOf(authorization), [Key], out var purpose, out var subject));
        return (purpose, subject);
    }

    internal static Dictionary<string, string?> Configuration(string orchestratorUrl) => new()
    {
        ["AgentIdentity:Key"] = KeyText(Key),
        ["AgentIdentity:OrchestratorUrl"] = orchestratorUrl,
    };

    private static MultipartFormDataContent Upload(
        string kind, string fileName, byte[] file, long chatId = DmChat, string? caption = null) =>
        UploadWithMeta(MetaJson(chatId.ToString(CultureInfo.InvariantCulture), kind, fileName, caption), fileName, file);

    /// <summary>The body as an HttpClient-based agent builds it: <c>meta</c>, then <c>file</c>.</summary>
    private static MultipartFormDataContent UploadWithMeta(string meta, string fileName, byte[] file)
    {
        var form = new MultipartFormDataContent();
        form.Add(new StringContent(meta, Encoding.UTF8, "application/json"), "meta");
        var part = new ByteArrayContent(file);
        part.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        form.Add(part, "file", fileName);
        return form;
    }

    private static string MetaJson(string chatId, string kind, string fileName, string? caption = null)
    {
        var meta = new JsonObject { ["chat_id"] = chatId, ["kind"] = kind, ["file_name"] = fileName };
        if (caption is not null) meta["caption"] = caption;
        return meta.ToJsonString();
    }

    private sealed record RawPart(string Disposition, string? ContentType, byte[] Body);

    private static ByteArrayContent Raw(params RawPart[] parts)
    {
        using var body = new MemoryStream();
        void Ascii(string s) => body.Write(Encoding.ASCII.GetBytes(s));
        foreach (var part in parts)
        {
            Ascii("--synthetic\r\n");
            Ascii($"Content-Disposition: {part.Disposition}\r\n");
            if (part.ContentType is not null) Ascii($"Content-Type: {part.ContentType}\r\n");
            Ascii("\r\n");
            body.Write(part.Body);
            Ascii("\r\n");
        }
        Ascii("--synthetic--\r\n");
        return WithContentType(new ByteArrayContent(body.ToArray()), "multipart/form-data; boundary=synthetic");
    }

    private static T WithContentType<T>(T content, string contentType) where T : HttpContent
    {
        content.Headers.Remove("Content-Type");
        content.Headers.TryAddWithoutValidation("Content-Type", contentType);
        return content;
    }

    internal static string ClosedPortUrl()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return $"http://127.0.0.1:{port}";
    }

    private static async Task<(int Status, string Body)> ReadRawResponseAsync(NetworkStream stream)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var received = new List<byte>();
        var buffer = new byte[4096];
        int headerEnd;
        while ((headerEnd = IndexOf(received, "\r\n\r\n"u8.ToArray())) < 0)
        {
            var read = await stream.ReadAsync(buffer, timeout.Token);
            Assert.True(read > 0, "the connection closed before a response");
            received.AddRange(buffer.AsSpan(0, read).ToArray());
        }
        var head = Encoding.ASCII.GetString(received.ToArray(), 0, headerEnd);
        var status = int.Parse(head.Split(' ')[1], CultureInfo.InvariantCulture);
        var length = int.Parse(head.Split("\r\n").Single(l => l.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
            .Split(':')[1].Trim(), CultureInfo.InvariantCulture);
        while (received.Count < headerEnd + 4 + length)
        {
            var read = await stream.ReadAsync(buffer, timeout.Token);
            Assert.True(read > 0, "the connection closed before the body");
            received.AddRange(buffer.AsSpan(0, read).ToArray());
        }
        return (status, Encoding.UTF8.GetString(received.ToArray(), headerEnd + 4, length));
    }

    private static async Task Eventually(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "condition not met within 10 s");
            await Task.Delay(10);
        }
    }

    private static int IndexOf(List<byte> haystack, byte[] needle)
    {
        for (var i = 0; i + needle.Length <= haystack.Count; i++)
            if (needle.Select((b, j) => haystack[i + j] == b).All(x => x)) return i;
        return -1;
    }

    internal static async Task<WebApplication> StartHostAsync(Action<WebApplication> map)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();
        map(app);
        await app.StartAsync();
        return app;
    }

    internal sealed record Reply(HttpStatusCode Status, string Raw, JsonElement Body)
    {
        public string? Outcome => Body.ValueKind == JsonValueKind.Object && Body.TryGetProperty("outcome", out var o) ? o.GetString() : null;
    }

    /// <summary>The route as Program.cs wires it, with a fake Bot API and a stub orchestrator behind it.</summary>
    private sealed class Rig : IAsyncDisposable
    {
        private WebApplication _app = null!;
        private HttpClient _http = null!;

        public FakeBotApi BotApi { get; private set; } = null!;
        public StubOrchestrator Orchestrator { get; private set; } = null!;
        public LogCapture Logs { get; } = new();
        public RecordingReceipts Receipts { get; } = new();
        public ToolSendReceiptPublisher Publisher { get; private set; } = null!;
        public string Url => _app.Urls.Single();

        public static async Task<Rig> StartAsync(
            bool agentHasBot = true, bool otherAgentHasBot = false, IMediaDestinationClient? destinations = null,
            string? orchestratorUrl = null, bool identityMiddleware = true)
        {
            var rig = new Rig();
            rig.BotApi = await FakeBotApi.StartAsync();
            rig.Orchestrator = await StubOrchestrator.StartAsync();

            // The production factory's client, with only the Bot API origin moved: the SDK's default
            // request policy (429 retries on) is what the route must neutralize.
            var bots = new BotClientFactory(NullLogger<BotClientFactory>.Instance,
                token => new TelegramBotClient(new TelegramBotClientOptions(token, rig.BotApi.Url)));
            var tokens = new Dictionary<string, string>();
            if (agentHasBot) tokens[Agent] = AgentBotToken;
            if (otherAgentHasBot) tokens[OtherAgent] = OtherBotToken;
            bots.ApplyAgentTokens(tokens);
            bots.ApplyNotifierToken(NotifierToken);

            rig.Publisher = new ToolSendReceiptPublisher(rig.Receipts, NullLogger<ToolSendReceiptPublisher>.Instance);

            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                ApplicationName = "Fleet.Telegram",
                EnvironmentName = Environments.Production,
            });
            builder.Configuration.Sources.Clear();
            builder.Configuration.AddInMemoryCollection(Configuration(orchestratorUrl ?? rig.Orchestrator.Url));
            builder.Logging.ClearProviders();
            builder.Logging.SetMinimumLevel(LogLevel.Trace);
            builder.Logging.AddProvider(rig.Logs);
            builder.WebHost.UseUrls("http://127.0.0.1:0");

            builder.Services.AddAgentIdentity(builder.Configuration);
            builder.Services.AddSingleton(bots);
            builder.Services.AddSingleton(rig.Publisher);
            builder.Services.AddSingleton<TelegramSender>();
            builder.Services.AddTelegramMedia(builder.Configuration);
            if (destinations is not null) builder.Services.AddSingleton(destinations);

            rig._app = builder.Build();
            if (identityMiddleware)
                rig._app.UseAgentIdentity(c => !c.Request.Path.Equals("/health", StringComparison.OrdinalIgnoreCase));
            rig._app.MapTelegramMedia();
            await rig._app.StartAsync();

            rig._http = new HttpClient { BaseAddress = new Uri(rig.Url), Timeout = TimeSpan.FromSeconds(60) };
            return rig;
        }

        /// <param name="bearer">Null: the agent's own token. Empty: no Authorization header.</param>
        public async Task<Reply> PostAsync(
            HttpContent content, string? bearer = null, string query = "", Dictionary<string, string>? headers = null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, MediaUploadEndpoint.Route + query) { Content = content };
            bearer ??= AgentBearer;
            if (bearer.Length > 0) request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + bearer);
            foreach (var (name, value) in headers ?? []) request.Headers.TryAddWithoutValidation(name, value);

            using var response = await _http.SendAsync(request);
            var raw = await response.Content.ReadAsStringAsync();
            var body = raw.Length == 0 ? default : JsonDocument.Parse(raw).RootElement.Clone();
            if (raw.Length > 0)
                Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
            return new Reply(response.StatusCode, raw, body);
        }

        public void AssertNoReceipt()
        {
            Assert.Equal(0, Publisher.Pending);
            Assert.Equal(0, Publisher.Counters.Published);
            Assert.Equal(0, Receipts.Count);
        }

        public async ValueTask DisposeAsync()
        {
            _http?.Dispose();
            if (_app is not null) await _app.DisposeAsync();
            if (BotApi is not null) await BotApi.DisposeAsync();
            if (Orchestrator is not null) await Orchestrator.DisposeAsync();
            Publisher?.Dispose();
        }
    }

    internal abstract record StubReply;
    internal sealed record Answer(int Status, string Body) : StubReply;
    internal sealed record Accept(long? ChatId = null) : StubReply;
    internal sealed record Drop : StubReply;
    internal sealed record Abort : StubReply;
    internal sealed record Hang : StubReply;
    internal sealed record Redirect(string Location) : StubReply;

    internal sealed class BotRequest
    {
        public required string Token { get; init; }
        public required string Method { get; init; }
        public Dictionary<string, string> Fields { get; } = new(StringComparer.Ordinal);
        public string? FileField { get; set; }
        public string? FileName { get; set; }
        public string? FileContentType { get; set; }
        public byte[]? File { get; set; }
    }

    /// <summary>A Bot API stand-in on loopback: records every request and answers as scripted.</summary>
    internal sealed class FakeBotApi : IAsyncDisposable
    {
        private WebApplication _app = null!;

        public ConcurrentQueue<BotRequest> Requests { get; } = new();
        public Func<BotRequest, StubReply> Reply { get; set; } = _ => new Accept();
        public string Url => _app.Urls.Single();

        public static async Task<FakeBotApi> StartAsync()
        {
            var fake = new FakeBotApi();
            fake._app = await StartHostAsync(app => app.Run(fake.HandleAsync));
            return fake;
        }

        private async Task HandleAsync(HttpContext context)
        {
            var segments = context.Request.Path.Value!.Split('/', StringSplitOptions.RemoveEmptyEntries);
            var request = new BotRequest { Token = segments[0]["bot".Length..], Method = segments[^1] };

            if (Microsoft.Net.Http.Headers.MediaTypeHeaderValue.TryParse(context.Request.ContentType, out var type)
                && type.MediaType.Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase))
            {
                var reader = new MultipartReader(
                    Microsoft.Net.Http.Headers.HeaderUtilities.RemoveQuotes(type.Boundary).Value!, context.Request.Body);
                while (await reader.ReadNextSectionAsync() is { } section)
                {
                    Microsoft.Net.Http.Headers.ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var disposition);
                    using var buffer = new MemoryStream();
                    await section.Body.CopyToAsync(buffer);
                    var name = Microsoft.Net.Http.Headers.HeaderUtilities.RemoveQuotes(disposition!.Name).Value!;
                    if (disposition.FileName.HasValue || disposition.FileNameStar.HasValue)
                    {
                        request.FileField = name;
                        request.FileName = Microsoft.Net.Http.Headers.HeaderUtilities.RemoveQuotes(disposition.FileName).Value;
                        request.FileContentType = section.ContentType;
                        request.File = buffer.ToArray();
                    }
                    else
                    {
                        request.Fields[name] = Encoding.UTF8.GetString(buffer.ToArray());
                    }
                }
            }
            else
            {
                await context.Request.Body.CopyToAsync(Stream.Null);
            }

            Requests.Enqueue(request);
            switch (Reply(request))
            {
                case Accept accept:
                    await WriteAsync(context, 200, Accepted(request, accept.ChatId));
                    break;
                case Answer answer:
                    await WriteAsync(context, answer.Status, answer.Body);
                    break;
                default:
                    context.Abort();
                    break;
            }
        }

        private static async Task WriteAsync(HttpContext context, int status, string body)
        {
            context.Response.StatusCode = status;
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync(body);
        }

        /// <summary>The message Telegram returns for an accepted upload of the request's kind.</summary>
        private static string Accepted(BotRequest request, long? chatId)
        {
            if (request.Method == "getMe")
                return "{\"ok\":true,\"result\":{\"id\":111111,\"is_bot\":true,\"first_name\":\"Synthetic\"}}";

            var chat = chatId ?? long.Parse(request.Fields["chat_id"], CultureInfo.InvariantCulture);
            static JsonObject File(string prefix) => new() { ["file_id"] = prefix + "-id", ["file_unique_id"] = prefix + "-unique" };
            var message = new JsonObject
            {
                ["message_id"] = 4242,
                ["date"] = 1767225600,
                ["chat"] = new JsonObject { ["id"] = chat, ["type"] = chat > 0 ? "private" : "supergroup" },
            };
            switch (request.Method)
            {
                case "sendPhoto":
                    var small = File("photo-small");
                    small["width"] = 1; small["height"] = 1;
                    var large = File("photo-large");
                    large["width"] = 1; large["height"] = 1;
                    message["photo"] = new JsonArray(small, large);
                    break;
                case "sendVideo":
                    var video = File("video");
                    video["width"] = 1; video["height"] = 1; video["duration"] = 1;
                    message["video"] = video;
                    break;
                case "sendAudio":
                    var audio = File("audio");
                    audio["duration"] = 1;
                    message["audio"] = audio;
                    break;
                case "sendDocument":
                    message["document"] = File("document");
                    break;
            }
            return new JsonObject { ["ok"] = true, ["result"] = message }.ToJsonString();
        }

        public async ValueTask DisposeAsync() => await _app.DisposeAsync();
    }

    internal sealed record DestinationRequest(string Method, string PathAndQuery, string Authorization, string? ContentType, string Body);

    /// <summary>An orchestrator stand-in: records every request and answers as scripted by call number.</summary>
    internal sealed class StubOrchestrator : IAsyncDisposable
    {
        private WebApplication _app = null!;
        private int _calls;

        public ConcurrentQueue<DestinationRequest> Requests { get; } = new();
        public Func<int, StubReply> Reply { get; set; } = _ => Allow;
        public string Url => _app.Urls.Single();

        public static async Task<StubOrchestrator> StartAsync()
        {
            var stub = new StubOrchestrator();
            stub._app = await StartHostAsync(app => app.Run(stub.HandleAsync));
            return stub;
        }

        private async Task HandleAsync(HttpContext context)
        {
            using var reader = new StreamReader(context.Request.Body, Encoding.UTF8);
            var body = await reader.ReadToEndAsync();
            Requests.Enqueue(new DestinationRequest(context.Request.Method,
                context.Request.Path + context.Request.QueryString, context.Request.Headers.Authorization.ToString(),
                context.Request.ContentType, body));

            switch (Reply(Interlocked.Increment(ref _calls) - 1))
            {
                case Answer answer:
                    context.Response.StatusCode = answer.Status;
                    context.Response.ContentType = "application/json";
                    await context.Response.WriteAsync(answer.Body);
                    break;
                case Redirect redirect:
                    context.Response.StatusCode = 307;
                    context.Response.Headers.Location = redirect.Location;
                    break;
                case Hang:
                    try { await Task.Delay(TimeSpan.FromSeconds(30), context.RequestAborted); }
                    catch (OperationCanceledException) { }
                    break;
                default:
                    context.Abort();
                    break;
            }
        }

        public async ValueTask DisposeAsync() => await _app.DisposeAsync();
    }

    private sealed class ScriptedDestinations(params MediaDestinationVerdict[] verdicts) : IMediaDestinationClient
    {
        private int _calls;

        public List<(string Agent, long ChatId)> Calls { get; } = [];

        public Task<MediaDestinationVerdict> CheckAsync(string agent, long chatId, CancellationToken ct)
        {
            lock (Calls) Calls.Add((agent, chatId));
            var call = Interlocked.Increment(ref _calls) - 1;
            return Task.FromResult(verdicts[Math.Min(call, verdicts.Length - 1)]);
        }
    }

    internal sealed class RecordingReceipts : IToolSendReceiptTransport
    {
        private int _count;

        public int Count => _count;

        public Task PublishAsync(string routingKey, ReadOnlyMemory<byte> body, CancellationToken ct)
        {
            Interlocked.Increment(ref _count);
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>Every line any logger of the route's host wrote, with its structured values and exception.</summary>
    internal sealed class LogCapture : ILoggerProvider
    {
        public ConcurrentQueue<string> Lines { get; } = new();

        public ILogger CreateLogger(string categoryName) => new Capturing(this, categoryName);

        public void Dispose() { }

        private sealed class Capturing(LogCapture owner, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull
            {
                owner.Lines.Enqueue($"scope {category}: {state}");
                return null;
            }

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                var line = new StringBuilder($"{logLevel} {category}: {formatter(state, exception)}");
                if (state is IEnumerable<KeyValuePair<string, object?>> values)
                    foreach (var (key, value) in values) line.Append($" | {key}={value}");
                if (exception is not null) line.Append(" | ").Append(exception);
                owner.Lines.Enqueue(line.ToString());
            }
        }
    }
}

/// <summary>Synthetic files that pass (or, by name, fail) <c>MediaFormat</c>. No real media.</summary>
internal static class Synthetic
{
    public const string PdfMarker = "synthetic-pdf-marker-5c1e";

    public static byte[] Of(string format) => format switch
    {
        "png" => Png(),
        "jpeg" => Jpeg(),
        "mp4" => Mp4(),
        "mp3" => Mp3(),
        "pdf" => Pdf(),
        "broken-png" => Png()[..^12],
        "empty" => [],
        _ => throw new ArgumentOutOfRangeException(nameof(format)),
    };

    /// <summary>A 1×1 PNG: signature, IHDR, one IDAT of <paramref name="pixelBytes"/>, IEND. 57 bytes plus the pixels.</summary>
    public static byte[] Png(int pixelBytes = 16)
    {
        using var png = new MemoryStream();
        png.Write([137, 80, 78, 71, 13, 10, 26, 10]);
        Chunk(png, "IHDR", [0, 0, 0, 1, 0, 0, 0, 1, 8, 2, 0, 0, 0]);
        var pixels = new byte[pixelBytes];
        for (var i = 0; i < pixels.Length; i++) pixels[i] = (byte)(i * 31 + 7);
        Chunk(png, "IDAT", pixels);
        Chunk(png, "IEND", []);
        return png.ToArray();
    }

    /// <summary>SOI, a 1×1 baseline SOF0, SOS with two scan bytes, EOI.</summary>
    public static byte[] Jpeg() =>
    [
        0xFF, 0xD8,
        0xFF, 0xC0, 0x00, 0x0B, 0x08, 0x00, 0x01, 0x00, 0x01, 0x01, 0x01, 0x11, 0x00,
        0xFF, 0xDA, 0x00, 0x08, 0x01, 0x01, 0x00, 0x00, 0x3F, 0x00,
        0x12, 0x34,
        0xFF, 0xD9,
    ];

    /// <summary>ftyp, moov/trak/mdia/hdlr(vide), mdat.</summary>
    public static byte[] Mp4()
    {
        var handler = new byte[24];
        "vide"u8.CopyTo(handler.AsSpan(8));
        return
        [
            .. Box("ftyp", [.. "isom"u8, 0, 0, 2, 0]),
            .. Box("moov", Box("trak", Box("mdia", Box("hdlr", handler)))),
            .. Box("mdat", [1, 2, 3, 4]),
        ];
    }

    /// <summary>Two MPEG-1 Layer III frames, 128 kbit/s at 44.1 kHz: 417 bytes each.</summary>
    public static byte[] Mp3()
    {
        var frame = new byte[417];
        frame[0] = 0xFF; frame[1] = 0xFB; frame[2] = 0x90; frame[3] = 0x00;
        return [.. frame, .. frame];
    }

    public static byte[] Pdf() =>
        Encoding.ASCII.GetBytes($"%PDF-1.4\n% {PdfMarker}\n1 0 obj\n<<>>\nendobj\ntrailer\n<<>>\n%%EOF\n");

    private static void Chunk(Stream png, string tag, byte[] body)
    {
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(length, (uint)body.Length);
        png.Write(length);
        png.Write(Encoding.ASCII.GetBytes(tag));
        png.Write(body);
        png.Write([0, 0, 0, 0]); // CRC: not checked
    }

    private static byte[] Box(string type, byte[] body)
    {
        var box = new byte[8 + body.Length];
        BinaryPrimitives.WriteUInt32BigEndian(box, (uint)box.Length);
        Encoding.ASCII.GetBytes(type).CopyTo(box, 4);
        body.CopyTo(box, 8);
        return box;
    }
}

/// <summary>
/// <see cref="TelegramSender.SendMediaAsync"/> on its own, against the SDK's default client policy,
/// and <see cref="MediaDestinationClient"/>'s request shape (contract C2).
/// </summary>
public sealed class MediaSendPolicyTests
{
    private const string Token = "111111:synthetic-agent-bot-token";
    private const string RateLimited =
        "{\"ok\":false,\"error_code\":429,\"description\":\"Too Many Requests: retry after 0\",\"parameters\":{\"retry_after\":0}}";

    /// <summary>
    /// The control: the factory's default client does retry a 429 on its own. A media upload on the
    /// same client still makes one request, and leaves the client's policy for other sends as it was.
    /// </summary>
    [Fact]
    public async Task A_429_is_one_request_although_the_default_client_retries_other_requests()
    {
        await using var api = await MediaUploadEndpointTests.FakeBotApi.StartAsync();
        var client = new TelegramBotClient(new TelegramBotClientOptions(Token, api.Url));
        var sender = new TelegramSender(new ToolSendReceiptPublisher(null, NullLogger<ToolSendReceiptPublisher>.Instance));
        var calls = 0;
        api.Reply = r => r.Method == "getMe" && Interlocked.Increment(ref calls) > 1
            ? new MediaUploadEndpointTests.Accept()
            : new MediaUploadEndpointTests.Answer(429, RateLimited);

        var refused = await Assert.ThrowsAsync<ApiRequestException>(() => sender.SendMediaAsync(
            client, 123456789, "photo", "a.png", "image/png", Synthetic.Png(), caption: null, CancellationToken.None));
        Assert.Equal(429, refused.ErrorCode);
        Assert.Single(api.Requests);

        // The same client, for anything else: the SDK retried the 429 and succeeded on its second request.
        await client.SendRequest(new GetMeRequest());
        Assert.Equal(["sendPhoto", "getMe", "getMe"], api.Requests.Select(r => r.Method));
    }

    [Fact]
    public async Task Concurrent_uploads_on_one_client_each_end_on_their_own_answer()
    {
        await using var api = await MediaUploadEndpointTests.FakeBotApi.StartAsync();
        var client = new TelegramBotClient(new TelegramBotClientOptions(Token, api.Url));
        var sender = new TelegramSender(new ToolSendReceiptPublisher(null, NullLogger<ToolSendReceiptPublisher>.Instance));
        api.Reply = r => r.Fields["chat_id"] == "1"
            ? new MediaUploadEndpointTests.Answer(429, RateLimited)
            : new MediaUploadEndpointTests.Accept();

        var tasks = Enumerable.Range(1, 6).Select(chat => Catch(sender.SendMediaAsync(
            client, chat, "photo", "a.png", "image/png", Synthetic.Png(), null, CancellationToken.None))).ToArray();
        var results = await Task.WhenAll(tasks);

        Assert.IsType<ApiRequestException>(results[0]);
        Assert.All(results.Skip(1), r => Assert.Null(r));
        Assert.Equal(6, api.Requests.Count);

        static async Task<Exception?> Catch(Task task)
        {
            try { await task; return null; }
            catch (Exception e) { return e; }
        }
    }

    [Fact]
    public async Task The_destination_check_is_one_POST_with_the_service_token_and_follows_no_redirect()
    {
        await using var orchestrator = await MediaUploadEndpointTests.StubOrchestrator.StartAsync();
        await using var app = Build(orchestrator.Url);
        var client = app.Services.GetRequiredService<IMediaDestinationClient>();

        orchestrator.Reply = _ => MediaUploadEndpointTests.Allow;
        Assert.Equal(MediaDestinationVerdict.Allowed, await client.CheckAsync("example-agent", -1001234567890, CancellationToken.None));
        orchestrator.Reply = _ => MediaUploadEndpointTests.Deny;
        Assert.Equal(MediaDestinationVerdict.Denied, await client.CheckAsync("example-agent", 123456789, CancellationToken.None));
        orchestrator.Reply = _ => new MediaUploadEndpointTests.Redirect("/internal/telegram-media/elsewhere");
        Assert.Equal(MediaDestinationVerdict.Failed, await client.CheckAsync("example-agent", 123456789, CancellationToken.None));

        var requests = orchestrator.Requests.ToArray();
        Assert.Equal(3, requests.Length);
        Assert.All(requests, r =>
        {
            Assert.Equal("POST", r.Method);
            Assert.Equal("/internal/telegram-media/destination", r.PathAndQuery);
            Assert.Equal("application/json; charset=utf-8", r.ContentType);
            Assert.Equal(("service", "fleet-telegram"), MediaUploadEndpointTests.Subject(r.Authorization));
        });
        Assert.Equal("{\"agent\":\"example-agent\",\"chat_id\":-1001234567890}", requests[0].Body);
        Assert.Equal("{\"agent\":\"example-agent\",\"chat_id\":123456789}", requests[1].Body);
    }

    [Fact]
    public async Task The_destination_check_never_throws()
    {
        await using var app = Build(MediaUploadEndpointTests.ClosedPortUrl());
        var client = app.Services.GetRequiredService<IMediaDestinationClient>();
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        Assert.Equal(MediaDestinationVerdict.Failed, await client.CheckAsync("example-agent", 123456789, CancellationToken.None));
        Assert.Equal(MediaDestinationVerdict.Failed, await client.CheckAsync("example-agent", 123456789, cancelled.Token));
    }

    [Theory]
    [InlineData("ftp://fleet-orchestrator:3600")]
    [InlineData("http://user:secret@fleet-orchestrator:3600")]
    [InlineData("http://fleet-orchestrator:3600/?x=1")]
    [InlineData("not a url")]
    public void An_unusable_orchestrator_origin_stops_registration_without_echoing_it(string url)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(MediaUploadEndpointTests.Configuration(url)).Build();

        var error = Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddTelegramMedia(configuration));
        Assert.DoesNotContain("secret", error.Message);
        Assert.DoesNotContain("fleet-orchestrator", error.Message);
    }

    [Fact]
    public void The_default_orchestrator_origin_is_the_fleet_one()
    {
        var configuration = new ConfigurationBuilder().Build();

        Assert.Equal(new Uri("http://fleet-orchestrator:3600/internal/telegram-media/destination"),
            MediaDestinationClient.DestinationUrl(configuration));
    }

    private static WebApplication Build(string orchestratorUrl)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ApplicationName = "Fleet.Telegram",
            EnvironmentName = Environments.Production,
        });
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection(MediaUploadEndpointTests.Configuration(orchestratorUrl));
        builder.Logging.ClearProviders();
        builder.Services.AddAgentIdentity(builder.Configuration);
        builder.Services.AddTelegramMedia(builder.Configuration);
        return builder.Build();
    }
}
