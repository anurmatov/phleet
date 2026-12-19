using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Fleet.Orchestrator.Configuration;
using Fleet.Shared;
using Microsoft.Extensions.Hosting;

namespace Fleet.Orchestrator.Services;

internal sealed record ProviderReloginStatus(string Id, string Stage, string? Url = null, string? UserCode = null);

internal sealed partial class ProviderRelogin(
    DockerService docker, TemporalClientRegistry temporal, IConfiguration config, ILogger<ProviderRelogin> logger) : IHostedService
{
    private readonly object _gate = new();
    private readonly ProvisioningOptions _options = ProvisioningOptions.From(config);
    private Attempt? _attempt;
    private bool _ready;

    internal TimeSpan AttemptTimeout { get; init; } = TimeSpan.FromMinutes(10);
    internal Func<string, string?, string, CancellationToken, Task> PublishAsync { get; init; } = temporal.PublishReloginAsync;

    private string BaseDir => _options.RequireBaseDir();
    private string Scratch => Path.Combine(BaseDir, ".provider-relogin");
    private string ContainerName => "phleet-provider-relogin-" +
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(BaseDir)))[..24].ToLowerInvariant();

    private sealed class Attempt(string session, string provider, string? profile, TimeSpan timeout)
    {
        public string Session { get; } = session;
        public string Provider { get; } = provider;
        /// <summary>The named credential profile being logged in (#817), or null for the default.</summary>
        public string? Profile { get; } = profile;
        public ProviderReloginStatus Status { get; set; } = new(Guid.NewGuid().ToString("N"), "starting");
        public CancellationTokenSource Deadline { get; } = new(timeout);
        public TaskCompletionSource<string>? Code { get; set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task? Worker { get; set; }
        public bool Committing { get; set; }
    }

    public async Task StartAsync(CancellationToken ct)
    {
        // Existing deployments may not have provisioning or Docker. Keep other APIs available.
        try
        {
            if (!OperatingSystem.IsLinux() || string.IsNullOrWhiteSpace(_options.BaseDir)) return;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            await CleanAsync(timeout.Token);
            lock (_gate) _ready = true;
        }
        catch (Exception) { logger.LogWarning("Provider re-login cleanup failed; re-login is disabled."); }
    }

    public async Task StopAsync(CancellationToken ct)
    {
        Task? worker;
        lock (_gate)
        {
            _ready = false;
            worker = _attempt?.Worker;
            if (worker is { IsCompleted: false }) _attempt!.Deadline.Cancel();
        }
        if (worker is not null) await worker.WaitAsync(ct);
    }

    internal ProviderReloginStatus? Start(string session, string provider, string? profile = null)
    {
        if (profile is not null && !CredentialProfiles.IsValid(profile)) return null;
        lock (_gate)
        {
            if (!_ready || !config.GetValue<bool>("ProviderRelogin:Enabled") || _attempt?.Worker is { IsCompleted: false }) return null;
            _attempt?.Deadline.Dispose();
            var attempt = new Attempt(session, provider, profile, AttemptTimeout);
            _attempt = attempt;
            attempt.Worker = Task.Run(() => RunAsync(attempt));
            return attempt.Status;
        }
    }

    internal ProviderReloginStatus? Status(string session, string id)
    {
        lock (_gate) return Find(session, id)?.Status;
    }

    internal bool Submit(string session, string id, string? code)
    {
        if (code is not { Length: > 0 and <= 2048 } || code.Any(char.IsControl)
            || !string.Equals(code, code.Trim(), StringComparison.Ordinal)) return false;
        lock (_gate)
        {
            var a = Find(session, id);
            if (a?.Status.Stage != "paste" || a.Deadline.IsCancellationRequested || a.Code?.TrySetResult(code) != true)
                return false;
            a.Code = null;
            Set(a, "checking");
            return true;
        }
    }

    internal bool Cancel(string session, string id)
    {
        lock (_gate)
        {
            var a = Find(session, id);
            if (a is null || a.Committing || a.Worker is not { IsCompleted: false } || a.Deadline.IsCancellationRequested)
                return false;
            a.Deadline.Cancel();
            Set(a, "cancelled");
            return true;
        }
    }

    private Attempt? Find(string session, string id) => _attempt is { } a && a.Session == session && a.Status.Id == id ? a : null;
    private void Set(Attempt a, string stage, string? url = null, string? code = null)
    {
        lock (_gate)
            if (a.Status.Stage != "cancelled") a.Status = new(a.Status.Id, stage, url, code);
    }

    private async Task RunAsync(Attempt a)
    {
        var ct = a.Deadline.Token;
        var saved = false;
        try
        {
            var (argv, relative, destination) = a.Provider switch
            {
                "claude" => (new[] { "claude", "auth", "login" }, ".claude/.credentials.json", ProviderCredentialsInspector.ClaudeFileName),
                "codex" => (new[] { "codex", "login", "--device-auth" }, ".codex/auth.json", ProviderCredentialsInspector.CodexFileName),
                "gemini" => (new[] { "agy", "login", "--no-browser" }, ".gemini/antigravity-cli/antigravity-oauth-token", ProviderCredentialsInspector.GeminiFileName),
                _ => throw new ArgumentOutOfRangeException(),
            };
            if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
            Directory.CreateDirectory(Scratch, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            await docker.CreateProviderLoginAsync(ContainerName, _options.AgentImage, Scratch, argv, ct);
            using (var attached = await docker.AttachProviderLoginAsync(ContainerName, ct))
            {
                await using var stream = await attached.Content.ReadAsStreamAsync(ct);
                await docker.StartProviderLoginAsync(ContainerName, ct);
                await ReadTerminalAsync(a, stream, ct);
            }
            if (await docker.WaitProviderLoginAsync(ContainerName, ct) != 0) throw new InvalidOperationException();
            await docker.RemoveProviderLoginAsync(ContainerName, ct);

            // Never follow a file or directory symlink from the helper into the host state.
            var source = Scratch;
            foreach (var part in relative.Split('/'))
            {
                source = Path.Combine(source, part);
                if (File.GetAttributes(source).HasFlag(FileAttributes.ReparsePoint))
                    throw new InvalidOperationException();
            }
            var info = new FileInfo(source);
            if (info.Length is <= 0 or > 262_144) throw new InvalidOperationException();
            var inspected = a.Provider switch
            {
                "claude" => ProviderCredentialsInspector.InspectClaude(source, DateTime.UtcNow),
                "codex" => ProviderCredentialsInspector.InspectCodex(source, DateTime.UtcNow),
                _ => ProviderCredentialsInspector.InspectGemini(source, DateTime.UtcNow),
            };
            if (!inspected.Connected || inspected.Expired) throw new InvalidOperationException();
            var bytes = await File.ReadAllBytesAsync(source, ct);
            try
            {
                Directory.Delete(Scratch, recursive: true);
                await ProviderCredentialOrder.RunAsync(Path.Combine(BaseDir, "temporal-bridge"), a.Provider, next =>
                {
                    lock (_gate)
                    {
                        ct.ThrowIfCancellationRequested();
                        a.Committing = true;
                    }
                    if (a.Profile is null)
                        SaveCredential(Path.Combine(BaseDir, destination), bytes, next);
                    else
                        SaveProfileCredential(BaseDir, a.Provider, a.Profile, bytes, next);
                    return Task.FromResult(true);
                }, ct, a.Profile);
            }
            finally { Array.Clear(bytes); }
            saved = true;
            Set(a, "saved");
            await PublishAsync(a.Provider, a.Profile, $"provider-relogin-{a.Status.Id}", ct);
            Set(a, "broadcast");
        }
        catch (Exception)
        {
            lock (_gate)
            {
                if (a.Status.Stage != "cancelled")
                    Set(a, saved ? "publicationFailed" : ct.IsCancellationRequested ? "expired" : "failed");
            }
        }
        finally
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await CleanAsync(timeout.Token);
            }
            catch (Exception)
            {
                lock (_gate) _ready = false;
                logger.LogWarning("Provider re-login cleanup failed; re-login is disabled.");
            }
        }
    }

    internal static void SaveCredential(string path, byte[] bytes, Func<long> next)
    {
        // Open the existing file rather than replacing the inode bound into the bridge.
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) throw new InvalidOperationException();
        using var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
        if (file.Length > 262_144) throw new InvalidOperationException();
        var previous = new byte[file.Length];
        file.ReadExactly(previous);
        if (OperatingSystem.IsLinux()) File.SetUnixFileMode(file.SafeFileHandle, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        next();
        try { Write(bytes); }
        catch (IOException)
        {
            Write(previous);
            throw;
        }
        finally { Array.Clear(previous); }

        void Write(byte[] content)
        {
            file.Position = 0;
            file.Write(content);
            file.SetLength(content.Length);
            file.Flush(flushToDisk: true);
        }
    }

    /// <summary>
    /// Saves a named profile's login (#817) as <c>provider-profiles/&lt;provider&gt;/&lt;profile&gt;.json</c>:
    /// directories <c>0700</c>, the file <c>0600</c>, written to a temporary file and renamed into place
    /// (the bridge mounts the directory, not the file), never through a symlink.
    /// </summary>
    internal static void SaveProfileCredential(string baseDir, string provider, string profile, byte[] bytes, Func<long> next)
    {
        var root = Path.Combine(baseDir, CredentialProfiles.DirectoryName);
        var dir = Path.Combine(root, provider);
        var path = CredentialProfiles.PathUnder(root, provider, profile);
        PrivateDirectory(root);
        PrivateDirectory(dir);
        if (File.Exists(path) && new FileInfo(path).LinkTarget is not null) throw new InvalidOperationException();
        var tmp = Path.Combine(dir, $".{profile}.{Guid.NewGuid():N}.tmp");
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (OperatingSystem.IsLinux()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var file = new FileStream(tmp, options))
            {
                file.Write(bytes);
                file.Flush(flushToDisk: true);
            }
            next();
            File.Move(tmp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }

        static void PrivateDirectory(string path)
        {
            if (Directory.Exists(path) && new DirectoryInfo(path).LinkTarget is not null) throw new InvalidOperationException();
            if (OperatingSystem.IsLinux())
            {
                Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            else Directory.CreateDirectory(path);
        }
    }

    private async Task CleanAsync(CancellationToken ct)
    {
        try { await docker.RemoveProviderLoginAsync(ContainerName, ct); }
        finally { if (Directory.Exists(Scratch)) Directory.Delete(Scratch, recursive: true); }
    }

    private async Task ReadTerminalAsync(Attempt a, Stream stream, CancellationToken ct)
    {
        var buffer = new byte[4096];
        var prompt = new StringBuilder();
        var found = false;
        while (await stream.ReadAsync(buffer, ct) is var n && n > 0)
        {
            if (found) continue; // Drain, never retain or expose later output (including input echo).
            prompt.Append(Encoding.UTF8.GetString(buffer, 0, n));
            if (prompt.Length > 32768) throw new InvalidOperationException();
            var challenge = ParsePrompt(a.Provider, prompt.ToString());
            if (challenge is not { } ready) continue;
            found = true;
            prompt.Clear();
            ct.ThrowIfCancellationRequested();
            var pendingCode = a.Code;
            Set(a, ready.Code is null ? "paste" : "device", ready.Url, ready.Code);
            if (ready.Code is not null) continue;
            var code = await pendingCode!.Task.WaitAsync(ct);
            await stream.WriteAsync(Encoding.UTF8.GetBytes(code + "\n"), ct);
            await stream.FlushAsync(ct);
        }
        if (!found) throw new InvalidOperationException();
    }

    internal static (string Url, string? Code)? ParsePrompt(string provider, string output)
    {
        output = TerminalStyle().Replace(output, "");
        var host = provider switch
        {
            "claude" => "claude.com",
            "codex" => "auth.openai.com",
            "gemini" => "accounts.google.com",
            _ => "",
        };
        foreach (Match match in HttpsUrl().Matches(output))
        {
            if (!Uri.TryCreate(match.Value, UriKind.Absolute, out var url) || url.Host != host
                || !url.IsDefaultPort || url.UserInfo.Length != 0) continue;
            if (provider == "claude" && output.Contains("Paste code here if prompted", StringComparison.Ordinal)
                || provider == "gemini" && output.Contains("Paste the authorization code", StringComparison.Ordinal))
                return (match.Value, null);
            if (provider != "codex") continue;
            var code = DeviceCode().Match(output);
            if (code.Success) return (match.Value, code.Groups[1].Value);
        }
        return null;
    }

    [GeneratedRegex(@"\x1b\[[0-?]*[ -/]*[@-~]")]
    private static partial Regex TerminalStyle();
    [GeneratedRegex(@"https://[^\s\x00-\x1f]+")]
    private static partial Regex HttpsUrl();
    [GeneratedRegex(@"Enter this one-time code[^\r\n]*[\r\n]+[ \t]+([A-Z0-9]{4,6}-[A-Z0-9]{4,6})(?=\s)")]
    private static partial Regex DeviceCode();
}
