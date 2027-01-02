using System.Security.Cryptography;
using Fleet.Conversations.Contracts;
using Microsoft.Extensions.Logging;

namespace Fleet.Conversations.Journal;

/// <summary>
/// The journal's object store on a local disk: one file per object, at its key below a root
/// directory that only Comms writes to.
/// </summary>
/// <remarks>
/// <para>
/// <b>An object is there whole or not at all.</b> A write goes to a file of its own in <c>.tmp</c>
/// below the root, so on the same file system, and is renamed to its key once it is complete and
/// flushed. Nothing lists, reads or deletes what is in <c>.tmp</c> as an object.
/// </para>
/// <para>
/// <b>The root is never created here.</b> A root that is gone is a disk that is not mounted: the
/// store is then not answering, like a bucket that is down. Making the directory again would turn
/// that into an empty store, in which every attachment is missing.
/// </para>
/// <para>
/// ⚠️ Nothing here logs a key, and the exceptions that leave do not carry the one the file system
/// threw: its message is the path, and the path is the key.
/// </para>
/// </remarks>
internal sealed class LocalFileJournalObjectStore : IJournalObjectStore
{
    private const string PendingDirectory = ".tmp";

    /// <summary>EROFS, on Linux and on macOS. .NET has no exception type of its own for it.</summary>
    private const int ReadOnlyFileSystem = 30;

    /// <summary>A pending file nobody has written to for this long belongs to a process that died.</summary>
    private static readonly TimeSpan PendingLifetime = TimeSpan.FromHours(1);

    private readonly string _root;
    private readonly ILogger _logger;

    public LocalFileJournalObjectStore(JournalMediaOptions options, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate(requireFields: true);

        _root = Path.GetFullPath(options.RootPath);
        _logger = logger;
    }

