using System.Buffers.Binary;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Fleet.Orchestrator.Data;
using Fleet.Orchestrator.Endpoints;
using Fleet.Orchestrator.Services;
using Fleet.Orchestrator.Tests.Auth;
using Fleet.Orchestrator.Tests.Support;
using Fleet.Orchestrator.Tools;
using Fleet.Shared;
using Fleet.Shared.Mcp;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Fleet.Orchestrator.Tests.Endpoints;

/// <summary>
/// Secret intake (#751) over the production sign-in pipeline, the real intake routes and the real
/// binding save interceptor and state writer. All names and values are synthetic.
/// </summary>
public sealed class SecretIntakeTests : IAsyncLifetime
{
    private const string Origin = "https://dash.example.test";
    private const string Key = "FLEET_SECRET_INTAKE_EXAMPLE";
    private const string Value = "synthetic-intake-value-7c2e";
    private const string Preview = "/api/secret-intake/preview";
    private const string Redeem = "/api/secret-intake/redeem";
    private const string KnownHost = "build.example.test ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIGZha2VmYWtlZmFrZWZha2VmYWtlZmFrZWZha2VmYWtlZmFr";

    private readonly string _baseDir = Path.Combine(Path.GetTempPath(), $"secret-intake-{Guid.NewGuid():N}");
    private SignInHost _host = null!;
    private string _owner = null!;

