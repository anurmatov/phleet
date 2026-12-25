using System.ComponentModel;
using Fleet.Orchestrator.Application;
using ModelContextProtocol.Server;

namespace Fleet.Orchestrator.Tools;

/// <summary>
/// The MCP adapter over <see cref="InstructionWriter.SetActiveAsync"/>, which the REST
/// <c>toggle-active</c> route calls too (#859). Like every orchestrator tool it is called only by
/// an agent granted it in <c>agent_tools</c>; no template grants it.
/// </summary>
[McpServerToolType]
public sealed class SetInstructionActiveTool(InstructionWriter writer)
{
    /// <summary>The instruction every agent is given (<c>DbSeeder</c>): it is never deactivated from here.</summary>
    internal const string BaseInstruction = "base";

    [McpServerTool(Name = "set_instruction_active")]
    [Description("Mark an instruction active (is_active=true) or retired (is_active=false). Its content, versions and agent assignments are unchanged. The 'base' instruction cannot be deactivated.")]
    public async Task<string> SetInstructionActiveAsync(
        [Description("Instruction name (e.g. 'co-cto', 'developer')")] string instruction_name,
        [Description("true to re-enable the instruction, false to retire it")] bool is_active)
    {
        // Compared as the database would: names match without regard to case.
        if (!is_active && string.Equals(instruction_name.Trim(), BaseInstruction, StringComparison.OrdinalIgnoreCase))
            return $"Instruction '{BaseInstruction}' is given to every agent and cannot be deactivated.";

        // Only a name create_instruction accepts can be an instruction, and it is checked before the
        // lookup: the database compares names by its collation, under which an accent-insensitive
        // "báse" finds "base". An ASCII name that finds it differs only in case, refused above.
        if (!InstructionWriter.ValidName().IsMatch(instruction_name))
            return "Instruction name must contain only letters, digits, hyphens, or underscores.";

        var outcome = await writer.SetActiveAsync(instruction_name, is_active);
        if (outcome.Fault is { } fault)
            return fault.Code == "instruction_not_found" ? $"Instruction '{instruction_name}' not found." : fault.Message;

        return $"Instruction '{instruction_name}' is now {(is_active ? "active" : "inactive")}.";
    }
}
