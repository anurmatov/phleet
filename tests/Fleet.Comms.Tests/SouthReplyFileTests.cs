using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using Fleet.Comms.Configuration;
using Fleet.Contracts;
using Fleet.Conversations;
using Fleet.Conversations.Contracts;
using Fleet.Protocol;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Fleet.Comms.Tests;

/// <summary>
/// The agent's reply-file upload on the south listener (#847): who may send one, what is checked
/// before a row exists, and what is recorded.
/// </summary>
public sealed class SouthReplyFileTests : IDisposable
{
    private const string Key = "south-file-test-key-0123456789abcdef0123456789abcdef";
    private const string NewId = "01JREPLYFILE00000000000001";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "fleet-south-reply-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private static readonly byte[] Mp4 =
        [0, 0, 0, 0x18, .. "ftypisom"u8, 0, 0, 2, 0, .. "isommp41"u8, 0, 0, 0, 8, .. "mdat"u8];

    private async Task<(WebApplication App, HttpClient Client)> StartAsync(FakeConversationStore store)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseSetting(WebHostDefaults.ServerUrlsKey, string.Empty);
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();

        var app = CommsApp.BuildSouthApp(builder, store, new CommsOptions
        {
            ConversationConnectionString = "configured",
            Journal = new() { TokenKeys = Key },
        }, attachments: new AttachmentStore(_root, NullLogger.Instance));