    private string EnvPath => Path.Combine(_baseDir, ".env");
    private string StatePath => Path.Combine(_baseDir, SecretProxyState.StateDirectory, SecretProxyState.FileName);
    private SecretIntakeService Intake => _host.Services.GetRequiredService<SecretIntakeService>();
    private SecretIntakeStore Store => _host.Services.GetRequiredService<SecretIntakeStore>();

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_baseDir);
        File.WriteAllText(EnvPath, "EXISTING_KEY=synthetic\nBLANK_KEY=\n");
        _host = await SignInHost.StartAsync(durable: true, configure: builder =>
        {
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Provisioning:BaseDir"] = _baseDir,
                ["Provisioning:EnvFilePath"] = EnvPath,
                ["SecretProxy:Enabled"] = "true",
                [SecretIntakeRules.PublicOriginKey] = Origin + "/",
            });
            builder.Services.AddSingleton(sp => SecretProxySettings.FromConfiguration(sp.GetRequiredService<IConfiguration>()));
            builder.Services.AddSingleton<SecretProxyStateWriter>();
            builder.Services.AddSingleton<SecretStateSaveInterceptor>();
            builder.Services.AddSingleton<SecretIntakeStore>();
            builder.Services.AddSingleton<SecretIntakeService>();
            // Telegram confirmation (#758) is off here; nothing may be sent.
            builder.Services.AddSingleton<ISecretIntakeCodeSender>(new SecretIntakeCodeTests.RecordingSender());
        }, map: app =>
        {
            app.MapSecretIntakeEndpoints();
            app.MapSecretBindingEndpoints();
        });
        _owner = await _host.SignInBrowserAsync();
    }

    public async Task DisposeAsync()
    {
        await _host.DisposeAsync();
        try { Directory.Delete(_baseDir, recursive: true); } catch (IOException) { }
    }

    // ── helpers ──────────────────────────────────────────────────────────────

    private SecretIntakeTools Tools(string? agent = "agent1")
    {
        var context = new DefaultHttpContext();
        if (agent is not null) AgentCallerHttp.Set(context, new AgentCaller(agent, AgentCallerKind.Agent));
        return new SecretIntakeTools(Intake, Store, new HttpContextAccessor { HttpContext = context });
    }

    private async Task<(string RequestId, string Token)> MintAsync(
        string key = Key, string kind = "static", string[]? hosts = null, string[]? knownHosts = null, bool attachable = false)
    {
        var answer = JsonDocument.Parse(await Tools().CreateAsync(key, kind, hosts ?? ["api.example.test"], null, knownHosts, attachable)).RootElement;
        Assert.False(answer.TryGetProperty("error", out var error), error.ToString());
        var url = answer.GetProperty("url").GetString()!;
        Assert.StartsWith($"{Origin}/secret-intake#intake=", url);
        return (answer.GetProperty("requestId").GetString()!, url[(url.IndexOf("#intake=", StringComparison.Ordinal) + 8)..]);
    }

    private Task<HttpResponseMessage> PostAsync(string path, object body, string? cookie = "owner", string? bearer = null,
        bool header = true, string? origin = Origin)
    {
        var request = SignInHost.Request(HttpMethod.Post, path, bearer, cookie == "owner" ? _owner : cookie, requestHeader: header, body: body);
        if (origin is not null) request.Headers.Add("Origin", origin);
        return _host.Client().SendAsync(request);
    }

    private Task<T> DbAsync<T>(Func<OrchestratorDbContext, Task<T>> action) => DbAsync(_host, action);

    private static async Task<T> DbAsync<T>(SignInHost host, Func<OrchestratorDbContext, Task<T>> action)
    {
        await using var scope = host.Services.CreateAsyncScope();
        return await action(scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>());
    }

    private string Status(string requestId, string agent = "agent1") =>
        JsonDocument.Parse(Tools(agent).Status(requestId)).RootElement is var e && e.TryGetProperty("status", out var s)
            ? s.GetString()! : e.GetProperty("error").GetString()!;

    private static void Put(List<byte> to, byte[] value)
    {
        var length = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(length, (uint)value.Length);
        to.AddRange(length);
        to.AddRange(value);
    }

    private static byte[] Ascii(string text) => Encoding.ASCII.GetBytes(text);

    /// <summary>An OpenSSH-format key (PROTOCOL.key) from its public blob and its private key fields.</summary>
    private static string OpenSshKey(List<byte> publicBlob, List<byte> privateFields, string cipher = "none")
    {
        var section = new List<byte> { 9, 9, 9, 9, 9, 9, 9, 9 };
        section.AddRange(privateFields);
        Put(section, Ascii("synthetic"));
        for (byte i = 1; section.Count % 8 != 0; i++) section.Add(i);

        var blob = new List<byte>(Ascii("openssh-key-v1\0"));
        Put(blob, Ascii(cipher)); Put(blob, Ascii("none")); Put(blob, []);
        blob.AddRange(new byte[] { 0, 0, 0, 1 });
        Put(blob, [.. publicBlob]); Put(blob, [.. section]);
        return PemEncoding.WriteString("OPENSSH PRIVATE KEY", [.. blob]).Replace("\n", "\r\n") + "\r\n";
    }

    /// <summary>
    /// A real RSA key in OpenSSH's own format, built from a key .NET generates, so it needs no
    /// ssh-keygen. <paramref name="cipher"/> other than none stands for an encrypted key.
    /// </summary>
    private static string OpenSshRsaKey(RSA rsa, string cipher = "none")
    {
        static byte[] Mpint(byte[] value)
        {
            var trimmed = value.SkipWhile(b => b == 0).ToArray();
            return trimmed.Length > 0 && trimmed[0] >= 0x80 ? [0, .. trimmed] : trimmed;
        }

        var p = rsa.ExportParameters(includePrivateParameters: true);
        var pub = new List<byte>();
        Put(pub, Ascii("ssh-rsa")); Put(pub, Mpint(p.Exponent!)); Put(pub, Mpint(p.Modulus!));
        var fields = new List<byte>();
        Put(fields, Ascii("ssh-rsa"));
        foreach (var part in new[] { p.Modulus!, p.Exponent!, p.D!, p.InverseQ!, p.P!, p.Q! }) Put(fields, Mpint(part));
        return OpenSshKey(pub, fields, cipher);
    }

    /// <summary>
    /// An Ed25519 key in OpenSSH's format whose outer public key is <paramref name="outerPublic"/>.
    /// The key material is random, not a derived pair: only its structure is under test.
    /// </summary>
    private static string OpenSshEd25519Key(byte[] pub, byte[] outerPublic)
    {
        var outer = new List<byte>();
        Put(outer, Ascii("ssh-ed25519")); Put(outer, outerPublic);
        var fields = new List<byte>();
        Put(fields, Ascii("ssh-ed25519")); Put(fields, pub); Put(fields, [.. RandomNumberGenerator.GetBytes(32), .. pub]);
        return OpenSshKey(outer, fields);
    }

    /// <summary>Whether OpenSSH itself loads the key; null where ssh-keygen is not installed.</summary>
    private static bool? SshKeygenLoads(string keyText)
    {
        var file = Path.Combine(Path.GetTempPath(), $"intake-key-{Guid.NewGuid():N}");
        try
        {
            File.WriteAllText(file, keyText);
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ssh-keygen", ["-y", "-P", "", "-f", file])
            { RedirectStandardOutput = true, RedirectStandardError = true });
            process!.WaitForExit(10_000);
            return process.ExitCode == 0;
        }
        catch (System.ComponentModel.Win32Exception) { return null; }
        finally { File.Delete(file); }
    }

    // ── mint ─────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Mint_NeedsAnAgent_ANewIntakeKey_AndValidDestinations()
    {
        var (requestId, _) = await MintAsync();
        Assert.Equal("pending", Status(requestId));
        // Status is the issuer's alone: another agent's view of it is an unknown id's.
        Assert.Equal("secret_intake_not_found", Status(requestId, "agent2"));
        Assert.Equal("secret_intake_not_found", Status("no-such-request"));

        Assert.Contains("secret_intake_agent_required", await Tools(agent: null).CreateAsync(Key, "static", ["api.example.test"]));
        foreach (var (key, kind, hosts) in new[]
        {
            ("FLEET_SECRET_INTAKE_lower", "static", "api.example.test"),
            ("OTHER_KEY", "static", "api.example.test"),
            ("FLEET_SECRET_INTAKE_APP", "github_app", "api.github.com"),
            ("FLEET_SECRET_INTAKE_HOST", "static", "https://api.example.test"),
        })
            Assert.Contains("\"error\"", await Tools().CreateAsync(key, kind, [hosts]));

        // A key that exists anywhere, in any letter case and even blank, is not created again.
        await DbAsync(async db =>
        {
            db.SecretBindings.Add(new SecretBinding { EnvKeyName = "FLEET_SECRET_INTAKE_BOUND", Hosts = "api.example.test" });
            db.Agents.Add(new Agent
            {
                Name = "agent1", DisplayName = "agent1", Role = "test", Provider = "claude", Model = "example-model",
                ContainerName = "fleet-agent1", EnvRefs = [new AgentEnvRef { EnvKeyName = "fleet_secret_intake_referenced" }],
            });
            return await db.SaveChangesAsync();
        });
        File.AppendAllText(EnvPath, "fleet_secret_intake_blank=\n");
        foreach (var taken in new[] { "FLEET_SECRET_INTAKE_BOUND", "FLEET_SECRET_INTAKE_REFERENCED", "FLEET_SECRET_INTAKE_BLANK" })
            Assert.Contains("secret_intake_key_exists", await Tools().CreateAsync(taken, "static", ["api.example.test"]));
    }

    [Fact]
    public void PublicOrigin_IsOnlyAnExplicitHttpsOrigin()
    {
        static string? Of(string? value) => SecretIntakeRules.PublicOrigin(
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [SecretIntakeRules.PublicOriginKey] = value }).Build());
        Assert.Equal("https://dash.example.test", Of("https://dash.example.test/"));
        Assert.Equal("https://dash.example.test:8443", Of("https://dash.example.test:8443"));
        foreach (var bad in new[] { null, "", "http://dash.example.test", "https://dash.example.test/path", "https://u:p@dash.example.test", "dash.example.test" })
            Assert.Null(Of(bad));
    }

    [Fact]
    public void Store_HoldsAtMost32Links_EachOnceAndForTenMonotonicMinutes()
    {
        var time = new TestTimeProvider();
        var store = new SecretIntakeStore(time);
        var proposal = SecretIntakeRules.Normalize(Key, "static", ["api.example.test"], null, null, false).Proposal!;
        var first = store.Mint("agent1", proposal)!.Value;
        for (var i = 1; i < SecretIntakeStore.Capacity; i++) Assert.NotNull(store.Mint("agent1", proposal));
        Assert.Null(store.Mint("agent1", proposal));

        Assert.NotNull(store.FindPending(first.Token));
        Assert.NotNull(store.TryClaim(first.Token));
        Assert.Null(store.TryClaim(first.Token));

        var second = SecretIntakeTestTokens(store, time, proposal);
        time.SetBackwards(TimeSpan.FromHours(1)); // a wall-clock jump extends nothing
        time.Advance(SecretIntakeStore.Lifetime);
        Assert.Null(store.FindPending(second.Token));
        Assert.Equal("expired", store.StatusOf("agent1", second.RequestId));
    }

    private static (string RequestId, string Token) SecretIntakeTestTokens(SecretIntakeStore store, TestTimeProvider time, SecretIntakeProposal proposal)
    {
        // Full: let the first batch age out, then mint again.
        time.Advance(SecretIntakeStore.Lifetime * 2);
        var minted = store.Mint("agent1", proposal)!.Value;
        return (minted.RequestId, minted.Token);
    }

    // ── who may preview or redeem ────────────────────────────────────────────

    [Fact]
    public async Task OnlyTheOwnersBrowser_FromTheConfiguredOrigin_WithTheHeader_ReadsOrRedeems()
    {
        var (_, token) = await MintAsync();
        var app = await _host.EnrolledAppAsync();
        var preview = new { token };
        var redeem = new { token, value = Value };

        foreach (var path in new[] { Preview, Redeem })
        {
            object body = path == Preview ? preview : redeem;
            // These routes admit a signed-out browser (#758), whose answer is the handler's: no session, no code, no entry.
            Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(path, body, cookie: null)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(path, body, cookie: null, bearer: SignInHost.ServiceToken)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(path, body, cookie: null, bearer: app.AccessToken)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(path, body, header: false)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(path, body, origin: null)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(path, body, origin: "https://evil.example.test")).StatusCode);
        }
        Assert.False(File.ReadAllText(EnvPath).Contains(Key, StringComparison.Ordinal));

        // A preview reads without using the link up, as often as asked.
        for (var i = 0; i < 2; i++)
        {
            var response = await PostAsync(Preview, preview);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.True(response.Headers.CacheControl!.NoStore);
            Assert.Equal("no-referrer", response.Headers.GetValues("Referrer-Policy").Single());
            var body = await SignInHost.JsonAsync(response);
            Assert.Equal(Key, body.GetProperty("envKeyName").GetString());
            Assert.Equal(["api.example.test"], body.GetProperty("hosts").EnumerateArray().Select(h => h.GetString()));
            Assert.Equal("Authorization", body.GetProperty("headerName").GetString());
            Assert.False(body.GetProperty("agentAttachable").GetBoolean());
            Assert.Equal("agent1", body.GetProperty("requestedBy").GetString());
        }
        Assert.Equal(HttpStatusCode.NotFound, (await PostAsync(Preview, new { token = token[..^1] + (token[^1] == 'A' ? "B" : "A") })).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await PostAsync(Redeem, redeem)).StatusCode);
    }

    // ── redemption ───────────────────────────────────────────────────────────

    [Fact]
    public async Task Redeem_Static_CreatesTheBinding_ThenTheValue_AndPublishesIt_Once()
    {
        var (requestId, token) = await MintAsync();
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(Redeem, new { token, value = "has a space" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(Redeem, new { token, value = "x$HOME" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(Redeem, new { token, value = new string('a', SecretIntakeRules.MaxValueBytes + 1) })).StatusCode);
        Assert.Equal("pending", Status(requestId));

        var response = await PostAsync(Redeem, new { token, value = Value });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(Key, (await SignInHost.JsonAsync(response)).GetProperty("envKeyName").GetString());
        Assert.DoesNotContain(Value, await response.Content.ReadAsStringAsync());

        var binding = await DbAsync(db => db.SecretBindings.SingleAsync(b => b.EnvKeyName == Key));
        Assert.Equal(("static", "api.example.test", "Authorization", false), (binding.Kind, binding.Hosts, binding.HeaderName, binding.AgentAttachable));
        Assert.Equal(Value, EnvFile.ReadOrThrow(EnvPath)[Key]);
        Assert.Equal("synthetic", EnvFile.ReadOrThrow(EnvPath)["EXISTING_KEY"]);
        if (OperatingSystem.IsLinux())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(EnvPath));
        var state = SecretProxyState.TryParse(File.ReadAllText(StatePath), out _)!;
        Assert.Equal(Value, state.Bindings.Single(b => b.Key == Key).Value);

        Assert.Equal("completed", Status(requestId));
        Assert.Equal(HttpStatusCode.NotFound, (await PostAsync(Redeem, new { token, value = "another-value" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await PostAsync(Preview, new { token })).StatusCode);
        Assert.Equal(Value, EnvFile.ReadOrThrow(EnvPath)[Key]);
    }

    [Fact]
    public async Task Redeem_SshKey_RefusesAKeyThatCannotLoad_WithoutUsingTheLink()
    {
        var (requestId, token) = await MintAsync("FLEET_SECRET_INTAKE_SSH", "ssh_key", ["deploy@build.example.test"], [KnownHost]);
        using var rsa = RSA.Create(2048);
        var openssh = OpenSshRsaKey(rsa);
        var lines = openssh.ReplaceLineEndings("\n").Trim().Split('\n');
        var body = Convert.FromBase64String(string.Concat(lines[1..^1]));
        var truncated = PemEncoding.WriteString("OPENSSH PRIVATE KEY", body[..^24]);

        foreach (var refused in new[]
        {
            OpenSshRsaKey(rsa, cipher: "aes256-ctr"),
            truncated,
            "-----BEGIN RSA PRIVATE KEY-----\nMIIBOgIBAAJBAKj34GkxFhD90vcNLYLInFEX6Ppy1tPf9Cnzj4p4WGeKLs1Pt8Qu\n-----END RSA PRIVATE KEY-----",
            "-----BEGIN RSA PRIVATE KEY-----\nProc-Type: 4,ENCRYPTED\nDEK-Info: AES-128-CBC,00\n\nAAAA\n-----END RSA PRIVATE KEY-----",
            "-----BEGIN PRIVATE KEY-----\nAAAA\n-----END PRIVATE KEY-----",
            openssh + openssh,
        })
        {
            Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(Redeem, new { token, value = refused })).StatusCode);
            Assert.Equal("pending", Status(requestId));
        }
        Assert.False(EnvFile.ReadOrThrow(EnvPath).ContainsKey("FLEET_SECRET_INTAKE_SSH"));
    }

    [Fact]
    public async Task Redeem_AnOpenSshKeyWhosePublicKeyIsNotItsOwn_Is400_AndTheLinkStaysPending()
    {
        var pub = RandomNumberGenerator.GetBytes(32);
        var mutated = (byte[])pub.Clone();
        mutated[^1] ^= 0x01;
        // The same structure with the matching outer key passes the check: only the mismatch is refused.
        Assert.True(SecretIntakeRules.IsUnencryptedPrivateKey(OpenSshEd25519Key(pub, pub).ReplaceLineEndings("\n").Trim()));

        using var rsa = RSA.Create(2048);
        var otherRsa = OpenSshRsaKey(rsa).ReplaceLineEndings("\n").Trim().Split('\n');
        using var other = RSA.Create(2048);
        var foreignPublic = OpenSshRsaKey(other).ReplaceLineEndings("\n").Trim().Split('\n');
        var mine = Convert.FromBase64String(string.Concat(otherRsa[1..^1]));
        var theirs = Convert.FromBase64String(string.Concat(foreignPublic[1..^1]));
        // Swap in the other key's outer public blob: magic + 3 strings + count, then the public blob.
        static (int Start, int End) PublicBlob(byte[] blob)
        {
            var at = "openssh-key-v1\0".Length;
            for (var i = 0; i < 3; i++) at += 4 + (int)BinaryPrimitives.ReadUInt32BigEndian(blob.AsSpan(at));
            at += 4;
            return (at, at + 4 + (int)BinaryPrimitives.ReadUInt32BigEndian(blob.AsSpan(at)));
        }
        var (ms, me) = PublicBlob(mine);
        var (ts, te) = PublicBlob(theirs);
        var swapped = PemEncoding.WriteString("OPENSSH PRIVATE KEY", [.. mine[..ms], .. theirs[ts..te], .. mine[me..]]);

        var (requestId, token) = await MintAsync("FLEET_SECRET_INTAKE_SSH", "ssh_key", ["deploy@build.example.test"], [KnownHost]);
        foreach (var refused in new[] { OpenSshEd25519Key(pub, mutated), swapped })
        {
            Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(Redeem, new { token, value = refused })).StatusCode);
            Assert.Equal("pending", Status(requestId));
        }
        Assert.False(EnvFile.ReadOrThrow(EnvPath).ContainsKey("FLEET_SECRET_INTAKE_SSH"));
    }

    public static TheoryData<string> GeneratedKeys()
    {
        using var rsa = RSA.Create(2048);
        using var ec = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return new TheoryData<string> { OpenSshRsaKey(rsa), rsa.ExportRSAPrivateKeyPem(), ec.ExportPkcs8PrivateKeyPem() };
    }

    [Theory]
    [MemberData(nameof(GeneratedKeys))]
    public async Task Redeem_AGeneratedSshKey_ReachesTheForwarderAsAKeyOpenSshLoads(string key)
    {
        var (_, token) = await MintAsync("FLEET_SECRET_INTAKE_SSH", "ssh_key", ["deploy@build.example.test"], [KnownHost]);
        Assert.Equal(HttpStatusCode.Created, (await PostAsync(Redeem, new { token, value = key })).StatusCode);

        var stored = EnvFile.ReadOrThrow(EnvPath)["FLEET_SECRET_INTAKE_SSH"];
        var state = SecretProxyState.TryParse(File.ReadAllText(StatePath), out _)!;
        var bound = state.Bindings.Single(b => b.Key == "FLEET_SECRET_INTAKE_SSH");
        Assert.Equal((SecretBindingRules.KindSshKey, stored), (bound.Kind, bound.Value));
        Assert.Equal(new[] { KnownHost }, bound.KnownHosts);

        // What the forwarder decodes from the bound value is the key text, which OpenSSH loads.
        var delivered = Encoding.UTF8.GetString(Convert.FromBase64String(bound.Value!));
        Assert.Equal(key.ReplaceLineEndings("\n").Trim() + "\n", delivered);
        Assert.NotEqual(false, SshKeygenLoads(delivered));
    }

    [Fact]
    public async Task Redeem_ACollisionInAnyLetterCase_Is409_AndOverwritesNothing()
    {
        var (requestId, token) = await MintAsync();
        File.AppendAllText(EnvPath, "fleet_secret_intake_example=operator-value\n");

        Assert.Equal(HttpStatusCode.Conflict, (await PostAsync(Redeem, new { token, value = Value })).StatusCode);
        Assert.Equal("operator-value", EnvFile.ReadOrThrow(EnvPath)["fleet_secret_intake_example"]);
        Assert.False(EnvFile.ReadOrThrow(EnvPath).ContainsKey(Key));
        Assert.Equal(0, await DbAsync(db => db.SecretBindings.CountAsync()));
        Assert.Equal("pending", Status(requestId));
    }

    [Fact]
    public async Task ConcurrentRedemptions_WriteExactlyOneValue()
    {
        // The service directly: the test host's database is one SQLite connection, which concurrent
        // sign-in lookups would share. Redemption's own database work runs under the .env lock.
        var (_, token) = await MintAsync();
        var answers = await Task.WhenAll(Enumerable.Range(0, 6).Select(i => Task.Run(() => Intake.RedeemAsync(token, $"{Value}-{i}", default))));
        Assert.Single(answers, a => a.Status == StatusCodes.Status201Created);
        Assert.All(answers.Where(a => a.Status != StatusCodes.Status201Created),
            a => Assert.Contains(a.Status, new[] { StatusCodes.Status404NotFound, StatusCodes.Status409Conflict }));
        Assert.Single(File.ReadAllLines(EnvPath), l => l.StartsWith(Key + "=", StringComparison.Ordinal));
        Assert.Equal(1, await DbAsync(db => db.SecretBindings.CountAsync()));
    }

    // ── MCP attachment ───────────────────────────────────────────────────────

    [Fact]
    public async Task McpAttach_DuringRedemption_IsRefused_BeforeTheInsertAndAfterTheCommit()
    {
        await DbAsync(async db =>
        {
            db.Agents.Add(new Agent { Name = "agent2", DisplayName = "agent2", Role = "test", Provider = "claude", Model = "example-model", ContainerName = "fleet-agent2" });
            return await db.SaveChangesAsync();
        });
        var envRefs = Writers.EnvRefsTool(_host.Services.GetRequiredService<IServiceScopeFactory>());
        var answers = new List<string>();
        Intake.PauseForTests = async stage =>
        {
            foreach (var name in new[] { Key, "fleet_secret_intake_Example" })
                answers.Add($"{stage}: {await envRefs.ManageAgentEnvRefsAsync("agent2", "add", name)}");
        };

        var (_, token) = await MintAsync();
        Assert.Equal(HttpStatusCode.Created, (await PostAsync(Redeem, new { token, value = Value })).StatusCode);

        Assert.Equal(4, answers.Count);
        Assert.All(answers, a => Assert.Contains("only the operator can attach", a));
        Assert.Equal(0, await DbAsync(db => db.AgentEnvRefs.CountAsync()));
        // Afterwards too, while the binding does not allow agents.
        Assert.Contains("only the operator can attach", await envRefs.ManageAgentEnvRefsAsync("agent2", "add", Key));
    }

    [Fact]
    public async Task AnAttachableIntakeBinding_LetsAgentsAttachTheExactNameOnly()
    {
        await DbAsync(async db =>
        {
            db.Agents.Add(new Agent { Name = "agent2", DisplayName = "agent2", Role = "test", Provider = "claude", Model = "example-model", ContainerName = "fleet-agent2" });
            return await db.SaveChangesAsync();
        });
        var envRefs = Writers.EnvRefsTool(_host.Services.GetRequiredService<IServiceScopeFactory>());
        var (_, token) = await MintAsync(attachable: true);
        Assert.Equal(HttpStatusCode.Created, (await PostAsync(Redeem, new { token, value = Value })).StatusCode);

        Assert.Contains("only the operator can attach", await envRefs.ManageAgentEnvRefsAsync("agent2", "add", "Fleet_Secret_Intake_Example"));
        Assert.Contains("Added", await envRefs.ManageAgentEnvRefsAsync("agent2", "add", Key));
        Assert.Equal([Key], await DbAsync(db => db.AgentEnvRefs.Select(r => r.EnvKeyName).ToListAsync()));
    }

    // ── faults ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task AStateFault_AfterTheClaim_Is503_SaysWhatWasSaved_AndWithdrawsTheState()
    {
        var (requestId, token) = await MintAsync();
        var writer = _host.Services.GetRequiredService<SecretProxyStateWriter>();
        Assert.Null(await writer.WriteAsync());
        writer.ReplaceFile = (_, _) => throw new IOException("synthetic");

        var response = await PostAsync(Redeem, new { token, value = Value });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        var body = await SignInHost.JsonAsync(response);
        Assert.Equal((true, false, false), (body.GetProperty("bindingSaved").GetBoolean(), body.GetProperty("valueSaved").GetBoolean(), body.GetProperty("enforced").GetBoolean()));
        Assert.False(File.Exists(StatePath));
        Assert.False(EnvFile.ReadOrThrow(EnvPath).ContainsKey(Key));
        Assert.Equal("failed", Status(requestId));
        Assert.Equal(HttpStatusCode.NotFound, (await PostAsync(Redeem, new { token, value = Value })).StatusCode);
    }

    [Fact]
    public async Task AnEnvWriteFault_AfterTheBindingCommitted_Is503_AndNothingIsDeliveredPlainly()
    {
        var (_, token) = await MintAsync();
        Directory.CreateDirectory(EnvPath + ".tmp"); // the rewrite's temporary file cannot be created

        var response = await PostAsync(Redeem, new { token, value = Value });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        var body = await SignInHost.JsonAsync(response);
        Assert.Equal((true, false, false), (body.GetProperty("bindingSaved").GetBoolean(), body.GetProperty("valueSaved").GetBoolean(), body.GetProperty("enforced").GetBoolean()));
        Assert.DoesNotContain(Value, File.ReadAllText(EnvPath));
        // The key is bound, so no provision delivers it as a plain value.
        Assert.Equal(1, await DbAsync(db => db.SecretBindings.CountAsync(b => b.EnvKeyName == Key)));
    }

    [Fact]
    public async Task AnUnreadableDatabase_IsNotEmpty_TheLinkStaysUnused()
    {
        var (requestId, token) = await MintAsync();
        await DbAsync(db => db.Database.ExecuteSqlRawAsync($"DROP TABLE {db.Model.FindEntityType(typeof(SecretBinding))!.GetTableName()}"));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await PostAsync(Redeem, new { token, value = Value })).StatusCode);
        Assert.False(EnvFile.ReadOrThrow(EnvPath).ContainsKey(Key));
        Assert.Equal("pending", Status(requestId));
    }

    // ── around it ────────────────────────────────────────────────────────────

    [Fact]
    public async Task AnIntakeBinding_IsNotDeleted_WhileItsValueExists_EvenWithAllowPlainDelivery()
    {
        var (_, token) = await MintAsync();
        Assert.Equal(HttpStatusCode.Created, (await PostAsync(Redeem, new { token, value = Value })).StatusCode);

        foreach (var query in new[] { "", "?allowPlainDelivery=true" })
        {
            var response = await _host.SendAsync(HttpMethod.Delete, $"/api/secret-bindings/{Key}{query}", bearer: SignInHost.ServiceToken);
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            Assert.Contains("secret_intake_binding_in_use", await response.Content.ReadAsStringAsync());
        }
        Assert.Equal(1, await DbAsync(db => db.SecretBindings.CountAsync()));
    }

    [Fact]
    public void TheConfigApi_NeverReadsOrWritesAnIntakeKey()
    {
        Assert.True(ConfigService.IsDenylisted(Key));
        Assert.True(ConfigService.IsDenylisted("fleet_secret_intake_example"));
        Assert.False(ConfigService.IsDenylisted("FLEET_SECRET_INTAKEX"));
    }
}
