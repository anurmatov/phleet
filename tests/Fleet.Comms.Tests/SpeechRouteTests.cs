using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Fleet.Comms.Routes;

namespace Fleet.Comms.Tests;

/// <summary>#827: dictation and reply playback through the speech services, opt-in per service.</summary>
public sealed class SpeechRouteTests
{
    private const string Whisper = "http://whisper.invalid:8080";
    private const string Kokoro = "http://kokoro.invalid:8880";

    private sealed class Upstream : HttpMessageHandler
    {
        public List<(string Url, string? ContentType, byte[] Body)> Requests { get; } = [];
        public Func<HttpRequestMessage, HttpResponseMessage> Respond { get; set; } = _ => new(HttpStatusCode.OK);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(ct);
            Requests.Add((request.RequestUri!.ToString(), request.Content?.Headers.ContentType?.MediaType, body));
            return Respond(request);
        }
    }

    private static async Task<(NorthTestHost Host, Upstream Upstream, string Token)> StartAsync(bool speech = true, string? model = null)
    {
        var upstream = new Upstream();
        var settings = speech ? new Dictionary<string, string?>
        {
            ["Comms:WhisperServiceUrl"] = Whisper,
            ["Comms:KokoroServiceUrl"] = Kokoro,
        } : null;
        if (settings is not null && model is not null) settings["Comms:KokoroModel"] = model;
        var host = await NorthTestHost.StartAsync(
            conversations: new FakeConversationStore(),
            settings: settings,
            speech: new SpeechClient(new HttpClient(upstream)));
        var (_, _, token) = await host.EnrolledDeviceAsync();
        return (host, upstream, token);
    }

    private static HttpRequestMessage Transcribe(string? token, byte[]? audio, string field = "audio")
    {
        var form = new MultipartFormDataContent();
        if (audio is not null)
        {
            var part = new ByteArrayContent(audio);
            part.Headers.ContentType = new MediaTypeHeaderValue("audio/webm");
            form.Add(part, field, "speech.webm");
        }
        var request = new HttpRequestMessage(HttpMethod.Post, "/v1/speech/transcribe") { Content = form };
        if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return request;
    }

    private static HttpRequestMessage Synthesize(string? token, object body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/v1/speech/synthesize") { Content = JsonContent.Create(body) };
        if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return request;
    }

    private static async Task<JsonElement> SpeechFlags(NorthTestHost host, string token)
    {
        using var response = await host.SessionAsync(token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("speech").Clone();
    }

    [Fact]
    public async Task Without_speech_services_both_routes_are_not_found_and_the_session_says_so()
    {
        var (host, upstream, token) = await StartAsync(speech: false);
        await using var _ = host;

        Assert.Equal(HttpStatusCode.NotFound, (await host.Client.SendAsync(Transcribe(token, [1, 2, 3]))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await host.Client.SendAsync(Synthesize(token, new { text = "hi" }))).StatusCode);
        var flags = await SpeechFlags(host, token);
        Assert.False(flags.GetProperty("stt").GetBoolean());
        Assert.False(flags.GetProperty("tts").GetBoolean());
        Assert.Empty(upstream.Requests);
    }

    [Fact]
    public async Task With_speech_services_the_session_offers_both_and_an_anonymous_caller_is_refused()
    {
        var (host, upstream, token) = await StartAsync();
        await using var _ = host;

        var flags = await SpeechFlags(host, token);
        Assert.True(flags.GetProperty("stt").GetBoolean());
        Assert.True(flags.GetProperty("tts").GetBoolean());
        Assert.Equal(HttpStatusCode.Unauthorized, (await host.Client.SendAsync(Transcribe(null, [1, 2, 3]))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await host.Client.SendAsync(Synthesize(null, new { text = "hi" }))).StatusCode);
        Assert.Empty(upstream.Requests);
    }

    [Fact]
    public async Task A_recording_is_forwarded_as_audio_and_its_transcript_returned()
    {
        var (host, upstream, token) = await StartAsync();
        await using var _ = host;
        upstream.Respond = _ => new(HttpStatusCode.OK) { Content = new StringContent("""{"text":" hello there "}""", Encoding.UTF8, "application/json") };

        using var response = await host.Client.SendAsync(Transcribe(token, "RIFF-audio"u8.ToArray()));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("hello there", JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("text").GetString());
        var (url, type, body) = Assert.Single(upstream.Requests);
        Assert.Equal($"{Whisper}/transcribe", url);
        Assert.Equal("multipart/form-data", type);
        var form = Encoding.UTF8.GetString(body);
        Assert.Contains("name=audio", form);
        Assert.Contains("RIFF-audio", form);
    }

    [Theory]
    [InlineData("none")]
    [InlineData("empty")]
    [InlineData("other-field")]
    public async Task A_transcription_without_audio_is_a_bad_request(string shape)
    {
        var (host, upstream, token) = await StartAsync();
        await using var _ = host;
        var request = shape switch
        {
            "none" => Transcribe(token, null),
            "empty" => Transcribe(token, []),
            _ => Transcribe(token, [1, 2, 3], field: "file"),
        };

        Assert.Equal(HttpStatusCode.BadRequest, (await host.Client.SendAsync(request)).StatusCode);
        Assert.Empty(upstream.Requests);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(1024 * 1024)]
    public async Task A_recording_over_8_MiB_is_too_large(int over)
    {
        var (host, upstream, token) = await StartAsync();
        await using var _ = host;

        using var response = await host.Client.SendAsync(Transcribe(token, new byte[SpeechEndpoints.MaxAudioBytes + over]));

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.Empty(upstream.Requests);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_upstream_failure_is_a_bad_gateway_that_names_no_upstream(bool transcribe)
    {
        var (host, upstream, token) = await StartAsync();
        await using var _ = host;
        upstream.Respond = _ => new(HttpStatusCode.InternalServerError) { Content = new StringContent("stack trace at whisper.invalid") };

        using var response = await host.Client.SendAsync(transcribe ? Transcribe(token, [1, 2, 3]) : Synthesize(token, new { text = "hi" }));

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain(".invalid", body);
        Assert.DoesNotContain("stack trace", body);
    }

    [Theory]
    [InlineData(null, "kokoro")]
    [InlineData("sample-tts", "sample-tts")]
    [InlineData(" \t", "kokoro")]
    public async Task A_reply_is_read_as_mp3_using_the_configured_model_and_voice_without_markdown(string? model, string expected)
    {
        var (host, upstream, token) = await StartAsync(model: model);
        await using var _ = host;
        upstream.Respond = _ => new(HttpStatusCode.OK) { Content = Audio([0x49, 0x44, 0x33, 0x04], "audio/mpeg") };

        using var response = await host.Client.SendAsync(Synthesize(token, new { text = "## Done\n**Merged** [the PR](https://example.invalid/1).\n```\ncode\n```" }));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("audio/mpeg", response.Content.Headers.ContentType?.MediaType);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.Equal([0x49, 0x44, 0x33, 0x04], await response.Content.ReadAsByteArrayAsync());
        var (url, _, body) = Assert.Single(upstream.Requests);
        Assert.Equal($"{Kokoro}/v1/audio/speech", url);
        var sent = JsonDocument.Parse(body).RootElement;
        Assert.Equal((expected, "af_heart", "mp3"),
            (sent.GetProperty("model").GetString(), sent.GetProperty("voice").GetString(), sent.GetProperty("response_format").GetString()));
        Assert.Equal("Done Merged the PR.", sent.GetProperty("input").GetString());
    }

    private static ByteArrayContent Audio(byte[] bytes, string? type)
    {
        var content = new ByteArrayContent(bytes);
        if (type is not null) content.Headers.ContentType = new MediaTypeHeaderValue(type);
        return content;
    }

    [Theory]
    [InlineData("application/json", """{"detail":"voice not found"}""")]
    [InlineData("text/html", "<html>error</html>")]
    public async Task A_success_that_is_not_audio_is_a_bad_gateway_not_audio(string type, string body)
    {
        var (host, upstream, token) = await StartAsync();
        await using var _ = host;
        upstream.Respond = _ => new(HttpStatusCode.OK) { Content = Audio(Encoding.UTF8.GetBytes(body), type) };

        using var response = await host.Client.SendAsync(Synthesize(token, new { text = "hi" }));

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.NotEqual("audio/mpeg", response.Content.Headers.ContentType?.MediaType);
        Assert.DoesNotContain("voice not found", await response.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("audio/mpeg")]
    [InlineData("application/octet-stream")]
    [InlineData(null)]
    public async Task Audio_or_an_unlabelled_body_is_passed_on_as_mp3(string? type)
    {
        var (host, upstream, token) = await StartAsync();
        await using var _ = host;
        upstream.Respond = _ => new(HttpStatusCode.OK) { Content = Audio([0x49, 0x44, 0x33], type) };

        using var response = await host.Client.SendAsync(Synthesize(token, new { text = "hi" }));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("audio/mpeg", response.Content.Headers.ContentType?.MediaType);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("```\nonly code\n```")]
    public async Task Nothing_to_say_is_a_bad_request(string text)
    {
        var (host, upstream, token) = await StartAsync();
        await using var _ = host;

        Assert.Equal(HttpStatusCode.BadRequest, (await host.Client.SendAsync(Synthesize(token, new { text }))).StatusCode);
        Assert.Empty(upstream.Requests);
    }

    [Fact]
    public async Task Text_over_2000_characters_is_a_bad_request()
    {
        var (host, upstream, token) = await StartAsync();
        await using var _ = host;

        var tooLong = new string('a', SpeechEndpoints.MaxTextLength + 1);
        Assert.Equal(HttpStatusCode.BadRequest, (await host.Client.SendAsync(Synthesize(token, new { text = tooLong }))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await host.Client.SendAsync(Synthesize(token, new { }))).StatusCode);
        Assert.Empty(upstream.Requests);
    }

    [Theory]
    [InlineData("Use `npm test` and *then* _ship_.", "Use npm test and then ship.")]
    [InlineData("> quoted\n- one\n2. two", "quoted one two")]
    [InlineData("See ![chart](x.png) and snake_case_name.", "See chart and snake_case_name.")]
    public void Markdown_becomes_speakable_text(string markdown, string spoken) =>
        Assert.Equal(spoken, SpeechEndpoints.Speakable(markdown));
}
