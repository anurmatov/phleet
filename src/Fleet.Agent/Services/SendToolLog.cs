using Fleet.Shared;

namespace Fleet.Agent.Services;

/// <summary>
/// What the providers' tool-call log lines may say of <c>send_to_owner</c>, <c>send_to_user</c>
/// (#868), <c>send_to_room</c> (#877) and <c>set_reaction</c> (#878): that the tool was called,
/// never its arguments, because they hold a person's message or what the agent thought of one.
/// </summary>
internal static class SendToolLog
{
    internal const string NotLogged = "[not logged]";

    /// <summary>
    /// <paramref name="preview"/>, or <see cref="NotLogged"/> when <paramref name="call"/> holds the
    /// name of one of these tools, bare or with a server prefix.
    /// </summary>
    internal static string Preview(string? call, string preview) =>
        call is not null
        && (call.Contains(SignIn.SendToOwnerTool, StringComparison.OrdinalIgnoreCase)
            || call.Contains(SignIn.SendToUserTool, StringComparison.OrdinalIgnoreCase)
            || call.Contains(SignIn.SendToRoomTool, StringComparison.OrdinalIgnoreCase)
            || call.Contains(SignIn.SetReactionTool, StringComparison.OrdinalIgnoreCase))
            ? NotLogged
            : preview;
}
