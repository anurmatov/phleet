using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Fleet.Agent.Configuration;
using Fleet.Shared;
using Microsoft.Extensions.Options;
using Microsoft.Win32.SafeHandles;

namespace Fleet.Agent.Services;

/// <summary>
/// The private outbox the reply renderer reads <c>[IMAGE:]</c> and <c>[FILE:]</c> media from (#648):
/// <c>/dev/shm/agent-media-outbox</c> on the container's own tmpfs, one bounded snapshot per marker.
/// </summary>
/// <remarks>
/// Usable only with Docker's private-IPC proof (<see cref="LocalMediaProvisioning.PrivateShmVariable"/>
/// = <c>1</c>) and a well-formed own bot token; otherwise every read is refused and no request is made.
/// The descriptor checks are the ones the retired <c>send_media</c> tool used: <c>openat2</c> without
/// symlinks or mount crossings, a verified separate tmpfs, a 0700 directory owned by this user, a
/// regular single-link file, and an 8 MiB snapshot that is validated and uploaded as read, never
/// reopened by name.
/// </remarks>
public sealed class TelegramMediaOutbox
{
    internal const int Limit = OutboxFile.Limit;
    internal const string DirectoryName = OutboxFile.DirectoryName;

    /// <summary>The one path prefix a marker may name besides a bare basename.</summary>
    internal const string ContainerPrefix = "/dev/shm/" + DirectoryName + "/";

    private readonly bool _enabled;
    private readonly string _child;
    private readonly Action? _opened;

    public TelegramMediaOutbox(IOptions<TelegramOptions> telegram)
        : this(Environment.GetEnvironmentVariable(LocalMediaProvisioning.PrivateShmVariable) == "1" &&
               IsBotToken(telegram.Value.BotToken), DirectoryName)
    {
        // The model stages files here, so the directory exists (0700, this user) before any turn.
        TryPrepare();
    }

    /// <summary>
    /// Tests: <paramref name="child"/> is a unique directory on the same verified tmpfs, and
    /// <paramref name="opened"/> runs after the file descriptor is open and checked.
    /// </summary>
    internal TelegramMediaOutbox(bool enabled, string child, Action? opened = null)
    {
        _enabled = enabled;
        _child = child;
        _opened = opened;
    }

    /// <summary>False without the private-IPC proof or an own bot: every read is refused.</summary>
    internal bool Enabled => _enabled;

    /// <summary><see cref="ContainerPrefix"/> in production; the test child's prefix in tests.</summary>
    internal string Prefix => "/dev/shm/" + _child + "/";

    internal static bool IsBasename(string? name) => OutboxFile.IsBasename(name);

