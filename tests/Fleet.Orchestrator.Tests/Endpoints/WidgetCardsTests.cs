using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Fleet.Contracts;
using Fleet.Orchestrator.Data;
using Fleet.Orchestrator.Endpoints;
using Fleet.Orchestrator.Services;
using Fleet.Orchestrator.Tests.Auth;
using Fleet.Orchestrator.Tools;
using Fleet.Shared;
using Fleet.Shared.Mcp;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Server;

namespace Fleet.Orchestrator.Tests.Endpoints;

public sealed class WidgetCardsTests : IAsyncLifetime
{
    private const string Path = "/api/widgets";
    private SignInHost _host = null!;
    private WidgetCards Cards => _host.Services.GetRequiredService<WidgetCards>();
    private ProviderQuotaStore Quotas => _host.Services.GetRequiredService<AgentRegistry>().Quotas;

    public async Task InitializeAsync() =>
        _host = await SignInHost.StartAsync(durable: true,
            configure: b => b.Services.AddSingleton<WidgetCards>(), map: app => app.MapWidgetEndpoints());

    public async Task DisposeAsync() => await _host.DisposeAsync();

    [Fact]
    public async Task RestUsesControlAuthAndIgnoresSpoofedMetadata()
    {
        using var http = _host.Client();
        using var anonymous = await http.SendAsync(SignInHost.Request(HttpMethod.Get, Path));
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        using var denied = await http.SendAsync(SignInHost.Request(HttpMethod.Put, Path + "/sample",
            body: new { title = "Sample", layout = "metric", payload = new { } }));
        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);

        var body = new
        {
            title = "Sample", layout = "metric", payload = new { value = "24", rows = new[] { new { label = "Today" } } },
            createdByAgent = "fake-agent", readOnly = true, id = "different",
        };
        using var put = await Send(http, HttpMethod.Put, "/sample", body);
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        var created = (await put.Content.ReadFromJsonAsync<WidgetCard>())!;
        Assert.Equal("sample", created.Id);
        Assert.Equal("operator", created.CreatedByAgent);
        Assert.False(created.ReadOnly);
        Assert.Equal("blue", created.Accent);
        Assert.Equal("neutral", Assert.Single(created.Payload.Rows!).Tone);

