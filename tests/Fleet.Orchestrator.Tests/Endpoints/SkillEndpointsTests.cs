using System.Net;
using System.Net.Http.Json;
using Fleet.Orchestrator.Endpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;

namespace Fleet.Orchestrator.Tests.Endpoints;

public sealed class SkillEndpointsTests
{
    [Fact]
    public async Task ListAndCreateRequireAnOwner()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        await using var app = builder.Build();
        app.MapSkillEndpoints();
        await app.StartAsync();
        using var client = app.GetTestClient();
        using var list = await client.GetAsync("/api/skills");
        Assert.Equal(HttpStatusCode.Unauthorized, list.StatusCode);
        using var create = await client.PostAsJsonAsync("/api/skills",
            new { name = "test-skill", description = "Check the patch", content = "Review the diff." });
        Assert.Equal(HttpStatusCode.Unauthorized, create.StatusCode);
    }
}