    /// <summary>The shape of a Telegram bot token. Path delimiters and escapes never pass.</summary>
    internal static bool IsBotToken(string? token) =>
        token is not null &&
        Regex.IsMatch(token, @"\A[1-9][0-9]{0,18}:[A-Za-z0-9_-]{20,128}\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking) &&
        long.TryParse(token.AsSpan(0, token.IndexOf(':')), NumberStyles.None, CultureInfo.InvariantCulture, out _);

    /// <summary>Creates and verifies the outbox directory. Never throws.</summary>
    internal bool TryPrepare()
    {
        if (!_enabled) return false;
        try
        {
            using var outbox = OutboxFile.Open(_child);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// One bounded snapshot of <paramref name="name"/>, a basename. Never throws: a missing file is
    /// <see cref="OutboxReadStatus.Missing"/>, anything else that is not a usable snapshot is
    /// <see cref="OutboxReadStatus.Refused"/>.
    /// </summary>
    internal OutboxRead Read(string name, CancellationToken ct)
    {
        if (!_enabled || !IsBasename(name)) return OutboxRead.Refused;
        try
        {
            using var outbox = OutboxFile.Open(_child);
            return new OutboxRead(OutboxReadStatus.Snapshot, outbox.Read(name, ct, _opened));
        }
        catch (FileNotFoundException)
        {
            return OutboxRead.Missing;
        }
        catch (Exception)
        {
            return OutboxRead.Refused;
        }
    }
}

internal enum OutboxReadStatus { Snapshot, Missing, Refused }

/// <summary>What one read gave: the snapshot bytes, or why there are none.</summary>
internal readonly record struct OutboxRead(OutboxReadStatus Status, byte[]? Bytes)
{
    internal static OutboxRead Missing => new(OutboxReadStatus.Missing, null);
    internal static OutboxRead Refused => new(OutboxReadStatus.Refused, null);
}

/// <summary>Pins the directory and reads only bounded snapshots of regular single-link files.</summary>
internal sealed class OutboxFile : IDisposable
{
    internal const int Limit = 8 * 1024 * 1024;
    internal const string DirectoryName = "agent-media-outbox";
    private const int AtCwd = -100;
    private const int NoEntry = 2; // ENOENT
    private const ulong CloseOnExec = 0x80000, NonBlocking = 0x800, NoControllingTty = 0x100;
    private const ulong NoSymlinks = 0x04, Confined = 0x01 | NoSymlinks | 0x08;
    private const uint Type = 1, Mode = 2, Links = 4, Owner = 8, MountId = 0x1000;
    private readonly SafeFileHandle _directory;

    private OutboxFile(SafeFileHandle directory) => _directory = directory;

    internal static OutboxFile Open(string child = DirectoryName)
    {
        if (!IsBasename(child) || !OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture is not (Architecture.X64 or Architecture.Arm64))
            throw Refused();
        var dir = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? 0x4000UL : 0x10000UL;
        using var dev = OpenAt(AtCwd, "/dev", dir, NoSymlinks);
        using var parent = OpenAt(Fd(dev), "shm", dir, NoSymlinks | 0x08);
        // Docker supplies a separate tmpfs here; a directory on /dev's mount is not that tmpfs.
        if (Stat(dev, MountId).Mount == Stat(parent, MountId).Mount ||
            StatFs(Fd(parent), out var fs) != 0 || fs.Type != 0x01021994)
            throw Refused();
        if (MkdirAt(Fd(parent), child, 0x1c0) != 0 && Marshal.GetLastPInvokeError() != 17 /* EEXIST */)
            throw Refused();
        var outbox = OpenAt(Fd(parent), child, dir, Confined);
        try
        {
            var state = Stat(outbox, Type | Mode | Owner);
            if (state.Mode != (0x4000 | 0x1c0) || state.Uid != GetEuid())
                throw Refused();
            return new(outbox);
        }
        catch
        {
            outbox.Dispose();
            throw;
        }
    }

    internal static bool IsBasename(string? name) =>
        name is { Length: > 0 and <= 128 } && char.IsAsciiLetterOrDigit(name[0]) &&
        name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    internal byte[] Read(string name, CancellationToken ct, Action? opened = null)
    {
        if (!IsBasename(name))
            throw Refused();
        ct.ThrowIfCancellationRequested();
        using var handle = OpenFile(name);
        var state = Stat(handle, Type | Links);
        if ((state.Mode & 0xf000) != 0x8000 || state.Links != 1)
            throw Refused();
        opened?.Invoke();
        using var stream = new FileStream(handle, FileAccess.Read);
        using var snapshot = new MemoryStream();
        var chunk = new byte[64 * 1024];
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var read = stream.Read(chunk, 0, (int)Math.Min(chunk.Length, Limit + 1 - snapshot.Length));
            if (read == 0)
                return snapshot.Length == 0 ? throw Refused() : snapshot.ToArray();
            if (read > Limit - snapshot.Length) throw Refused();
            snapshot.Write(chunk, 0, read);
        }
    }

    private SafeFileHandle OpenFile(string name)
    {
        var held = false;
        try
        {
            _directory.DangerousAddRef(ref held);
            // Only this open tells a file that is not there from one that is refused: the not-found
            // notice is the one the renderer has always sent. No path is carried either way.
            return OpenAt(Fd(_directory), name, NonBlocking | NoControllingTty, Confined, missing: true);
        }
        finally
        {
            if (held) _directory.DangerousRelease();
        }
    }

    public void Dispose() => _directory.Dispose();
    private static IOException Refused() => new("outbox_refused");
    private static int Fd(SafeFileHandle handle) => handle.DangerousGetHandle().ToInt32();

    private static SafeFileHandle OpenAt(int fd, string name, ulong flags, ulong resolve, bool missing = false)
    {
        var how = new OpenHow { Flags = flags | CloseOnExec, Resolve = resolve };
        var result = OpenAt2(437, fd, name, ref how, 24);
        if (result >= 0) return new SafeFileHandle((nint)result, ownsHandle: true);
        throw missing && Marshal.GetLastPInvokeError() == NoEntry ? new FileNotFoundException("outbox_missing") : Refused();
    }

    private static Statx Stat(SafeFileHandle fd, uint mask) =>
        StatxCall(Fd(fd), "", 0x1000 /* AT_EMPTY_PATH */, mask, out var info) == 0 && (info.Mask & mask) == mask
            ? info : throw Refused();

    [StructLayout(LayoutKind.Sequential)]
    private struct OpenHow { public ulong Flags, Mode, Resolve; }

    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct Statx
    {
        [FieldOffset(0)] public uint Mask;
        [FieldOffset(16)] public uint Links;
        [FieldOffset(20)] public uint Uid;
        [FieldOffset(28)] public ushort Mode;
        [FieldOffset(144)] public ulong Mount;
    }

    [StructLayout(LayoutKind.Explicit, Size = 128)]
    private struct StatFsData { [FieldOffset(0)] public long Type; }

    [DllImport("libc", EntryPoint = "syscall", SetLastError = true)]
    private static extern long OpenAt2(long syscall, int fd, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, ref OpenHow how, nuint size);
    [DllImport("libc", EntryPoint = "statx")]
    private static extern int StatxCall(int fd, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mask, out Statx stat);
    [DllImport("libc", EntryPoint = "fstatfs")]
    private static extern int StatFs(int fd, out StatFsData data);
    [DllImport("libc", EntryPoint = "mkdirat", SetLastError = true)]
    private static extern int MkdirAt(int fd, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, uint mode);
    [DllImport("libc", EntryPoint = "geteuid")]
    private static extern uint GetEuid();
}