        using var get = await Send(http, HttpMethod.Get, "/sample");
        Assert.Equal("24", (await get.Content.ReadFromJsonAsync<WidgetCard>())!.Payload.Value);
        using var listed = await Send(http, HttpMethod.Get, "");
        Assert.Equal(["provider-quotas", "sample"], (await listed.Content.ReadFromJsonAsync<WidgetCardsResponse>())!.Widgets.Select(w => w.Id));
        using var reservedPut = await Send(http, HttpMethod.Put, "/provider-quotas", body);
        using var reservedDelete = await Send(http, HttpMethod.Delete, "/provider-quotas");
        Assert.Equal(HttpStatusCode.Conflict, reservedPut.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, reservedDelete.StatusCode);
        using var deleted = await Send(http, HttpMethod.Delete, "/sample");
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        using var missing = await Send(http, HttpMethod.Get, "/sample");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Fact]
    public async Task McpUsesVerifiedAgentAndSharesRestStorage()
    {
        Assert.Contains("widget_agent_required", await Tools(null).UpsertAsync("build", "Build", "metric", "{}"));
        var agent = Tools("agent1");
        var write = await agent.UpsertAsync("build", "Build", "progress", """{"progress":0.5}""");
        Assert.Equal("agent1", JsonSerializer.Deserialize<WidgetCard>(write, WidgetCards.Json)!.CreatedByAgent);
        Assert.Contains("widget_payload_invalid", await agent.UpsertAsync("invalid", "Build", "list", "["));
        Assert.Contains("widget_read_only", await agent.DeleteAsync("provider-quotas"));
        Assert.Contains("widget_read_only", await agent.UpsertAsync("provider-quotas", "Build", "metric", "{}"));

        using var http = _host.Client();
        using var get = await Send(http, HttpMethod.Get, "/build");
        Assert.Equal(0.5, (await get.Content.ReadFromJsonAsync<WidgetCard>())!.Payload.Progress);
        using var update = await Send(http, HttpMethod.Put, "/build", new { title = "Updated", layout = "list", payload = new { } });
        Assert.Equal("agent1", (await update.Content.ReadFromJsonAsync<WidgetCard>())!.CreatedByAgent);
        Assert.Contains("Updated", await agent.ListAsync());
        Assert.Contains("true", await agent.DeleteAsync("build"));
        using var missing = await Send(http, HttpMethod.Get, "/build");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Theory]
    [InlineData("bad_", "Valid", "list", "{}", null, null, null)]
    [InlineData("-bad", "Valid", "list", "{}", null, null, null)]
    [InlineData("bad-", "Valid", "list", "{}", null, null, null)]
    [InlineData("bad\n", "Valid", "list", "{}", null, null, null)]
    [InlineData("good", " ", "list", "{}", null, null, null)]
    [InlineData("good", "Valid", "pie", "{}", null, null, null)]
    [InlineData("good", "Valid", "list", "{}", "pink", null, null)]
    [InlineData("good", "Valid", "list", "{}", "blue", "bad icon", null)]
    [InlineData("good", "Valid", "list", "{\"progress\":1.01}", null, null, null)]
    [InlineData("good", "Valid", "list", "{\"progress\":\"0.5\"}", null, null, null)]
    [InlineData("good", "Valid", "list", "{\"rows\":[{\"label\":\"row\",\"progress\":-1}]}", null, null, null)]
    [InlineData("good", "Valid", "list", "{\"rows\":[{\"label\":\"row\",\"tone\":\"pink\"}]}", null, null, null)]
    [InlineData("good", "Valid", "list", "{\"rows\":[{}]}", null, null, null)]
    public async Task InvalidCardsAreRefused(string id, string title, string layout, string payload,
        string? accent, string? icon, string? subtitle)
    {
        var result = await Cards.UpsertAsync(id, new(title, layout, Parse(payload), subtitle, accent, icon), "agent1", default);
        Assert.Equal(400, result.Status);
    }

    [Fact]
    public async Task EnforcesLengthsRowsAndSerializedPayloadSize()
    {
        var basic = new WidgetWrite("Valid", "list", Parse("{}"));
        Assert.Equal(400, (await Cards.UpsertAsync(new string('a', 65), basic, "agent1", default)).Status);
        foreach (var invalid in new[]
        {
            basic with { Title = new string('a', 61) },
            basic with { Subtitle = new string('a', 81) },
            basic with { Icon = new string('a', 41) },
            basic with { Payload = JsonSerializer.SerializeToElement(new { value = new string('a', 33) }) },
            basic with { Payload = JsonSerializer.SerializeToElement(new { delta = new string('a', 41) }) },
            basic with { Payload = JsonSerializer.SerializeToElement(new { rows = Enumerable.Repeat(new { label = "row" }, 7) }) },
            basic with { Payload = JsonSerializer.SerializeToElement(new { rows = new[] { new { label = new string('a', 41) } } }) },
        })
            Assert.Equal(400, (await Cards.UpsertAsync("valid", invalid, "agent1", default)).Status);

        var large = basic with { Payload = JsonSerializer.SerializeToElement(new { extra = new string('a', 4096) }) };
        Assert.Equal("widget_payload_too_large", (await Cards.UpsertAsync("valid", large, "agent1", default)).Error);
        Assert.Single((await Cards.ListAsync(default)).Widgets);
    }

    [Fact]
    public async Task CapacityIsSharedAndUpdatesStillWorkAtCapacity()
    {
        var body = new WidgetWrite("Build", "metric", Parse("{}"));
        for (var i = 0; i < 49; i++)
            Assert.Equal(200, (await Cards.UpsertAsync($"card-{i}", body, "agent1", default)).Status);
        var results = await Task.WhenAll(
            Cards.UpsertAsync("last-a", body, "agent1", default), Cards.UpsertAsync("last-b", body, "agent2", default));
        Assert.Equal([200, 409], results.Select(r => r.Status).Order().ToArray());
        Assert.Equal(51, (await Cards.ListAsync(default)).Widgets.Count); // the built-in is not stored
        Assert.Equal(200, (await Cards.UpsertAsync("card-0", body with { Title = "Updated" }, "agent2", default)).Status);
    }

    [Fact]
    public async Task BuiltInIsLiveOrderedCappedAndShowsUnknownOrLimitedHonestly()
    {
        using var http = _host.Client();
        using var noData = await Send(http, HttpMethod.Get, "/provider-quotas");
        var empty = (await noData.Content.ReadFromJsonAsync<WidgetCard>())!;
        Assert.True(empty.ReadOnly);
        Assert.Equal("system", empty.CreatedByAgent);
        Assert.Equal(new WidgetRow("Waiting for heartbeats"), Assert.Single(empty.Payload.Rows!));

        var now = _host.Time.GetUtcNow();
        Quotas.Record(new("gemini", "limited", null, [], now));
        Quotas.Record(new("codex", "ok", null, [new("seven_day", 85, null)], now));
        Quotas.Record(new("claude", "ok", null, [
            new("five_hour", 27, now.AddHours(1)), new("seven_day", 61, null), new("seven_day_opus", 86, null),
            new("seven_day_sonnet", null, null), new("secondary", 10, null), new("primary", 97, null)], now));
        using var response = await Send(http, HttpMethod.Get, "");
        var list = (await response.Content.ReadFromJsonAsync<WidgetCardsResponse>())!;
        var card = Assert.Single(list.Widgets);
        Assert.Equal("3 providers", card.Subtitle);
        Assert.Equal(now, card.UpdatedAt);
        Assert.Collection(card.Payload.Rows!,
            r => Assert.Equal(new WidgetRow("Claude 5h", "73% left · 1h", 0.73, "good"), r),
            r => Assert.Equal("warn", r.Tone),
            r => Assert.Equal("bad", r.Tone),
            r => Assert.Equal("neutral", r.Tone),
            r => Assert.Equal(new WidgetRow("Codex 7d", "15% left", 0.15, "warn"), r),
            r => Assert.Equal(new WidgetRow("Gemini", "limited", null, "bad"), r));
    }

    /// <summary>The payload as it was stored and served before #992: no new key, nothing reordered.</summary>
    [Theory]
    [InlineData("metric", """{"value":"24","delta":"3 more"}""",
        """{"value":"24","delta":"3 more","progress":null,"rows":null}""")]
    [InlineData("progress", """{"value":"40%","progress":0.4}""",
        """{"value":"40%","delta":null,"progress":0.4,"rows":null}""")]
    [InlineData("list", """{"rows":[{"label":"api","value":"up","tone":"good"},{"label":"db","progress":0.1}]}""",
        """{"value":null,"delta":null,"progress":null,"rows":[{"label":"api","value":"up","progress":null,"tone":"good"},{"label":"db","value":null,"progress":0.1,"tone":"neutral"}]}""")]
    public async Task ACardWithoutTheNewFieldsIsStoredAndServedAsBefore(string layout, string sent, string kept)
    {
        Assert.Equal(200, (await Cards.UpsertAsync("sample", new("Sample", layout, Parse(sent)), "agent1", default)).Status);

        await using var scope = _host.Services.CreateAsyncScope();
        var row = await scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>().WidgetCards.AsNoTracking().SingleAsync();
        Assert.Equal(kept, row.PayloadJson);
        using var http = _host.Client();
        using var get = await Send(http, HttpMethod.Get, "/sample");
        Assert.Contains($"\"payload\":{kept},\"pinnedOnDashboard\"", await get.Content.ReadAsStringAsync());
        using var quotas = await Send(http, HttpMethod.Get, "/provider-quotas");
        Assert.Contains("""
            "payload":{"value":null,"delta":null,"progress":null,"rows":[{"label":"Waiting for heartbeats","value":null,"progress":null,"tone":"neutral"}]},"pinnedOnDashboard"
            """, await quotas.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("metric", """{"value":"412 GB","sparkline":[380,391.5,-4,412],"sparklineTone":"good"}""")]
    [InlineData("list", """{"value":"412 GB","segments":[{"label":"Media","value":260,"accent":"purple"},{"label":"Apps","value":0.5}]}""")]
    [InlineData("grid", """{"rows":[{"label":"api","value":"up","progress":0.9,"tone":"good"}]}""")]
    [InlineData("table", """{"value":"1 service","table":{"columns":[{"label":"","align":"left"},{"label":"p95","align":"right"}],"rows":[{"cells":["api","120 ms"],"tone":"warn"}]}}""")]
    public async Task EachPrimitiveRoundTripsOverRestAndTheTool(string layout, string payload)
    {
        using var http = _host.Client();
        using var put = await Send(http, HttpMethod.Put, "/rest", new { title = "Card", layout, payload = Parse(payload) });
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        using var get = await Send(http, HttpMethod.Get, "/rest");
        AssertHolds(await get.Content.ReadAsStringAsync());
        AssertHolds(await Tools("agent1").UpsertAsync("tool", "Card", layout, payload));

        void AssertHolds(string card)
        {
            var served = JsonNode.Parse(card)!;
            Assert.Equal(layout, (string?)served["layout"]);
            foreach (var (name, sent) in JsonNode.Parse(payload)!.AsObject())
                Assert.True(JsonNode.DeepEquals(sent, served["payload"]![name]), $"{name}: {served["payload"]![name]}");
        }
    }

    [Fact]
    public async Task ATableFillsInItsAlignmentAndTone()
    {
        var card = (await Cards.UpsertAsync("table", new("Table", "table", Parse(
            """{"value":"1","table":{"columns":[{"label":"Name"}],"rows":[{"cells":[""]}]}}""")), "agent1", default)).Card!;
        Assert.Equal("left", Assert.Single(card.Payload.Table!.Columns).Align);
        Assert.Equal("neutral", Assert.Single(card.Payload.Table.Rows).Tone);
    }

    [Fact]
    public async Task TheNewFieldsAreBoundedOnBothSides()
    {
        const string sparkline = "widget_sparkline_invalid", segments = "widget_segments_invalid", table = "widget_table_invalid",
            payload = "widget_payload_invalid", fallback = "widget_fallback_required";
        string Points(int count) => $$"""{"value":"1","sparkline":[{{Many(count, "1")}}]}""";
        string Segments(int count) => $$"""{"value":"1","segments":[{{Many(count, """{"label":"a","value":1}""")}}]}""";
        string Segment(string fields) => $$"""{"value":"1","segments":[{{{fields}}}]}""";
        string Table(int columns, int rows, string cell = "a", int? cells = null, string column = "", string row = "") => $$$"""
            {"value":"1","table":{"columns":[{{{Many(columns, $$"""{"label":"{{cell}}"{{column}}}""")}}}],
             "rows":[{{{Many(rows, $$"""{"cells":[{{Many(cells ?? columns, $"\"{cell}\"")}}]{{row}}}""")}}}]}}
            """;

        foreach (var (error, layout, body) in new (string?, string, string)[]
        {
            (sparkline, "metric", Points(0)), (sparkline, "metric", Points(1)), (null, "metric", Points(2)),
            (null, "metric", Points(40)), (sparkline, "metric", Points(41)),
            (null, "metric", """{"value":"1","sparkline":[1e15,-1e15]}"""),
            (sparkline, "metric", """{"value":"1","sparkline":[1,1e16]}"""),
            (sparkline, "metric", """{"value":"1","sparkline":[1,-1e16]}"""),
            (sparkline, "metric", """{"value":"1","sparkline":[1,1e999]}"""),
            (payload, "metric", """{"value":"1","sparkline":[1,null]}"""),
            (payload, "metric", """{"value":"1","sparkline":[1,"2"]}"""),
            (sparkline, "metric", """{"value":"1","sparkline":[1,2],"sparklineTone":"purple"}"""),
            (sparkline, "metric", """{"value":"1","sparklineTone":"good"}"""),

            (segments, "list", Segments(0)), (null, "list", Segments(1)), (null, "list", Segments(8)), (segments, "list", Segments(9)),
            (null, "list", Segment($"\"label\":\"{new string('a', 40)}\",\"value\":1e15,\"accent\":\"neutral\"")),
            (segments, "list", Segment($"\"label\":\"{new string('a', 41)}\",\"value\":1")),
            (segments, "list", Segment("\"label\":\" \",\"value\":1")), (segments, "list", Segment("\"value\":1")),
            (segments, "list", Segment("\"label\":\"a\"")), (segments, "list", Segment("\"label\":\"a\",\"value\":0")),
            (segments, "list", Segment("\"label\":\"a\",\"value\":-1")), (segments, "list", Segment("\"label\":\"a\",\"value\":1e16")),
            (segments, "list", Segment("\"label\":\"a\",\"value\":1e999")),
            (segments, "list", Segment("\"label\":\"a\",\"value\":1,\"accent\":\"pink\"")),
            (segments, "list", """{"value":"1","segments":[null]}"""),

            (table, "table", Table(0, 1)), (null, "table", Table(1, 1)), (null, "table", Table(4, 6)), (table, "table", Table(5, 1)),
            (table, "table", Table(1, 0)), (table, "table", Table(1, 7)),
            (null, "table", Table(4, 6, new string('a', 24))),
            (table, "table", """{"value":"1","table":{"columns":[{"label":"aaaaaaaaaaaaaaaaaaaaaaaaa"}],"rows":[{"cells":["a"]}]}}"""),
            (table, "table", """{"value":"1","table":{"columns":[{"label":"a"}],"rows":[{"cells":["aaaaaaaaaaaaaaaaaaaaaaaaa"]}]}}"""),
            (table, "table", Table(2, 1, cells: 1)), (table, "table", Table(2, 1, cells: 3)),
            (null, "table", Table(1, 1, column: ",\"align\":\"center\"")), (table, "table", Table(1, 1, column: ",\"align\":\"top\"")),
            (null, "table", Table(1, 1, row: ",\"tone\":\"bad\"")), (table, "table", Table(1, 1, row: ",\"tone\":\"pink\"")),
            (table, "table", """{"value":"1","table":{"columns":[null],"rows":[{"cells":["a"]}]}}"""),
            (table, "table", """{"value":"1","table":{"columns":[{}],"rows":[{"cells":["a"]}]}}"""),
            (table, "table", """{"value":"1","table":{"columns":[{"label":"a"}],"rows":[null]}}"""),
            (table, "table", """{"value":"1","table":{"columns":[{"label":"a"}],"rows":[{}]}}"""),
            (table, "table", """{"value":"1","table":{"columns":[{"label":"a"}],"rows":[{"cells":[null]}]}}"""),
            (table, "table", """{"value":"1","table":{}}"""),
            (table, "table", """{"value":"1"}"""), (table, "list", Table(1, 1)),

            (payload, "grid", "{}"), (payload, "grid", """{"value":"1","rows":[]}"""), (null, "grid", """{"rows":[{"label":"a"}]}"""),
            ("widget_row_invalid", "grid", """{"rows":[{"label":"a","tone":"pink"}]}"""),

            (fallback, "metric", """{"sparkline":[1,2]}"""), (fallback, "list", """{"value":" ","segments":[{"label":"a","value":1}]}"""),
            (fallback, "table", """{"rows":[],"table":{"columns":[{"label":"a"}],"rows":[{"cells":["a"]}]}}"""),
            (null, "table", """{"rows":[{"label":"a"}],"table":{"columns":[{"label":"a"}],"rows":[{"cells":["a"]}]}}"""),
        })
        {
            var result = await Cards.UpsertAsync("visual", new("Visual", layout, Parse(body)), "agent1", default);
            Assert.True((error is null ? 200 : 400, error) == (result.Status, result.Error), $"{layout} {body}: {result.Status} {result.Error}");
        }

        // The same over the wire: a number JSON can say and a double cannot is refused, not a 500.
        using var http = _host.Client();
        using var put = await Send(http, HttpMethod.Put, "/visual",
            new { title = "Visual", layout = "metric", payload = Parse("""{"value":"1","sparkline":[1,1e999]}""") });
        Assert.Equal(HttpStatusCode.BadRequest, put.StatusCode);
        Assert.Contains(sparkline, await put.Content.ReadAsStringAsync());

        static string Many(int count, string item) => string.Join(',', Enumerable.Repeat(item, count));
    }

    /// <summary>An agent knows the card's fields only from here, so every one is named, and the example works.</summary>
    [Fact]
    public async Task ThePublishedToolSchemaNamesTheLayoutsAndEveryPayloadField()
    {
        var properties = McpServerTool.Create(typeof(WidgetCardTools).GetMethod(nameof(WidgetCardTools.UpsertAsync))!, Tools("agent1"))
            .ProtocolTool.InputSchema.GetProperty("properties");
        string Help(string parameter) => properties.GetProperty(parameter).GetProperty("description").GetString()!;

        Assert.All(["metric", "list", "progress", "grid", "table"], layout => Assert.Contains(layout, Help("layout")));
        var fields = new[] { typeof(WidgetPayload), typeof(WidgetRow), typeof(WidgetSegment), typeof(WidgetTable), typeof(WidgetTableColumn), typeof(WidgetTableRow) }
            .SelectMany(type => type.GetProperties()).Select(p => JsonNamingPolicy.CamelCase.ConvertName(p.Name));
        Assert.All(fields, field => Assert.Matches($@"\b{field}\b", Help("payload_json")));

        Assert.All(["2–40", "1–8", "1–4", "1–6", "24", "40 characters", "1e15", "purple"], limit => Assert.Contains(limit, Help("payload_json")));

        var example = Help("payload_json").Split("Example for layout metric: ")[1];
        Assert.DoesNotContain("\"error\"", await Tools("agent1").UpsertAsync("example", "Example", "metric", example));
    }

    private WidgetCardTools Tools(string? name)
    {
        var context = new DefaultHttpContext();
        if (name is not null) AgentCallerHttp.Set(context, new AgentCaller(name, AgentCallerKind.Agent));
        return new(Cards, new HttpContextAccessor { HttpContext = context }, _host.Services.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>());
    }

    private static JsonElement Parse(string json) => JsonSerializer.Deserialize<JsonElement>(json);
    private static Task<HttpResponseMessage> Send(HttpClient http, HttpMethod method, string suffix, object? body = null) =>
        http.SendAsync(SignInHost.Request(method, Path + suffix, bearer: SignInHost.ServiceToken, body: body));
}
