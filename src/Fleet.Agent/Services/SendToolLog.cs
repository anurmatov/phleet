using Fleet.Shared;

namespace Fleet.Agent.Services;

/// <summary>
/// What logs and owner-only activity previews may say of private messaging and reaction tools
/// (<c>send_to_owner</c>, <c>send_to_user</c>, <c>send_to_room</c>, <c>set_reaction</c>, and
/// Telegram send/attachment tools): that the tool was called, never its arguments, because they
/// hold a person's message, reaction target, or chat ID.
/// </summary>
internal static class SendToolLog
{
    internal const string NotLogged = "[not logged]";

    private static readonly string[] PrivateTools =
    [
        SignIn.SendToOwnerTool,
        SignIn.SendToUserTool,
        SignIn.SendToRoomTool,
        SignIn.SetReactionTool,
        "send_message",
        "send_to_ceo",
        "send_attachment",
    ];

    /// <summary>
    /// True when <paramref name="call"/> names one of the private messaging or reaction tools,
    /// bare, with a server prefix, or inside a wrapped MCP call payload.
    /// </summary>
    internal static bool IsPrivateSendTool(string? call)
    {
        if (string.IsNullOrEmpty(call)) return false;
        foreach (var tool in PrivateTools)
        {
            if (call.Contains(tool, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>
    /// <paramref name="preview"/>, or <see cref="NotLogged"/> when <paramref name="call"/> names
    /// one of the private messaging or reaction tools.
    /// </summary>
    internal static string Preview(string? call, string preview) =>
        IsPrivateSendTool(call) ? NotLogged : preview;
}
