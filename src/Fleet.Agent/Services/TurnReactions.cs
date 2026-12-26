using System.Text.Json.Nodes;
using Fleet.Shared;

namespace Fleet.Agent.Services;

/// <summary>
/// Whether one provider turn changed a reaction through the chat service's <c>set_reaction</c>
/// (#878). Another server's tool of the same name does not count.
/// </summary>
internal sealed class TurnReactions
{
    /// <summary>The tool under the name every provider's grants give it.</summary>
    internal const string Tool = $"mcp__{SignIn.SendServer}__{SignIn.SetReactionTool}";

    private readonly HashSet<string> _pending = new(StringComparer.Ordinal);

    internal bool Reacted { get; private set; }

    internal void Started(string? callId)
    {
        if (!string.IsNullOrEmpty(callId)) _pending.Add(callId);
    }

    internal void Finished(string? callId, JsonNode? answer)
    {
        if (callId is not null && _pending.Remove(callId)) Read(answer);
    }

    /// <summary>
    /// Reads the tool's answer, however the provider wraps it. Only a change that was made names the
    /// message; a refusal and a call that never got there do not.
    /// </summary>
    internal void Read(JsonNode? answer) => Reacted |= NamesTheMessage(answer);

    private static bool NamesTheMessage(JsonNode? node) => node switch
    {
        JsonObject o => o.Any(property => NamesTheMessage(property.Value)),
        JsonArray a => a.Any(NamesTheMessage),
        JsonValue v => v.TryGetValue<string>(out var text) && text.Contains("\"event_id\"", StringComparison.Ordinal),
        _ => false,
    };
}
