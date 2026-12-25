namespace Fleet.Agent.Interfaces;

/// <summary>
/// Which local files a reply's <c>[VIDEO:/path]</c> and <c>[FILE:/path]</c> markers may upload (#843).
/// </summary>
/// <remarks>
/// <para>
/// Unlike a photo upload, which Telegram refuses for anything but an image, a video or document
/// upload accepts any bytes. A marker is text the model wrote, and a prompt-injected model can name
/// any path, so the file is confined: its real path — every symbolic link along it resolved, not
/// only the last — must be a regular file inside the agent's working directory or the temp
/// directory, and between one byte and the Bot API's 50 MiB upload limit.
/// </para>
/// <para>
/// The caller uploads the resolved path it is given, never the path the marker named, so what is
/// checked is what is sent.
/// </para>
/// </remarks>
internal static class LocalReplyFile
{
    /// <summary>The Bot API's multipart upload limit for a bot not on a local Bot API server.</summary>
    public const long MaxUploadBytes = 52_428_800;

    // Deeper than any honest chain of links; a loop ends here instead of recursing forever.
    private const int MaxLinkDepth = 32;

    /// <summary>
    /// The real path of a file a reply may upload, or null with <paramref name="refusal"/> saying why
    /// not. The refusal is for the agent's own log; the chat is told a fixed sentence instead.
    /// </summary>
    public static string? Resolve(string path, IEnumerable<string> allowedRoots, out string refusal)
    {
        if (!Path.IsPathFullyQualified(path))
        {
            refusal = "not an absolute path";
            return null;
        }

        var real = RealPath(path);
        if (real is null)
        {
            refusal = "missing, or a link that cannot be resolved";
            return null;
        }

        var roots = allowedRoots
            .Where(root => !string.IsNullOrWhiteSpace(root) && Path.IsPathFullyQualified(root))
            .Select(root => RealPath(root))
            .OfType<string>();
        if (!roots.Any(root => IsInside(real, root)))
        {
            refusal = "outside the working and temp directories";
            return null;
        }

        var file = new FileInfo(real);
        if (!file.Exists)
        {
            refusal = "not a regular file";
            return null;
        }
        if (file.Length == 0)
        {
            refusal = "empty";
            return null;
        }
        if (file.Length > MaxUploadBytes)
        {
            refusal = "over the 50 MiB upload limit";
            return null;
        }

        refusal = "";
        return real;
    }

    /// <summary>Strictly below <paramref name="root"/>: the root itself is a directory, not a file.</summary>
    private static bool IsInside(string path, string root)
    {
        var prefix = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        return path.Length > prefix.Length && path.StartsWith(prefix, StringComparison.Ordinal);
    }

    /// <summary>
    /// <paramref name="fullPath"/> with every symbolic link along it resolved, as the operating
    /// system walks it, or null when a component does not exist, a link cannot be resolved, or
    /// links nest past <see cref="MaxLinkDepth"/>.
    /// </summary>
    /// <remarks>
    /// Components are taken in order, and <c>..</c> is the parent of what has been resolved so far,
    /// never a textual step back: in <c>current/../report.pdf</c>, with <c>current</c> a link to
    /// <c>nested/sub</c>, the file is <c>nested/report.pdf</c>. Collapsing <c>..</c> first, as
    /// <see cref="Path.GetFullPath(string)"/> does, would pick another file of the same name.
    /// </remarks>
    internal static string? RealPath(string fullPath, int depth = 0)
    {
        if (depth > MaxLinkDepth || !Path.IsPathFullyQualified(fullPath)) return null;

        var root = Path.GetPathRoot(fullPath);
        if (string.IsNullOrEmpty(root)) return null;

        // Always a real path: a directory reached with every link along it resolved.
        var current = root;
        foreach (var part in fullPath[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            // Only a directory has components below it: regular.pdf/../sibling.pdf is ENOTDIR to
            // the system, so it resolves to nothing here, never to sibling.pdf.
            if (!Directory.Exists(current)) return null;
            if (part == ".") continue;
            if (part == "..")
            {
                current = Path.GetDirectoryName(current) ?? root;
                continue;
            }

            var next = Path.Join(current, part);
            string? target;
            try
            {
                target = new FileInfo(next).LinkTarget;
            }
            catch (IOException)
            {
                return null;
            }
            catch (UnauthorizedAccessException)
            {
                return null;
            }

            if (target is not null)
            {
                // A relative link is relative to the directory that holds it, and is walked the same way.
                var resolved = RealPath(Path.IsPathRooted(target) ? target : Path.Join(current, target), depth + 1);
                if (resolved is null) return null;
                current = resolved;
            }
            else
            {
                if (!File.Exists(next) && !Directory.Exists(next)) return null;
                current = next;
            }
        }
        // A trailing separator names a directory, as it does to the system: report.pdf/ is not the file.
        if (fullPath.EndsWith(Path.DirectorySeparatorChar) && !Directory.Exists(current)) return null;
        return current;
    }
}
