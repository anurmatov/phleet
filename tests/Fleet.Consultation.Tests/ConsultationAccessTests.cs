using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Fleet.Consultation.Configuration;
using Fleet.Consultation.Services;
using Fleet.Consultation.Tools;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

namespace Fleet.Consultation.Tests;

public sealed class ConsultationAccessTests
{
    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "no unique relay key")]
    [InlineData(HttpStatusCode.Conflict, "target agent is not available")]
    public async Task Dispatch_refusal_never_publishes_on_a_bound_queue(HttpStatusCode refusal, string expected)
    {
        using var state = new Orchestrator();
        using var peer = new HttpClient(state) { BaseAddress = new Uri("http://localhost") };
        var (relay, published) = WireContractTests.ConnectedRelay();
        var builder = WebApplication.CreateBuilder();
        builder.Configuration["Kestrel:Endpoints:Http:Url"] = "http://127.0.0.1:0";
        builder.Services.AddSingleton(new ConsultationAccess(peer));
        builder.Services.AddSingleton(_ => relay);
        builder.Services.AddHttpClient();
        builder.Services.AddSingleton<TelegramNotifier>();
        builder.Services.AddOptions<TelegramOptions>();
        builder.Services.AddMcpServer().WithHttpTransport().WithTools<ConsultationTools>();
        await using var app = builder.Build();
        app.Use((context, next) => context.RequestServices.GetRequiredService<ConsultationAccess>().InvokeAsync(context, next));
        app.MapMcp("/mcp");
        await app.StartAsync();
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()), Timeout = TimeSpan.FromSeconds(5) };

        using var anonymous = await http.PostAsJsonAsync("/mcp", new { jsonrpc = "2.0", method = "tools/list" });
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);

        using var init = await SendAsync(http, "initialize", Orchestrator.A, parameters: new
        {
            protocolVersion = "2025-06-18", capabilities = new { }, clientInfo = new { name = "sample", version = "1" },
        });
        init.EnsureSuccessStatusCode();
        var session = Assert.Single(init.Headers.GetValues("Mcp-Session-Id"));
        using var ready = await SendAsync(http, "notifications/initialized", Orchestrator.A, session);
        ready.EnsureSuccessStatusCode();
        using var wrongBearer = await SendAsync(http, "tools/list", Orchestrator.B, session);
        Assert.False(wrongBearer.IsSuccessStatusCode);

        using var list = await SendAsync(http, "tools/list", Orchestrator.A, session);
        list.EnsureSuccessStatusCode();
        var listed = await list.Content.ReadAsStringAsync();
        Assert.Contains("consult_agent", listed);
        Assert.Contains("report_to_agent", listed);
        Assert.DoesNotContain("ask_acto", listed);
        Assert.DoesNotContain("check_acto_status", listed);

        state.DispatchRefusal = refusal;
        foreach (var (tool, args) in new (string, object)[]
        {
            ("consult_agent", new { question = "hello", agent_name = "local" }),
            ("report_to_agent", new { message = "starting", agent_name = "local" }),
        })
        {
            using var rejected = await SendAsync(http, "tools/call", Orchestrator.A, session, new { name = tool, arguments = args });
            Assert.Contains(expected, await rejected.Content.ReadAsStringAsync());
        }
        Assert.Equal(2, state.Dispatches);
        Assert.Empty(published);
        state.DispatchRefusal = null;
        using var accepted = await SendAsync(http, "tools/call", Orchestrator.A, session,
            new { name = "report_to_agent", arguments = new { message = "starting", agent_name = "local" } });
        Assert.Contains("Accepted by the relay", await accepted.Content.ReadAsStringAsync());
        Assert.Single(published);

        state.Revoked = true;
        using var revoked = await SendAsync(http, "tools/list", Orchestrator.A, session);
        Assert.Equal(HttpStatusCode.Unauthorized, revoked.StatusCode);
        state.Revoked = false;
        state.Unavailable = true;
        using var unavailable = await SendAsync(http, "tools/list", Orchestrator.A, session);
        Assert.Equal(HttpStatusCode.Unauthorized, unavailable.StatusCode);
        Assert.Equal(1, state.Snapshots);
    }

    private static Task<HttpResponseMessage> SendAsync(HttpClient http, string method, string bearer,
        string? session = null, object? parameters = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = JsonContent.Create(method == "notifications/initialized"
                ? new { jsonrpc = "2.0", method }
                : (object)new { jsonrpc = "2.0", id = 1, method, @params = parameters },
                options: new JsonSerializerOptions(JsonSerializerDefaults.Web)),
        };
        request.Headers.Authorization = new("Bearer", bearer);
        request.Headers.Accept.ParseAdd("application/json, text/event-stream");
        if (session is not null) request.Headers.Add("Mcp-Session-Id", session);
        return http.SendAsync(request);
    }

    private sealed class Orchestrator : HttpMessageHandler
    {
        public static readonly string A = "fc_" + new string('a', 64);
        public static readonly string B = "fc_" + new string('b', 64);
        private readonly Guid _a = Guid.NewGuid();
        private readonly Guid _b = Guid.NewGuid();
        public bool Revoked, Unavailable;
        public HttpStatusCode? DispatchRefusal;
        public int Dispatches, Snapshots;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (Unavailable) return new(HttpStatusCode.ServiceUnavailable);
            if (request.Method == HttpMethod.Get)
            {
                Snapshots++;
                return new(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new[]
                    {
                        new ConsultationTokenHash(_a, Hash(A), [1]),
                        new ConsultationTokenHash(_b, Hash(B), [2]),
                    }),
                };
            }

            if (Revoked && request.RequestUri!.AbsolutePath.Contains(_a.ToString()))
                return new(HttpStatusCode.Unauthorized);
            var validation = await request.Content!.ReadFromJsonAsync<ConsultationValidation>(ct);
            if (validation?.Dispatch != true) return new(HttpStatusCode.NoContent);
            Dispatches++;
            if (DispatchRefusal is { } refusal) return new(refusal);
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new ConsultationDestination("agent-a", null)) };
        }

        private static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    }
}
