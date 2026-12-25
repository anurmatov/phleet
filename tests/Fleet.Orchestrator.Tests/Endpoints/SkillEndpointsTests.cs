using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Fleet.Orchestrator.Auth;
using Fleet.Orchestrator.Data;
using Fleet.Orchestrator.Endpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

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

    [Fact]
    public async Task ListReturnsCurrentSummaryAndSortedAssignments()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddDbContext<OrchestratorDbContext>(o => o.UseSqlite(connection));
        await using var app = builder.Build();
        app.Use(async (http, next) =>
        {
            new CallerIdentity(CallerKind.Browser, UserRecord.OwnerId).AttachTo(http);
            await next(http);
        });
        app.MapSkillEndpoints();
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            await db.Database.EnsureCreatedAsync();
            var skill = new Skill
            {
                Name = "review", CurrentVersion = 2,
                Versions =
                [
                    new() { VersionNumber = 1, Description = "Old trigger", Content = "Old body" },
                    new() { VersionNumber = 2, Description = "New trigger", Content = "aé界" },
                ],
            };
            foreach (var name in new[] { "agent-z", "agent-a" })
                db.AgentSkills.Add(new() { Skill = skill, Agent = new Agent
                {
                    Name = name, DisplayName = name, ContainerName = name, Role = "test", Model = "test",
                } });
            db.Skills.Add(new()
            {
                Name = "archived", IsActive = false,
                Versions = [new() { VersionNumber = 1, Description = "Old trigger", Content = "" }],
            });
            await db.SaveChangesAsync();
        }
        await app.StartAsync();
        using var client = app.GetTestClient();
        var skills = await client.GetFromJsonAsync<JsonElement[]>("/api/skills");
        Assert.NotNull(skills);
        Assert.Equal(2, skills.Length);
        Assert.Equal("archived", skills[0].GetProperty("name").GetString());
        Assert.False(skills[0].GetProperty("isActive").GetBoolean());
        Assert.Empty(skills[0].GetProperty("agents").EnumerateArray());
        Assert.Equal(0, skills[0].GetProperty("currentBytes").GetInt32());
        var review = skills[1];
        Assert.Equal("review", review.GetProperty("name").GetString());
        Assert.True(review.GetProperty("isActive").GetBoolean());
        Assert.Equal("New trigger", review.GetProperty("description").GetString());
        Assert.Equal(2, review.GetProperty("currentVersion").GetInt32());
        Assert.Equal(2, review.GetProperty("totalVersions").GetInt32());
        Assert.Equal(6, review.GetProperty("currentBytes").GetInt32());
        Assert.Equal(new[] { "agent-a", "agent-z" }, review.GetProperty("agents").Deserialize<string[]>());
        Assert.False(review.TryGetProperty("content", out _));
    }
}
