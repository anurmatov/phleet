using Fleet.Orchestrator.Services;

namespace Fleet.Orchestrator.Tests.Services;

public class WelcomeDmHelperTests
{
    // #804: `phleet auth` now logs in inside a container of its own; no token is copied from the
    // host's CLI, so the welcome no longer warns about one or offers to rotate it.
    [Fact]
    public void BuildWelcomeDirective_NoLongerClaimsTokensWereCopiedFromTheHost()
    {
        var directive = WelcomeDmHelper.BuildWelcomeDirective("cto", 12345);
        Assert.DoesNotContain("host CLI", directive);
        Assert.DoesNotContain("AuthTokenRefreshWorkflow", directive);
        Assert.DoesNotContain("ForceRefresh", directive);
        Assert.DoesNotContain("401", directive);
        Assert.DoesNotContain("(6)", directive);
        Assert.Contains("(5) close with an open invitation to ask you anything.", directive);
    }

    // #804: the Co-CTO template formats messages richly; the agent falls back to LegacyHtml, then PlainText.
    [Fact]
    public void The_CoCto_template_uses_rich_formatting()
    {
        Assert.Equal(Fleet.Shared.FormattingMode.Rich, AgentTemplateRegistry.TryGet("cto")!.Config.FormattingMode);
    }
}
