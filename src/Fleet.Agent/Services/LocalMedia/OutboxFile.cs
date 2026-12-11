using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Fleet.Agent.Services.LocalMedia;

/// <summary>Pins the directory and reads only bounded snapshots of regular single-link files.</summary>
internal sealed class OutboxFile : IDisposable
{
    internal const int Limit = 8 * 1024 * 1024;
    internal const string DirectoryName = "agent-media-outbox";
    private const int AtCwd = -100;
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
            return OpenAt(Fd(_directory), name, NonBlocking | NoControllingTty, Confined);
        }
        finally
        {
            if (held) _directory.DangerousRelease();
        }
    }

    public void Dispose() => _directory.Dispose();
    private static IOException Refused() => new("outbox_refused");
    private static int Fd(SafeFileHandle handle) => handle.DangerousGetHandle().ToInt32();

    private static SafeFileHandle OpenAt(int fd, string name, ulong flags, ulong resolve)
    {
        var how = new OpenHow { Flags = flags | CloseOnExec, Resolve = resolve };
        var result = OpenAt2(437, fd, name, ref how, 24);
        return result < 0 ? throw Refused() : new SafeFileHandle((nint)result, ownsHandle: true);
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

internal static class MediaFormat
{
    internal static string? ContentType(string kind, string name, ReadOnlySpan<byte> data) =>
        (kind, Path.GetExtension(name).ToLowerInvariant()) switch
        {
            ("photo" or "document", ".png") when Png(data) => "image/png",
            ("photo" or "document", ".jpg" or ".jpeg") when Jpeg(data) => "image/jpeg",
            ("video", ".mp4") when Mp4(data, 0, out _) => "video/mp4",
            ("audio", ".mp3") when Mp3(data) => "audio/mpeg",
            ("document", ".pdf") when Pdf(data) => "application/pdf",
            _ => null
        };

    private static bool Dimensions(uint width, uint height) =>
        width is > 0 and <= 10000 && height is > 0 and <= 10000 &&
        width + height <= 10000 && Math.Max(width, height) <= 20 * Math.Min(width, height);

    private static bool Png(ReadOnlySpan<byte> data)
    {
        if (data.Length < 33 || !data[..8].SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) ||
            U32(data[8..]) != 13 || !data.Slice(12, 4).SequenceEqual("IHDR"u8) ||
            !Dimensions(U32(data[16..]), U32(data[20..])) || !PngDepth(data[24], data[25]) || data[26] != 0 || data[27] != 0 || data[28] > 1)
            return false;

        var pixels = false;
        data = data[33..];
        while (data.Length >= 12)
        {
            var size = U32(data);
            if (size > data.Length - 12) return false;
            var tag = data.Slice(4, 4);
            if (tag.SequenceEqual("IEND"u8)) return pixels && size == 0 && data.Length == 12;
            if (tag.SequenceEqual("IHDR"u8)) return false;
            pixels |= tag.SequenceEqual("IDAT"u8) && size > 0;
            data = data[(12 + (int)size)..];
        }
        return false;
    }

    private static bool PngDepth(byte depth, byte color) => color switch
    {
        0 => depth is 1 or 2 or 4 or 8 or 16,
        2 or 4 or 6 => depth is 8 or 16,
        3 => depth is 1 or 2 or 4 or 8,
        _ => false,
    };

    private static bool Jpeg(ReadOnlySpan<byte> data)
    {
        if (data.Length < 4 || U16(data) != 0xffd8 || U16(data[^2..]) != 0xffd9) return false;
        data = data[2..];
        var dimensions = false;
        while (data.Length >= 4 && data[0] == 0xff)
        {
            if (data[1] == 0xff) { data = data[1..]; continue; }
            var marker = data[1];
            var length = U16(data[2..]);
            if (length < 2 || length > data.Length - 2) return false;
            if (marker is >= 0xc0 and <= 0xcf and not (0xc4 or 0xc8 or 0xcc))
            {
                if (length < 11 || data[9] == 0 || length != 8 + 3 * data[9] ||
                    !Dimensions(U16(data[7..]), U16(data[5..]))) return false;
                dimensions = true;
            }
            if (marker == 0xda) return dimensions && length >= 8 && data.Length > length + 4;
            if (marker is 0 or 0xd8 or 0xd9 or >= 0xd0 and <= 0xd7) return false;
            data = data[(2 + length)..];
        }
        return false;
    }

    // Only descend the moov/trak/mdia chain. Unknown boxes are skipped by their checked size.
    private static bool Mp4(ReadOnlySpan<byte> data, int level, out bool video)
    {
        video = false;
        var brand = false;
        var payload = false;
        while (!data.IsEmpty)
        {
            if (data.Length < 8) return false;
            ulong size = U32(data);
            var tag = data.Slice(4, 4);
            var header = 8;
            if (size == 1)
            {
                if (data.Length < 16) return false;
                header = 16;
                size = BinaryPrimitives.ReadUInt64BigEndian(data[8..]);
            }
            else if (size == 0) size = (ulong)data.Length;
            if (size < (ulong)header || size > (ulong)data.Length) return false;
            var body = data[header..(int)size];
            if ((level == 0 && tag.SequenceEqual("moov"u8)) ||
                (level == 1 && tag.SequenceEqual("trak"u8)) ||
                (level == 2 && tag.SequenceEqual("mdia"u8)))
            {
                if (!Mp4(body, level + 1, out var found)) return false;
                video |= found;
            }
            if (level == 3 && tag.SequenceEqual("hdlr"u8))
            {
                if (body.Length < 24 || body[0] != 0) return false;
                video |= body.Slice(8, 4).SequenceEqual("vide"u8);
            }
            brand |= level == 0 && tag.SequenceEqual("ftyp"u8) && body.Length >= 8 && body.Length % 4 == 0;
            payload |= level == 0 && tag.SequenceEqual("mdat"u8) && !body.IsEmpty;
            data = data[(int)size..];
        }
        return level != 0 || brand && payload && video;
    }

    private static bool Mp3(ReadOnlySpan<byte> data)
    {
        if (data.StartsWith("ID3"u8))
        {
            if (data.Length < 10 || data[3] is < 2 or > 4 ||
                ((data[6] | data[7] | data[8] | data[9]) & 0x80) != 0) return false;
            var size = 10 + (data[6] << 21 | data[7] << 14 | data[8] << 7 | data[9]);
            if (data[3] == 4 && (data[5] & 0x10) != 0) size += 10;
            if (size > data.Length) return false;
            data = data[size..];
        }
        var first = FrameLength(data, out var format);
        return first > 0 && first <= data.Length && FrameLength(data[first..], out var next) is var second &&
            second > 0 && second <= data.Length - first && format == next;
    }

    private static int FrameLength(ReadOnlySpan<byte> data, out uint format)
    {
        format = 0;
        if (data.Length < 4) return 0;
        var h = U32(data);
        var version = (h >> 19) & 3;
        var rateIndex = (int)((h >> 10) & 3);
        var bitIndex = (int)((h >> 12) & 15);
        if ((h & 0xffe60000) != 0xffe20000 || version == 1 || rateIndex == 3 || bitIndex is 0 or 15 || (h & 3) == 2)
            return 0;
        ReadOnlySpan<int> rates = [44100, 48000, 32000];
        ReadOnlySpan<int> v1 = [0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320];
        ReadOnlySpan<int> v2 = [0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160];
        var rate = rates[rateIndex] / (version == 3 ? 1 : version == 2 ? 2 : 4);
        format = h & 0x00180c00;
        return (version == 3 ? 144000 * v1[bitIndex] : 72000 * v2[bitIndex]) / rate + (int)((h >> 9) & 1);
    }

    private static bool Pdf(ReadOnlySpan<byte> data)
    {
        if (data.Length < 14 || !data.StartsWith("%PDF-"u8) ||
            data[5] is not ((byte)'1' or (byte)'2') || data[6] != '.' ||
            data[7] is < (byte)'0' or > (byte)'9' || data[8] is not (10 or 13)) return false;
        while (!data.IsEmpty && data[^1] is 0 or 9 or 10 or 12 or 13 or 32) data = data[..^1];
        return data.EndsWith("%%EOF"u8) && data.Length > 5 && data[^6] is 10 or 13;
    }

    private static uint U32(ReadOnlySpan<byte> value) => BinaryPrimitives.ReadUInt32BigEndian(value);
    private static ushort U16(ReadOnlySpan<byte> value) => BinaryPrimitives.ReadUInt16BigEndian(value);
}
