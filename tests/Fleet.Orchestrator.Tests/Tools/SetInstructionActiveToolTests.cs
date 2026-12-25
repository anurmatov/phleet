using System.Reflection;
using Fleet.Orchestrator.Services;
using Fleet.Orchestrator.Tests.Services;
using Fleet.Orchestrator.Tests.Support;
using Fleet.Orchestrator.Tools;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol.Server;

namespace Fleet.Orchestrator.Tests.Tools;

/// <summary>
/// #859: <c>set_instruction_active</c> retires and re-enables an instruction through the same
/// writer as the REST <c>toggle-active</c> route, and never deactivates <c>base</c>.
/// </summary>
public sealed class SetInstructionActiveToolTests : IDisposable
{
    private readonly SizeToolsDb _db = new();
    private PromptSizePolicy Policy => new(10_000, 10_000, new SizeLogCapture());

    public void Dispose() => _db.Dispose();

    private Task<string> SetAsync(string name, bool isActive) =>
        Writers.SetInstructionActiveTool(_db.ScopeFactory, Policy).SetInstructionActiveAsync(name, isActive);

    private async Task SeedAsync(string name)
    {
        var result = await Writers.CreateInstructionTool(_db.ScopeFactory, Policy).CreateInstructionAsync(name, "content", "agent-a");
        Assert.StartsWith($"Instruction '{name}' created", result);
    }

    private bool IsActive(string name)
    {
        using var db = _db.NewDb();
        return db.Instructions.AsNoTracking().Single(i => i.Name == name).IsActive;
    }

    /// <summary>
    /// What <c>WithToolsFromAssembly()</c> registers on the orchestrator server, so the grant check
    /// (<c>AddAgentToolAuthorization</c>) covers it as <c>mcp__fleet-orchestrator__set_instruction_active</c>.
    /// </summary>
    [Fact]
    public void The_tool_is_registered_on_the_orchestrator_server_under_its_name()
    {
        var type = typeof(SetInstructionActiveTool);
        Assert.Equal(typeof(RollbackInstructionTool).Assembly, type.Assembly);
        Assert.NotNull(type.GetCustomAttribute<McpServerToolTypeAttribute>());
        var tool = type.GetMethod(nameof(SetInstructionActiveTool.SetInstructionActiveAsync))!.GetCustomAttribute<McpServerToolAttribute>();
        Assert.Equal("set_instruction_active", tool!.Name);
    }

    [Fact]
    public async Task An_instruction_is_retired_and_re_enabled_and_each_change_is_stored()
    {
        await SeedAsync("reviewer");

        Assert.Equal("Instruction 'reviewer' is now inactive.", await SetAsync("reviewer", false));
        Assert.False(IsActive("reviewer"));

        Assert.Equal("Instruction 'reviewer' is now active.", await SetAsync("reviewer", true));
        Assert.True(IsActive("reviewer"));
    }

    [Fact]
    public async Task A_missing_instruction_is_not_found()
    {
        Assert.Equal("Instruction 'no-such-row' not found.", await SetAsync("no-such-row", false));
        Assert.Equal("Instruction 'no-such-row' not found.", await SetAsync("no-such-row", true));
    }

    [Theory]
    [InlineData("base")]
    [InlineData("BASE")]
    [InlineData(" base ")]
    public async Task Base_is_never_deactivated_and_stays_active(string name)
    {
        await SeedAsync("base");

        Assert.Equal("Instruction 'base' is given to every agent and cannot be deactivated.", await SetAsync(name, false));
        Assert.True(IsActive("base"));
    }

    /// <summary>
    /// A name outside the grammar is refused before the lookup, so a collation that ignores accents
    /// never resolves it to <c>base</c> (or to any other row).
    /// </summary>
    [Theory]
    [InlineData("báse", false)]
    [InlineData("BÁSE", false)]
    [InlineData("báse", true)]
    public async Task A_name_outside_the_grammar_is_refused_before_any_lookup_and_base_stays_active(string name, bool isActive)
    {
        await SeedAsync("base");

        Assert.Equal("Instruction name must contain only letters, digits, hyphens, or underscores.", await SetAsync(name, isActive));
        Assert.True(IsActive("base"));
    }

    [Fact]
    public async Task Base_can_be_re_enabled()
    {
        await SeedAsync("base");
        using (var db = _db.NewDb())
        {
            db.Instructions.Single(i => i.Name == "base").IsActive = false;
            await db.SaveChangesAsync();
        }

        Assert.Equal("Instruction 'base' is now active.", await SetAsync("base", true));
        Assert.True(IsActive("base"));
    }
}
