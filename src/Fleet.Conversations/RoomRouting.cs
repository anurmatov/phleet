using System.Text.RegularExpressions;
using Fleet.Protocol;

namespace Fleet.Conversations;

/// <summary>
/// Which of a room's agents a person's message is for (#877). Only what people write is ever asked
/// about here: an agent's own words name other agents freely and start nothing.
/// </summary>
public static partial class RoomRouting
{
    /// <summary>
    /// The agents named with <c>@</c>, in the order they are named (or every agent in the room in
    /// room order when <c>@all</c> is present); or else the agent the message answers; or else the
    /// room's only agent; or else none.
    /// </summary>
    /// <param name="agents">The agents in the room now.</param>
    /// <param name="replyTo">Who wrote the message this one answers, when it answers one.</param>
    public static IReadOnlyList<string> Route(string text, IReadOnlyList<string> agents, EventActor? replyTo)
    {
        var words = InlineCode().Replace(FencedCode().Replace(text, " "), " ");
        var mentioned = new List<string>();
        foreach (Match match in Mention().Matches(words))
        {
            var token = match.Groups[1].Value;
            if (IsAllMention(token))
                return agents.Distinct(StringComparer.Ordinal).ToList();

            if (AgentNamed(token, agents) is { } agent && !mentioned.Contains(agent, StringComparer.Ordinal))
                mentioned.Add(agent);
        }
        if (mentioned.Count > 0) return mentioned;

        if (replyTo is { Kind: EventActor.Agent } && agents.Contains(replyTo.Id, StringComparer.Ordinal))
            return [replyTo.Id];

        return agents.Count == 1 ? [agents[0]] : [];
    }

    private static bool IsAllMention(string name) =>
        string.Equals(name.TrimEnd('-', '_'), "all", StringComparison.OrdinalIgnoreCase);

    private static string? AgentNamed(string name, IReadOnlyList<string> agents)
    {
        // A name may itself end in - or _, and so may the words around it: "@agent1- look".
        for (; name.Length > 0; name = name[..^1])
        {
            var agent = agents.FirstOrDefault(a => string.Equals(a, name, StringComparison.Ordinal))
                ?? agents.FirstOrDefault(a => string.Equals(a, name, StringComparison.OrdinalIgnoreCase));
            if (agent is not null) return agent;
            if (name[^1] is not ('-' or '_')) break;
        }

        return null;
    }

    /// <summary>A fenced block, up to its closing fence or the end of the message.</summary>
    [GeneratedRegex(@"^[ ]{0,3}(`{3,}|~{3,}).*?(?:^[ ]{0,3}\1[`~]*[ \t\r]*$|\z)", RegexOptions.Multiline | RegexOptions.Singleline)]
    private static partial Regex FencedCode();

    [GeneratedRegex(@"(?<!`)(`+)(?!`).+?(?<!`)\1(?!`)", RegexOptions.Singleline)]
    private static partial Regex InlineCode();

    /// <summary>
    /// <c>@name</c>, not inside an address or a path: nothing that could be part of one stands before
    /// the <c>@</c>, and no second <c>@</c> follows the name.
    /// </summary>
    [GeneratedRegex(@"(?<![A-Za-z0-9_.+/@-])@((?>[A-Za-z0-9_-]+))(?!@)")]
    private static partial Regex Mention();
}
