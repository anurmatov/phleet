namespace Fleet.Agent.Models;

/// <summary>Decoded tool output for one reply. Never part of a send/relay payload or journal record.</summary>
internal sealed record McpReplyImage(byte[] Bytes, string FileName);
