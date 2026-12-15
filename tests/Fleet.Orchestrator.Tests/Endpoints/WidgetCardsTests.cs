using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Fleet.Contracts;
using Fleet.Orchestrator.Endpoints;
using Fleet.Orchestrator.Services;
using Fleet.Orchestrator.Tests.Auth;
using Fleet.Orchestrator.Tools;
using Fleet.Shared;
using Fleet.Shared.Mcp;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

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