        await app.StartAsync();
        return (app, app.GetTestClient());
    }

    private static FakeConversationStore Store() => new()
    {
        NextReserve = new ReserveAttachmentResult { Outcome = ReserveOutcome.Reserved, AttachmentId = NewId },
    };

    private static HttpRequestMessage Put(
        string agent, string conversationId, byte[] bytes, string? sha256 = null, string? fileName = "clip.mp4")
    {
        var request = new HttpRequestMessage(
            HttpMethod.Put,
            $"/conversations/{conversationId}/attachments" + (fileName is null ? "" : $"?fileName={Uri.EscapeDataString(fileName)}"))
        {
            Content = new ByteArrayContent(bytes),
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        request.Headers.TryAddWithoutValidation(
            "Authorization",
            "Bearer " + JournalTokens.Mint(JournalTokens.ParseKeys(Key)[0], Fleet.Shared.SignIn.AgentTokenPurpose, agent));
        request.Headers.TryAddWithoutValidation(
            AttachmentFiles.ContentSha256Header, sha256 ?? Convert.ToHexStringLower(SHA256.HashData(bytes)));
        return request;
    }

    private string PathFor(string id) => Path.Combine(_root, id[..2], id[2..4], id);

    /// <summary>
    /// AC1/AC4: verified, typed from its bytes, reserved as an agent row, written and sealed. The
    /// kind is what the file is; the name is a label.
    /// </summary>
    [Fact]
    public async Task AnAgentsReplyFile_IsVerifiedTypedStoredAndSealed()
    {
        var store = Store();
        var (app, client) = await StartAsync(store);
        await using var _ = app;

        var response = await client.SendAsync(Put(store.AgentName, store.ConversationId, Mp4));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(NewId, body.GetProperty("attachmentId").GetString());
        Assert.Equal("video/mp4", body.GetProperty("contentType").GetString());
        Assert.Equal(Mp4.Length, body.GetProperty("byteSize").GetInt64());

        var reserved = Assert.Single(store.AgentReservations);
        Assert.Equal(AttachmentKind.Video, reserved.Kind);
        Assert.Equal("video/mp4", reserved.ContentType);
        Assert.Equal("clip.mp4", reserved.FileName);
        Assert.Empty(store.Reservations);

        Assert.Equal(AttachmentState.Sealed, store.Attachments[NewId].State);
        Assert.Equal(Mp4, await File.ReadAllBytesAsync(PathFor(NewId)));
    }

    [Theory]
    [InlineData("GIF87a")]
    [InlineData("GIF89a")]
    public async Task AnAgentsGifReply_SniffsAsAnimatedImage_RegardlessOfMarkerKind(string magic)
    {
        var store = Store();
        var (app, client) = await StartAsync(store);
        await using var _ = app;

        byte[] gif = [.. System.Text.Encoding.ASCII.GetBytes(magic), 0x04, 0x00, 0x04, 0x00, 0x80, 0x00, 0x00, 0x3B];
        var response = await client.SendAsync(Put(store.AgentName, store.ConversationId, gif, fileName: "wave.gif"));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("image/gif", body.GetProperty("contentType").GetString());
        Assert.Equal(AttachmentKind.Image, Assert.Single(store.AgentReservations).Kind);
        Assert.Equal(gif, await File.ReadAllBytesAsync(PathFor(NewId)));
    }

    [Fact]
    public async Task AnAgentsHtmlNamedAsGif_IsNeverTypedAsGifOrHtml()
    {
        var store = Store();
        var (app, client) = await StartAsync(store);
        await using var _ = app;

        var html = "<html>not a gif</html>"u8.ToArray();
        var response = await client.SendAsync(Put(store.AgentName, store.ConversationId, html, fileName: "fake.gif"));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(AttachmentFiles.GenericContentType, body.GetProperty("contentType").GetString());
        Assert.NotEqual(AttachmentKind.Image, Assert.Single(store.AgentReservations).Kind);
    }

    /// <summary>AC4: another agent's conversation, or none, is the same not-found, and nothing is reserved.</summary>
    [Theory]
    [InlineData("another-agent", null)]
    [InlineData(null, "01JNOSUCHCONVERSATION00001")]
    public async Task AnotherAgentsConversation_IsNotFound(string? agent, string? conversationId)
    {
        var store = Store();
        var (app, client) = await StartAsync(store);
        await using var _ = app;

        var response = await client.SendAsync(Put(agent ?? store.AgentName, conversationId ?? store.ConversationId, Mp4));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Empty(store.AgentReservations);
    }

    /// <summary>AC4: over the 8 MiB per-file cap is 413 before any row exists.</summary>
    [Fact]
    public async Task OverTheFileCap_IsTooLarge()
    {
        var store = Store();
        var (app, client) = await StartAsync(store);
        await using var _ = app;

        var bytes = new byte[ProtocolLimits.MaxAttachmentBytes + 1];
        var response = await client.SendAsync(Put(store.AgentName, store.ConversationId, bytes));

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.Empty(store.AgentReservations);
    }

    /// <summary>AC4: bytes that do not hash to the declared digest are refused as a client's are.</summary>
    [Fact]
    public async Task ADigestMismatch_IsRefusedAndNothingIsStored()
    {
        var store = Store();
        var (app, client) = await StartAsync(store);
        await using var _ = app;

        var response = await client.SendAsync(Put(store.AgentName, store.ConversationId, Mp4, sha256: new string('0', 64)));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Empty(store.AgentReservations);
        Assert.False(File.Exists(PathFor(NewId)));
    }

    /// <summary>A missing or malformed digest is not a digest.</summary>
    [Fact]
    public async Task AMalformedDigest_IsABadRequest()
    {
        var store = Store();
        var (app, client) = await StartAsync(store);
        await using var _ = app;

        var response = await client.SendAsync(Put(store.AgentName, store.ConversationId, Mp4, sha256: "NOT-HEX"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(store.AgentReservations);
    }

    /// <summary>AC4: both quotas are the store's, under its lock; either refusal is 409 and nothing is written.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AQuotaRefusal_IsAConflictAndNothingIsWritten(bool deploymentCap)
    {
        var store = Store();
        store.NextReserve = new ReserveAttachmentResult { Outcome = ReserveOutcome.QuotaExceeded, DeploymentCap = deploymentCap };
        var (app, client) = await StartAsync(store);
        await using var _ = app;

        var response = await client.SendAsync(Put(store.AgentName, store.ConversationId, Mp4));

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Single(store.AgentReservations);
        Assert.Empty(store.Seals);
        Assert.False(Directory.Exists(_root) && Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories).Any());
    }

    /// <summary>AC6: an image over the 50 MP bound is refused before a row exists, from its prefix or its JPEG frame.</summary>
    [Theory]
    [InlineData("png")]
    [InlineData("jpeg")]
    public async Task AnImageOverThePixelBound_IsRefusedAndNeverSealed(string format)
    {
        var store = Store();
        var (app, client) = await StartAsync(store);
        await using var _ = app;

        var bytes = format == "png" ? Png(10_000, 5_001) : Jpeg(10_000, 5_001);
        var response = await client.SendAsync(Put(store.AgentName, store.ConversationId, bytes, fileName: "big." + format));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Empty(store.AgentReservations);
        Assert.Empty(store.Seals);
    }

    /// <summary>HTML is never recorded as anything but the generic type, whatever its name says.</summary>
    [Fact]
    public async Task Markup_IsStoredAsTheGenericType()
    {
        var store = Store();
        var (app, client) = await StartAsync(store);
        await using var _ = app;

        var response = await client.SendAsync(Put(store.AgentName, store.ConversationId, "<html><script>x</script>"u8.ToArray(), fileName: "page.html"));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var reserved = Assert.Single(store.AgentReservations);
        Assert.Equal(AttachmentFiles.GenericContentType, reserved.ContentType);
        Assert.Equal(AttachmentKind.Other, reserved.Kind);
    }

    private static byte[] Png(uint width, uint height)
    {
        var bytes = new byte[33];
        ReadOnlySpan<byte> signature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        signature.CopyTo(bytes);
        bytes[11] = 13;
        "IHDR"u8.CopyTo(bytes.AsSpan(12));
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(16, 4), width);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(20, 4), height);
        return bytes;
    }

    /// <summary>A JPEG whose frame header is past the 64-byte prefix, so the bound needs the whole file.</summary>
    private static byte[] Jpeg(int width, int height)
    {
        var bytes = new List<byte> { 0xFF, 0xD8, 0xFF, 0xE1, 0x01, 0x02 };
        bytes.AddRange(new byte[0x100]);
        bytes.AddRange([0xFF, 0xC0, 0x00, 0x0B, 0x08,
            (byte)(height >> 8), (byte)(height & 0xFF), (byte)(width >> 8), (byte)(width & 0xFF), 0x01, 0x00]);
        return bytes.ToArray();
    }
}
