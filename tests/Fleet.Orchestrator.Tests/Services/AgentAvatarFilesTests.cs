using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Fleet.Orchestrator.Data;
using Fleet.Orchestrator.Endpoints;
using Fleet.Orchestrator.Services;
using Fleet.Orchestrator.Tests.Auth;
using Fleet.Shared;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Fleet.Orchestrator.Tests.Services;

/// <summary>
/// Issue #899: syncing each agent's own avatar file to its read-only skills mount, replacing
/// formats atomically without stale extensions, removing on delete, rejecting symlinks, and
/// keeping user and other-agent avatars strictly isolated.
/// </summary>
public sealed class AgentAvatarFilesTests
{
    [Fact]
    public async Task Upload_FormatSwitch_AndDelete_AreAtomic_AndLeaveNoStaleFiles()
    {
        using var root = new TempDirectory();
        await using var host = await SignInHost.StartAsync(durable: true,
            configure: b => b.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Provisioning:BaseDir"] = root.Path,
            }),
            map: app => app.MapAvatarEndpoints());
        await host.SeedAgentAsync("agent1", chatEnabled: true);
        await host.SeedAgentAsync("agent2", chatEnabled: true);
        await host.SeedAgentAsync("agent-unprovisioned", chatEnabled: true);
        var owner = await host.SignInBrowserAsync();

        var dir1 = Directory.CreateDirectory(Path.Combine(root.Path, "agent-skills", "fleet-agent1")).FullName;
        var dir2 = Directory.CreateDirectory(Path.Combine(root.Path, "agent-skills", "fleet-agent2")).FullName;
        var dirUnprovisioned = Path.Combine(root.Path, "agent-skills", "fleet-agent-unprovisioned");

        // 1. Upload PNG for agent1.
        var png = Png(64, 64, "agent1-v1");
        Assert.Equal(HttpStatusCode.OK, (await PutAsync(host, "/api/avatars/agents/agent1", png, owner, "image/png")).StatusCode);
        Assert.Equal(["avatar.png"], Directory.GetFiles(dir1).Select(Path.GetFileName).Order().ToArray());
        Assert.Equal(png, await File.ReadAllBytesAsync(Path.Combine(dir1, "avatar.png")));
        Assert.Empty(Directory.GetFiles(dir2));

        // 2. Replace with JPEG -> avatar.jpg written, stale avatar.png removed, no temp files left.
        var jpeg = Jpeg(64, 64);
        Assert.Equal(HttpStatusCode.OK, (await PutAsync(host, "/api/avatars/agents/agent1", jpeg, owner, "image/jpeg")).StatusCode);
        Assert.Equal(["avatar.jpg"], Directory.GetFiles(dir1).Select(Path.GetFileName).Order().ToArray());
        Assert.Equal(jpeg, await File.ReadAllBytesAsync(Path.Combine(dir1, "avatar.jpg")));

        // 3. Switch to WebP -> avatar.webp written, stale avatar.jpg removed.
        var webp = Webp();
        Assert.Equal(HttpStatusCode.OK, (await PutAsync(host, "/api/avatars/agents/agent1", webp, owner, "image/webp")).StatusCode);
        Assert.Equal(["avatar.webp"], Directory.GetFiles(dir1).Select(Path.GetFileName).Order().ToArray());
        Assert.Equal(webp, await File.ReadAllBytesAsync(Path.Combine(dir1, "avatar.webp")));

        // 4. Upload for unprovisioned agent succeeds without creating a skills directory prematurely.
        Assert.Equal(HttpStatusCode.OK, (await PutAsync(host, "/api/avatars/agents/agent-unprovisioned", png, owner, "image/png")).StatusCode);
        Assert.False(Directory.Exists(dirUnprovisioned));

        // 5. Delete removes avatar.webp and leaves directory clean.
        Assert.Equal(HttpStatusCode.NoContent,
            (await host.SendAsync(HttpMethod.Delete, "/api/avatars/agents/agent1", cookie: owner, requestHeader: true)).StatusCode);
        Assert.Empty(Directory.GetFiles(dir1));
    }

    [Fact]
    public async Task PrivacyIsolation_NeverWritesUserOrOtherAgentAvatars()
    {
        using var root = new TempDirectory();
        await using var host = await SignInHost.StartAsync(durable: true,
            configure: b => b.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Provisioning:BaseDir"] = root.Path,
            }),
            map: app => app.MapAvatarEndpoints());
        await host.SeedAgentAsync("agent1", chatEnabled: true);
        await host.SeedAgentAsync("agent2", chatEnabled: true);
        var owner = await host.SignInBrowserAsync();

        var dir1 = Directory.CreateDirectory(Path.Combine(root.Path, "agent-skills", "fleet-agent1")).FullName;
        var dir2 = Directory.CreateDirectory(Path.Combine(root.Path, "agent-skills", "fleet-agent2")).FullName;

        // Owner and member avatars must never appear in any agent's skills directory.
        var member = await host.Auth.CreateMemberAsync("Member One", ["agent1"]);
        Assert.Equal(HttpStatusCode.OK, (await PutAsync(host, "/api/avatars/me", Png(32, 32, "owner"), owner, "image/png")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await PutAsync(host, $"/api/avatars/users/{member!.UserId}", Png(32, 32, "member"), owner, "image/png")).StatusCode);

        // Even if a user avatar row shares an agent's OwnerId, it is ignored (OwnerKind == "user").
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            var bytes = Png(16, 16, "user-named-agent1");
            db.Avatars.Add(new Avatar
            {
                OwnerKind = Avatars.User,
                OwnerId = "agent1",
                ContentType = "image/png",
                Sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes)),
                Data = bytes,
            });
            await db.SaveChangesAsync();
        }

        // Upload avatar for agent2 only.
        var agent2Bytes = Png(48, 48, "agent2");
        Assert.Equal(HttpStatusCode.OK, (await PutAsync(host, "/api/avatars/agents/agent2", agent2Bytes, owner, "image/png")).StatusCode);

        // Run startup SyncAllAsync as well.
        await AgentAvatarFiles.SyncAllAsync(host.Services.GetRequiredService<IServiceScopeFactory>());

        Assert.Empty(Directory.GetFiles(dir1));
        Assert.Equal(["avatar.png"], Directory.GetFiles(dir2).Select(Path.GetFileName).ToArray());
        Assert.Equal(agent2Bytes, await File.ReadAllBytesAsync(Path.Combine(dir2, "avatar.png")));
    }

    [Fact]
    public async Task DiskErrors_OnPutDeleteAndStartup_AreLoggedAndNeverUndoDbStateOrBlockOtherAgents()
    {
        using var root = new TempDirectory();
        await using var host = await SignInHost.StartAsync(durable: true,
            configure: b => b.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Provisioning:BaseDir"] = root.Path,
            }),
            map: app => app.MapAvatarEndpoints());
        await host.SeedAgentAsync("agent-broken", chatEnabled: true);
        await host.SeedAgentAsync("agent-ok", chatEnabled: true);
        var owner = await host.SignInBrowserAsync();

        var brokenDir = Directory.CreateDirectory(Path.Combine(root.Path, "agent-skills", "fleet-agent-broken")).FullName;
        var okDir = Directory.CreateDirectory(Path.Combine(root.Path, "agent-skills", "fleet-agent-ok")).FullName;
        // Block writing/deleting avatar.png with a directory of the same name.
        Directory.CreateDirectory(Path.Combine(brokenDir, "avatar.png"));

        var png = Png(32, 32, "broken");
        var put = await PutAsync(host, "/api/avatars/agents/agent-broken", png, owner, "image/png");
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        // DB state remained committed despite the disk failure.
        var fetched = await host.SendAsync(HttpMethod.Get, "/api/avatars/agents/agent-broken", cookie: owner);
        Assert.Equal(HttpStatusCode.OK, fetched.StatusCode);
        Assert.Equal(png, await fetched.Content.ReadAsByteArrayAsync());

        // Seed avatar directly for agent-ok and run SyncAllAsync: broken agent must not block ok agent.
        var okBytes = Jpeg(40, 40);
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            db.Avatars.Add(new Avatar
            {
                OwnerKind = Avatars.Agent,
                OwnerId = "agent-ok",
                ContentType = "image/jpeg",
                Sha256 = Convert.ToHexStringLower(SHA256.HashData(okBytes)),
                Data = okBytes,
            });
            await db.SaveChangesAsync();
        }
        await File.WriteAllBytesAsync(Path.Combine(okDir, "avatar.png"), [1, 2, 3]);

        await AgentAvatarFiles.SyncAllAsync(host.Services.GetRequiredService<IServiceScopeFactory>());

        Assert.Equal(["avatar.jpg"], Directory.GetFiles(okDir).Select(Path.GetFileName).ToArray());
        Assert.Equal(okBytes, await File.ReadAllBytesAsync(Path.Combine(okDir, "avatar.jpg")));

        // Delete on broken agent also succeeds in DB despite disk obstacle.
        var deleted = await host.SendAsync(HttpMethod.Delete, "/api/avatars/agents/agent-broken", cookie: owner, requestHeader: true);
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await host.SendAsync(HttpMethod.Get, "/api/avatars/agents/agent-broken", cookie: owner)).StatusCode);
    }

    [Fact]
    public async Task Symlinks_AreRejected_WithoutWritingThrough()
    {
        if (OperatingSystem.IsWindows())
            return;

        using var root = new TempDirectory();
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new OrchestratorDbContext(new DbContextOptionsBuilder<OrchestratorDbContext>()
            .UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();

        var png = Png(16, 16, "sym");
        var agent = new Agent { Name = "agent1", DisplayName = "Agent 1", Role = "test", Model = "test", ContainerName = "alias" };
        db.Agents.Add(agent);
        db.Avatars.Add(new Avatar
        {
            OwnerKind = Avatars.Agent,
            OwnerId = "agent1",
            ContentType = "image/png",
            Sha256 = Convert.ToHexStringLower(SHA256.HashData(png)),
            Data = png,
        });
        await db.SaveChangesAsync();

        var writable = Directory.CreateDirectory(Path.Combine(root.Path, "workspaces", "alias")).FullName;
        Directory.CreateDirectory(Path.Combine(root.Path, "agent-skills"));
        Directory.CreateSymbolicLink(Path.Combine(root.Path, "agent-skills", "alias"), writable);

        await Assert.ThrowsAsync<InvalidOperationException>(() => AgentAvatarFiles.SyncAsync(db, agent, root.Path, default));
        Assert.Empty(Directory.EnumerateFileSystemEntries(writable));

        // Symlink on a stale avatar file inside a real directory is also refused.
        agent.ContainerName = "real-agent";
        var realDir = Directory.CreateDirectory(Path.Combine(root.Path, "agent-skills", "real-agent")).FullName;
        var outside = Path.Combine(writable, "keep.txt");
        await File.WriteAllTextAsync(outside, "untouched");
        Directory.CreateSymbolicLink(Path.Combine(realDir, "avatar.jpg"), outside);

        await Assert.ThrowsAsync<InvalidOperationException>(() => AgentAvatarFiles.SyncAsync(db, agent, root.Path, default));
        Assert.True(File.Exists(outside));
    }

    private static async Task<HttpResponseMessage> PutAsync(
        SignInHost host, string path, byte[] picture, string cookie, string contentType)
    {
        var request = SignInHost.Request(HttpMethod.Put, path, cookie: cookie, requestHeader: true);
        request.Content = new ByteArrayContent(picture);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        return await host.Client().SendAsync(request);
    }

    private static byte[] Png(uint width, uint height, string tail = "")
    {
        byte[] bytes = [0x89, .. "PNG\r\n"u8, 0x1A, 0x0A, 0, 0, 0, 13, .. "IHDR"u8, .. new byte[8], .. Encoding.UTF8.GetBytes(tail)];
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(16), width);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(20), height);
        return bytes;
    }

    private static byte[] Jpeg(int width, int height) =>
    [
        0xFF, 0xD8, 0xFF, 0xC0, 0x00, 0x0B, 8,
        (byte)(height >> 8), (byte)height, (byte)(width >> 8), (byte)width, 1, 0,
    ];

    private static byte[] Webp() =>
        [.. "RIFF"u8, 0, 0, 0, 0, .. "WEBPVP8L"u8, 0, 0, 0, 0, 0x2F, 0xFF, 0xC0, 0x3F, 0x00];

    private sealed class TempDirectory : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory().FullName;
        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