    public async Task<JournalObjectWriteResult> PutAsync(
        string objectKey, Stream body, long byteSize, string contentType,
        CancellationToken ct = default, long? contentLength = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(byteSize);

        var pendingName = NewPendingName();
        try
        {
            var path = PathFor(objectKey);
            var pending = Inside(pendingName);
            Directory.CreateDirectory(Path.GetDirectoryName(pending)!);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);

            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long size = 0;

            await using (var file = CreateFile(pending))
            {
                var buffer = new byte[81920];
                int read;
                while ((read = await body.ReadAsync(buffer, ct)) > 0)
                {
                    size += read;
                    if (size > byteSize) return JournalObjectWriteResult.Overflowed();

                    hash.AppendData(buffer, 0, read);
                    await file.WriteAsync(buffer.AsMemory(0, read), ct);
                }

                // Fewer bytes than declared is an upload that broke off, as it is for the S3 store, and
                // what is under the key stays.
                if (size != (contentLength ?? byteSize))
                    throw new EndOfStreamException("the body is not as long as declared");

                // Before the rename: after a power cut the key must not name a file without its bytes.
                file.Flush(flushToDisk: true);
            }

            // Both paths are looked at again: an upload takes as long as its sender does, and a link
            // can have taken the place of a directory meanwhile.
            ct.ThrowIfCancellationRequested();
            File.Move(Inside(pendingName), PathFor(objectKey), overwrite: true);
            return JournalObjectWriteResult.Written(Convert.ToHexStringLower(hash.GetHashAndReset()), size);
        }
        catch (Exception e) when (IsStorageFailure(e))
        {
            Log("write", e);
            return JournalObjectWriteResult.Failed();
        }
        finally
        {
            Discard(pendingName);
        }
    }

    public Task<JournalObjectReadResult?> GetAsync(string objectKey, CancellationToken ct = default) =>
        AskAsync<JournalObjectReadResult?>("read", () =>
        {
            try
            {
                // Whoever is reading keeps the bytes they opened: a delete or a second write of the
                // key takes the name away from this file, not the file away from the reader.
                var content = new FileStream(PathFor(objectKey), new FileStreamOptions
                {
                    Share = FileShare.ReadWrite | FileShare.Delete,
                    Options = FileOptions.Asynchronous | FileOptions.SequentialScan,
                });
                return new JournalObjectReadResult { Content = content, ByteSize = content.Length };
            }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException && RootExists)
            {
                return null;
            }
        }, ct);

    public Task<bool> ExistsAsync(string objectKey, CancellationToken ct = default) =>
        AskAsync("head", () =>
        {
            try
            {
                // Not File.Exists: it answers false for a file it is not allowed to look at.
                return !File.GetAttributes(PathFor(objectKey)).HasFlag(FileAttributes.Directory);
            }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException && RootExists)
            {
                return false;
            }
        }, ct);

    public Task DeleteAsync(string objectKey, CancellationToken ct = default) =>
        AskAsync("delete", () =>
        {
            try
            {
                File.Delete(PathFor(objectKey));
            }
            catch (DirectoryNotFoundException) when (RootExists)
            {
            }

            return true;
        }, ct);

    public Task<IReadOnlyList<JournalObjectListing>> ListAsync(string prefix, CancellationToken ct = default) =>
        AskAsync<IReadOnlyList<JournalObjectListing>>("list", () =>
        {
            // Only the directory the prefix names is read. The root can be a whole volume, with
            // directories of its own that this account may not open.
            var slash = prefix.LastIndexOf('/');
            var directory = slash < 0 ? _root : PathFor(prefix[..slash]);
            if (slash >= 0 && !Directory.Exists(directory)) return [];

            var listed = new List<JournalObjectListing>();
            foreach (var file in new DirectoryInfo(directory).EnumerateFiles("*", new EnumerationOptions
            {
                RecurseSubdirectories = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
                // A directory that cannot be read fails the listing. Leaving it out would be a partial one.
                IgnoreInaccessible = false,
            }))
            {
                ct.ThrowIfCancellationRequested();

                // Anything that is not a key is not an object. The sweeper deletes what it finds
                // here, by key. A file that was deleted since has no time left to report.
                var key = Path.GetRelativePath(_root, file.FullName).Replace(Path.DirectorySeparatorChar, '/');
                if (!key.StartsWith(prefix, StringComparison.Ordinal) || !IsUsableKey(key) || !file.Exists) continue;

                listed.Add(new JournalObjectListing { Key = key, LastModified = file.LastWriteTimeUtc });
            }

            return listed;
        }, ct);

    /// <summary>
    /// Does with an empty file what an upload does: writes it in <c>.tmp</c> and renames it into the
    /// journal's own directory, under a name that is no key. Also clears what a process that died
    /// left in <c>.tmp</c>. A directory this account may not write to will
    /// not repair itself, so that is the operator's to fix; any other failure is a store that is not
    /// answering.
    /// </summary>
    public async Task<bool> ProbeAsync(CancellationToken ct = default)
    {
        try
        {
            await Task.Run(() =>
            {
                var pendingName = NewPendingName();
                var pending = Inside(pendingName);
                var directory = Directory.CreateDirectory(Path.GetDirectoryName(pending)!);

                foreach (var left in directory.EnumerateFiles())
                    if (left.LastWriteTimeUtc < DateTime.UtcNow - PendingLifetime) left.Delete();

                var published = Inside($"{JournalObjectKeys.Prefix}.{Path.GetFileName(pending)}");
                Directory.CreateDirectory(Path.GetDirectoryName(published)!);
                try
                {
                    CreateFile(pending).Dispose();
                    File.Move(pending, published);
                    File.Delete(published);
                }
                finally
                {
                    Discard(pendingName);
                }
            }, ct);
            return true;
        }
        catch (Exception e) when (e is UnauthorizedAccessException || e.HResult == ReadOnlyFileSystem)
        {
            throw new JournalProbeFailureException(code: "root_not_writable");
        }
        catch (Exception e) when (IsStorageFailure(e))
        {
            Log("probe", e);
            return false;
        }
    }

    /// <summary>
    /// There is no address at which a caller without credentials could ask, so nothing is asked over
    /// the network. The files themselves are readable by this account only.
    /// </summary>
    public Task<bool> ProbeAnonymousAsync(CancellationToken ct = default) => Task.FromResult(RootExists);

    private bool RootExists => Directory.Exists(_root);

    private async Task<T> AskAsync<T>(string operation, Func<T> work, CancellationToken ct)
    {
        try
        {
            return await Task.Run(work, ct);
        }
        catch (Exception e) when (IsStorageFailure(e))
        {
            Log(operation, e);
            throw new JournalObjectStoreUnavailableException();
        }
    }

    /// <summary>
    /// Names separated by single slashes, as the journal's own keys are. No name starts with a dot,
    /// which keeps out <c>..</c> and everything in <c>.tmp</c>; a backslash or a colon could be a
    /// separator or a drive.
    /// </summary>
    private static bool IsUsableKey(string key) =>
        key.Split('/').All(name => name.Length > 0 && name[0] != '.')
        && !key.Any(c => char.IsControl(c) || c is '\\' or ':');

    private string PathFor(string objectKey)
    {
        ArgumentNullException.ThrowIfNull(objectKey);
        if (!IsUsableKey(objectKey)) throw new ArgumentException("not a usable object key", nameof(objectKey));

        return Inside(objectKey);
    }

    private static string NewPendingName() => $"{PendingDirectory}/{Guid.NewGuid():N}";

    /// <summary>
    /// The path of a name below the root. The store makes no links, so one that is there was put
    /// there by someone else, and following it can lead out of the root.
    /// </summary>
    private string Inside(string name)
    {
        if (!RootExists) throw new DirectoryNotFoundException("the directory of the object store is gone");

        var path = _root;
        foreach (var part in name.Split('/'))
        {
            path = Path.Combine(path, part);
            if (new FileInfo(path).LinkTarget is not null)
                throw new IOException("a link is in the place of a file of the object store");
        }

        return path;
    }

    private static FileStream CreateFile(string path)
    {
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Options = FileOptions.Asynchronous,
        };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        return new FileStream(path, options);
    }

    /// <summary>
    /// Best effort: what stays behind here is cleared by a later probe. The path is looked at again,
    /// so that a link in the place of <c>.tmp</c> does not get somebody else's file deleted.
    /// </summary>
    private void Discard(string pendingName)
    {
        try
        {
            File.Delete(Inside(pendingName));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>A cancelled request is one too, as it is for the S3 store.</summary>
    private static bool IsStorageFailure(Exception e) =>
        e is IOException or UnauthorizedAccessException or OperationCanceledException;

    /// <summary>The type and the system's error number, such as 28 for a full disk. Never the message.</summary>
    private void Log(string operation, Exception e) =>
        _logger.LogWarning("journal object store directory failed a {Operation}: {Error} {Code}",
            operation, e.GetType().Name, e.HResult);
}
