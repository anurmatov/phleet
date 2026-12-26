using Fleet.Shared;

namespace Fleet.Agent.Services;

/// <summary>
/// What the providers' tool-call log lines may say of <c>send_to_owner</c>, <c>send_to_user</c>
/// (#868) and <c>send_to_room</c> (#877): that the tool was called, never its arguments, because
/// they hold a person's message.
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
            || call.Contains(SignIn.SendToRoomTool, StringComparison.OrdinalIgnoreCase))
            ? NotLogged
            : preview;
}
