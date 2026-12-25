using System.Globalization;
using System.Text.RegularExpressions;

namespace Fleet.Agent.Models;

internal static partial class McpImageMarkers
{
    // Also recognize unresolved indices so they cannot leak as text or become file paths.
    [GeneratedRegex(@"\[IMAGE:mcp(?::([^\]\r\n]*))?\]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Marker();

    internal static string Strip(string text) => Marker().Replace(text, "");

    internal static IEnumerable<McpReplyImage> Resolve(string text, IReadOnlyList<McpReplyImage> images) =>
        ResolveReferences(text, images).Select(reference => reference.Image).OfType<McpReplyImage>();

    // Keep unresolved references and source positions for the client attachment path.
    internal static IEnumerable<(int Position, McpReplyImage? Image)> ResolveReferences(
        string text, IReadOnlyList<McpReplyImage> images)
    {
        var sent = new HashSet<int>();
        foreach (Match match in Marker().Matches(text))
        {
            var index = images.Count;
            if ((match.Groups[1].Success
                    && !int.TryParse(match.Groups[1].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out index))
                || index <= 0 || index > images.Count)
                yield return (match.Index, null);
            else if (sent.Add(index))
                yield return (match.Index, images[index - 1]);
        }
    }
}
