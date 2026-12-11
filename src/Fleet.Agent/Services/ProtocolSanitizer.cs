using System.Text.RegularExpressions;
using Fleet.Protocol;
using Fleet.Shared;

namespace Fleet.Agent.Services;

/// <summary>
/// Strips runtime control markers and local paths from every client-bound text field (D12).
///
/// These markers are part of the Telegram contract, not user content, and several carry local
/// filesystem paths. <c>[IMAGE:…]</c> and <c>[FILE:…]</c> in particular name files a client has no
/// way to fetch.
/// </summary>
public static partial class ProtocolSanitizer
{
    // AgentTransport strips these on the Telegram side; the event path strips them too, and
    // strips the [IMAGE:...] and [FILE:...] reference with them rather than merely detaching the
    // marker (#648). The relay callback is redacted by MediaMarkers.RedactForRelay instead, which
    // also removes the text the renderer sent as a caption.
    [GeneratedRegex(@"\[(?:IMAGE|FILE):[^\]]*\]", RegexOptions.IgnoreCase)]
    private static partial Regex MediaMarker();

    [GeneratedRegex(@"\[reply_to:\s*-?\d+\]", RegexOptions.IgnoreCase)]
    private static partial Regex ReplyToMarker();

    [GeneratedRegex(@"\[TASK_FAILED:[^\]]*\]", RegexOptions.IgnoreCase)]
    private static partial Regex TaskFailedMarker();

    /// <summary>
    /// Remove control markers and redact any occurrence of the configured attachment directory.
    /// </summary>
    /// <param name="text">Text destined for a client event.</param>
    /// <param name="attachmentDirectory">
    /// The configured attachment directory prefix, redacted wherever it appears. Optional because
    /// tests and non-Telegram callers may not have one configured.
    /// </param>
    public static string Sanitize(string? text, string? attachmentDirectory = null)
    {
        if (string.IsNullOrEmpty(text))
            return "";

        var result = MediaMarker().Replace(text, "");
        result = ReplyToMarker().Replace(result, "");
        result = TaskFailedMarker().Replace(result, "");

        if (!string.IsNullOrWhiteSpace(attachmentDirectory))
            result = result.Replace(attachmentDirectory, "[redacted]", StringComparison.OrdinalIgnoreCase);

        return result.Trim();
    }

    /// <summary>
    /// The relay callback's text (#648): no media marker, and none of the text the renderer took as
    /// a media caption, cut by the renderer's own segmentation and caption rule
    /// (<see cref="MediaMarkers.Split"/>) whether the media were sent or not. Other text is kept; a
    /// text without a marker is returned unchanged.
    /// </summary>
    /// <param name="rendered">
    /// The turn has a chat the renderer may send to. A headless turn (chat 0) processes no marker
    /// and takes no caption, so only the markers go.
    /// </param>
    internal static string RelayText(string text, bool rendered) => MediaMarkers.RedactForRelay(text, rendered);

    /// <summary>
    /// Sanitize and enforce a UTF-16 bound, reporting whether the text was cut.
    ///
    /// Truncation goes through the shared surrogate-safe helper rather than a local
    /// <c>Substring</c> loop — splitting a surrogate pair here has already been a shipped bug once
    /// in this codebase (D18).
    /// </summary>
    public static (string Text, bool Truncated) SanitizeAndBound(
        string? text, int maxChars, string? attachmentDirectory = null)
    {
        var sanitized = Sanitize(text, attachmentDirectory);
        if (sanitized.Length <= maxChars)
            return (sanitized, false);

        var cut = TextTruncation.SafeCutIndex(sanitized, maxChars);
        return (sanitized[..cut], true);
    }

    /// <summary>
    /// Bound a tool name. Only the NAME leaves the runtime — the Telegram path appends truncated
    /// tool ARGUMENTS to its progress string and that composite must never be reused here
    /// (Constraint 4).
    /// </summary>
    public static string BoundToolName(string? toolName)
    {
        if (string.IsNullOrEmpty(toolName))
            return "";
        if (toolName.Length <= ProtocolLimits.MaxToolNameChars)
            return toolName;
        var cut = TextTruncation.SafeCutIndex(toolName, ProtocolLimits.MaxToolNameChars);
        return toolName[..cut];
    }

    /// <summary>True when the text is the internal IDLE contract marker.</summary>
    public static bool IsIdleMarker(string? text) =>
        text is not null && text.Trim().Equals("IDLE", StringComparison.OrdinalIgnoreCase);
}
