using System.Globalization;
using System.Text.RegularExpressions;
using Fleet.Agent.Interfaces;

namespace Fleet.Agent.Services;

/// <summary>
/// The reply media markers (#648): <c>[IMAGE:&lt;ref&gt;]</c> and <c>[FILE:&lt;ref&gt;]</c>, each with
/// one optional terminal <c> chat_id=&lt;decimal&gt;</c>. One segmentation and one caption rule,
/// used by the renderer to send and by the relay callback to redact, so the two can never disagree
/// about which text was a caption.
/// </summary>
internal static class MediaMarkers
{
    /// <summary>Case-sensitive, like <c>[IMAGE:]</c> always was. A marker never spans a line.</summary>
    private static readonly Regex Pattern = new(@"\[(IMAGE|FILE):(.+?)\]", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private const string ChatSuffix = "chat_id=";

    /// <summary>|chat id| below 2^52: excludes overflow and the agent's reserved conversation band.</summary>
    private const long ChatIdBound = 1L << 52;

    internal const string Photo = "photo", Video = "video", Audio = "audio", Document = "document";

    /// <summary>One marker where it stands in the text, and the caption the renderer gives it.</summary>
    /// <param name="CaptionText">The text segment taken as the caption, or -1 for none.</param>
    internal sealed record Slot(bool IsFile, string Content, bool Explicit, string? Caption, int CaptionText);

    /// <summary>
    /// A text cut at its markers: <see cref="Texts"/> has one more entry than <see cref="Markers"/>,
    /// and marker k stands between text k and text k + 1.
    /// </summary>
    internal sealed class Layout(IReadOnlyList<string> texts, IReadOnlyList<Slot> markers, bool[] blank, bool[] caption)
    {
        internal IReadOnlyList<string> Texts { get; } = texts;
        internal IReadOnlyList<Slot> Markers { get; } = markers;

        /// <summary>Text k is not sent as a message: the marker before it took it as its caption.</summary>
        internal bool IsBlank(int text) => blank[text];

        /// <summary>Text k was taken as a caption, by the marker before or after it.</summary>
        internal bool IsCaption(int text) => caption[text];
    }

    /// <summary>What one marker asks for, or the outcome code it is refused with before any request.</summary>
    internal sealed record Request(string? Kind, string? FileName, long? ChatId, bool Explicit, string? Fault);

    internal static bool Contains(string? text) => !string.IsNullOrEmpty(text) && Pattern.IsMatch(text);

    /// <summary>Every marker in <paramref name="text"/>, recognised or not as a request.</summary>
    internal static MatchCollection Matches(string text) => Pattern.Matches(text);

    /// <summary>
    /// The renderer's segmentation and caption selection, unchanged for <c>[IMAGE:]</c>: a marker
    /// without <c>chat_id=</c> takes the trimmed text before it, or when that is empty the trimmed
    /// text after it (which is then not sent again). A marker with <c>chat_id=</c>, well-formed or
    /// not, takes no caption.
    /// </summary>
    internal static Layout Split(string text)
    {
        var texts = new List<string>();
        var raw = new List<(bool IsFile, string Content)>();
        var at = 0;
        foreach (Match match in Pattern.Matches(text))
        {
            texts.Add(text[at..match.Index]);
            raw.Add((match.Groups[1].Value == "FILE", match.Groups[2].Value));
            at = match.Index + match.Length;
        }
        texts.Add(text[at..]);

        var blank = new bool[texts.Count];
        var caption = new bool[texts.Count];
        var slots = new List<Slot>(raw.Count);
        for (var k = 0; k < raw.Count; k++)
        {
            var (isFile, content) = raw[k];
            var isExplicit = content.Contains(ChatSuffix, StringComparison.OrdinalIgnoreCase);
            if (isExplicit)
            {
                slots.Add(new Slot(isFile, content, true, null, -1));
                continue;
            }

            var before = blank[k] ? "" : texts[k].Trim();
            if (before.Length > 0)
            {
                caption[k] = true;
                slots.Add(new Slot(isFile, content, false, before, k));
            }
            else if (texts[k + 1].Trim() is { Length: > 0 } after)
            {
                caption[k + 1] = true;
                blank[k + 1] = true;
                slots.Add(new Slot(isFile, content, false, after, k + 1));
            }
            else
            {
                slots.Add(new Slot(isFile, content, false, null, -1));
            }
        }
        return new Layout(texts, slots, blank, caption);
    }

    /// <summary>
    /// The relay callback's text (#648): every marker removed and, when the renderer processed the
    /// markers (<paramref name="rendered"/>: the turn has a Telegram chat), every segment it took as
    /// a caption, sent or not. Text without a marker comes back unchanged. Never throws.
    /// </summary>
    internal static string RedactForRelay(string text, bool rendered)
    {
        if (!Contains(text)) return text;
        try
        {
            if (!rendered)
                return Pattern.Replace(text, "").Trim();

            // The renderer's first step, so its segments are the ones cut here.
            var layout = Split(AgentTransport.ExtractReplyToToken(text).text);
            return string.Join("\n", layout.Texts
                .Where((_, k) => !layout.IsCaption(k))
                .Select(t => t.Trim())
                .Where(t => t.Length > 0));
        }
        catch (Exception)
        {
            // Nothing of a text that could not be cut leaves the agent: no marker, no caption.
            return "";
        }
    }

    /// <summary>
    /// Parses one marker's content: <c>&lt;ref&gt;</c> is a basename or exactly
    /// <paramref name="outboxPrefix"/> plus a basename; the extension picks the kind. A malformed,
    /// repeated, zero, overflowing or reserved <c>chat_id</c> is <c>invalid_request</c> and never
    /// falls back to the bound chat; any other path or extension is <c>invalid_media</c>.
    /// </summary>
    internal static Request Parse(bool isFile, string content, string outboxPrefix)
    {
        var body = content.Trim();
        long? chatId = null;
        var at = body.IndexOf(ChatSuffix, StringComparison.OrdinalIgnoreCase);
        var isExplicit = at >= 0;
        if (isExplicit)
        {
            // Exactly one space before the one suffix, and nothing after its digits.
            if (body.LastIndexOf(ChatSuffix, StringComparison.OrdinalIgnoreCase) != at ||
                at < 2 || body[at - 1] != ' ' || char.IsWhiteSpace(body[at - 2]) ||
                string.CompareOrdinal(body, at, ChatSuffix, 0, ChatSuffix.Length) != 0 ||
                !TryChatId(body[(at + ChatSuffix.Length)..], out var chat))
                return new Request(null, null, null, true, TelegramMediaClient.InvalidRequest);
            chatId = chat;
            body = body[..(at - 1)];
        }

        string? name = null;
        if (TelegramMediaOutbox.IsBasename(body))
            name = body;
        else if (body.StartsWith(outboxPrefix, StringComparison.Ordinal) &&
                 TelegramMediaOutbox.IsBasename(body[outboxPrefix.Length..]))
            name = body[outboxPrefix.Length..];
        if (name is null)
            return new Request(null, null, chatId, isExplicit, TelegramMediaClient.InvalidMedia);

        var kind = KindOf(isFile, Path.GetExtension(name).ToLowerInvariant());
        return kind is null
            ? new Request(null, null, chatId, isExplicit, TelegramMediaClient.InvalidMedia)
            : new Request(kind, name, chatId, isExplicit, null);
    }

    private static string? KindOf(bool isFile, string extension) => (isFile, extension) switch
    {
        (false, ".png" or ".jpg" or ".jpeg") => Photo,
        (true, ".mp4") => Video,
        (true, ".mp3") => Audio,
        (true, ".pdf" or ".png" or ".jpg" or ".jpeg") => Document,
        _ => null,
    };

    /// <summary>
    /// The chat id rule both ends share: ASCII decimal with an optional leading '-', no '+' or
    /// whitespace, an int64, non-zero and |id| &lt; 2^52.
    /// </summary>
    internal static bool TryChatId(string text, out long chatId)
    {
        chatId = 0;
        if (text.Length == 0) return false;
        var digits = text.AsSpan(text[0] == '-' ? 1 : 0);
        if (digits.IsEmpty) return false;
        foreach (var c in digits)
            if (!char.IsAsciiDigit(c)) return false;
        return long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out chatId) &&
            IsValidChatId(chatId);
    }

    /// <remarks>
    /// The bound alone excludes the reserved conversation band, [2^56, 2^56 + 2^32), so no
    /// reserved-key check is needed here (the transport's render-path guards stay the only ones).
    /// </remarks>
    internal static bool IsValidChatId(long chatId) => chatId != 0 && chatId > -ChatIdBound && chatId < ChatIdBound;
}
