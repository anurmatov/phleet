namespace Fleet.Agent.Models;

/// <summary>Decoded tool output for one reply. Never part of a send/relay payload or journal record.</summary>
internal sealed record McpReplyImage(byte[] Bytes, string FileName)
{
    // TurnMcpImages generates these filenames from the capture MIME allowlist.
    internal string ContentType => FileName switch
    {
        "mcp-image.png" => "image/png",
        "mcp-image.jpg" => "image/jpeg",
        "mcp-image.webp" => "image/webp",
        _ => Fleet.Protocol.AttachmentFiles.GenericContentType,
    };
}
