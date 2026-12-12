using System.Text.Json.Nodes;
using Temporalio.Api.Enums.V1;

namespace Fleet.Temporal.Tests.Engine;

public sealed class PublicDeliverySeedTests
{
    private const string Pr = "UwePrImplementationWorkflow";
    private const string Repo = "example-org/example-repo";
    private const string Downstream = "example-org/downstream";
    private static readonly string Head = new('a', 40);
    private static readonly string Body = new('b', 64);
    private static readonly string Merge = new('c', 40);

    [Fact]
    public void FreshInstallHasOnlyTheCoreWorkflowsAndAllLoad()
    {
        var text = File.ReadAllText(SeedHarness.PublicSeedPath());
        var entries = JsonNode.Parse(text)!["workflowDefinitions"]!.AsArray();
        var names = entries.Select(w => w!["name"]!.GetValue<string>()).Order().ToArray();
        Assert.Equal(new[]
        {
            "FireAndForgetTaskWorkflow", "MemoryStoreRequestWorkflow", "TaskDelegationWorkflow",
            "UweDesignToPrWorkflow", "UweDesignWorkflow", "UweDocMaintenanceWorkflow",
            "UweHumanInputWorkflow", Pr,
        }, names);
        Assert.All(names, name => SeedHarness.Parse(name, usePublicSeed: true));
        Assert.DoesNotContain("Post to Telegram", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("AutonomyGrantId", text, StringComparison.Ordinal);
        Assert.DoesNotContain("epic-grants", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("autonomous")]
    [InlineData("human")]
    [InlineData("switch")]
    public async Task PrRequiresReviewAndGreenCiBeforeApprovalAndOneDownstreamWake(string mode)
    {
        var input = RequireAcceptanceTests.Input();
        input["Autonomous"] = mode == "autonomous";
        input["DownstreamRepo"] = Downstream;
        input["DownstreamInstruction"] = "Update the dependency pin.";

        var run = await SeedHarness.RunAsync(Pr, input, Reply, async (handle, harness) =>
        {
            if (mode == "autonomous") return;
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            while (!harness.Calls.Any(c => c.Step == "notify-merge-approval"))
                await Task.Delay(20, deadline.Token);
            Assert.DoesNotContain(harness.Calls, call => call.Step == "merge_reviewed_head");
            if (mode == "switch") await handle.SignalAsync("go-autonomous", []);
            else await harness.SignalHumanApprovalAsync(handle);
        }, usePublicSeed: true);

        Assert.Equal(WorkflowExecutionStatus.Completed, run.Status);
        Assert.Equal(Head, Assert.Single(run.ConsensusInputs).ReviewRef);
        Assert.Single(run.Calls, c => c.Step == "check_ci");
        Assert.Contains($"--match-head-commit {Head}", Assert.Single(run.Calls, c => c.Step == "merge_reviewed_head").Instruction);
        var delivery = Assert.Single(run.ChildStarts("FireAndForgetTaskWorkflow"));
        Assert.Contains(Downstream, delivery.GetProperty("TaskDescription").GetString());
        Assert.Contains(Merge, delivery.GetProperty("TaskDescription").GetString());
        if (mode == "human") Assert.False(delivery.TryGetProperty("Autonomous", out _));
        else Assert.True(delivery.GetProperty("Autonomous").GetBoolean());
        Assert.Single(run.ChildStarts("UweDocMaintenanceWorkflow"));
    }

    [Theory]
    [InlineData("moved")]
    [InlineData("red")]
    [InlineData("merge-unconfirmed")]
    [InlineData("wrong-repo")]
    [InlineData("unattested")]
    public async Task UnverifiedDeliveryCannotStartDownstreamWork(string failure)
    {
        var input = RequireAcceptanceTests.Input();
        input["Autonomous"] = true;
        input["DownstreamRepo"] = Downstream;

        var run = await SeedHarness.RunAsync(Pr, input, call => (call.Step, failure) switch
        {
            ("implement", "wrong-repo") => $"IMPLEMENTATION: complete\nPR_URL: https://github.com/{Downstream}/pull/7\nHEAD_SHA: {Head}",
            ("check_ci", "moved") => $"HEAD_OID: {Merge}\nCI: success",
            ("check_ci", "red") => $"HEAD_OID: {Head}\nCI: failed",
            ("merge_reviewed_head", "merge-unconfirmed") => "The merge was not confirmed.",
            ("review-reviewer-a", "unattested") => "SUMMARY: checked\nVERDICT: approved",
            _ => Reply(call),
        }, (_, _) => Task.CompletedTask, allowFailure: true, usePublicSeed: true);

        Assert.Equal(WorkflowExecutionStatus.Failed, run.Status);
        Assert.Empty(run.ChildStarts("FireAndForgetTaskWorkflow"));
        Assert.Empty(run.ChildStarts("UweDocMaintenanceWorkflow"));
        Assert.Equal(failure == "merge-unconfirmed" ? 1 : 0, run.Calls.Count(c => c.Step == "merge_reviewed_head"));
    }

    [Theory]
    [InlineData(Pr)]
    [InlineData("UweDesignWorkflow")]
    [InlineData("UweDocMaintenanceWorkflow")]
    public async Task CoordinatorOnlyReviewCannotAdvanceDelivery(string workflow)
    {
        var input = RequireAcceptanceTests.Input();
        input["Autonomous"] = true;
        input["ConsensusAgents"] = "cto-agent";
        input["PrNumber"] = 7;
        input["PrepAgent"] = "doc-author";

        var run = await SeedHarness.RunAsync(workflow, input, call => call.Step == "prepare" ? DocArtifact() : Reply(call),
            (_, _) => Task.CompletedTask, allowFailure: true, usePublicSeed: true);

        Assert.Equal(WorkflowExecutionStatus.Failed, run.Status);
        var review = Assert.Single(run.ConsensusInputs);
        Assert.Contains("cto-agent", review.ExcludedAgents);
        Assert.Contains(workflow == "UweDocMaintenanceWorkflow" ? "doc-author" : "impl-agent", review.ExcludedAgents);
        Assert.DoesNotContain(run.Calls, c => c.Step.StartsWith("review-", StringComparison.Ordinal)
            || c.Step is "merge_reviewed_head" or "verify_design" or "apply_approved_docs");
        Assert.DoesNotContain(run.Upserts("Phase"), phase => phase is "merge-approval" or "design-approval" or "doc-review");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFailedScrubRequiresANewHeadEvenWithApprovalAndGreenCi(bool reviseHead)
    {
        var input = RequireAcceptanceTests.Input();
        input["Autonomous"] = true;
        var secondHead = reviseHead ? new string('d', 40) : Head;
        var implementationTurns = 0;
        var run = await SeedHarness.RunAsync(Pr, input, call => call.Step switch
        {
            "implement" => $"IMPLEMENTATION: complete\nPR_URL: https://github.com/{Repo}/pull/7\nHEAD_SHA: {(++implementationTurns == 1 ? Head : secondHead)}",
            "review-reviewer-a" when implementationTurns == 1 =>
                $"SUMMARY: checked\nVERDICT: approved\nREVIEWED_REF: {Head}\n  public_scrub: FAIL  ",
            // A private review can omit the marker. It must still attest the new revision.
            "review-reviewer-a" => $"SUMMARY: checked\nVERDICT: approved\nREVIEWED_REF: {secondHead}",
            "check_ci" => $"HEAD_OID: {secondHead}\nCI: success",
            _ => Reply(call),
        }, (_, _) => Task.CompletedTask, allowFailure: true, usePublicSeed: true);

        Assert.Equal(reviseHead ? WorkflowExecutionStatus.Completed : WorkflowExecutionStatus.Failed, run.Status);
        Assert.Contains(run.Calls, c => c.Step == "implement" && c.Instruction.Contains("reported PUBLIC_SCRUB: fail", StringComparison.Ordinal));
        Assert.Equal(reviseHead ? [Head, secondHead] : new[] { Head }, run.ConsensusInputs.Select(r => r.ReviewRef));
        if (reviseHead)
        {
            Assert.Contains(secondHead, Assert.Single(run.Calls, c => c.Step == "check_ci").Instruction);
            Assert.Contains($"--match-head-commit {secondHead}", Assert.Single(run.Calls, c => c.Step == "merge_reviewed_head").Instruction);
        }
        else Assert.DoesNotContain(run.Calls, c => c.Step is "check_ci" or "merge_reviewed_head");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DesignChainStartsImplementationOnlyForTheReviewedBody(bool bodyUnchanged)
    {
        var input = RequireAcceptanceTests.Input();
        input["Autonomous"] = true;
        input["Description"] = "Example change";
        input["DesignAgent"] = "designer";
        input["ImplementAgent"] = "implementer";
        input["DownstreamRepo"] = Downstream;
        input["DownstreamInstruction"] = "Update the dependency pin.";

        var run = await SeedHarness.RunAsync("UweDesignToPrWorkflow", input,
            call => call.Step == "verify_design" && !bodyUnchanged ? $"BODY_SHA256: {new string('d', 64)}" : Reply(call),
            (_, _) => Task.CompletedTask, allowFailure: true, usePublicSeed: true);

        Assert.Single(run.ChildStarts("UweDesignWorkflow"));
        if (bodyUnchanged)
        {
            var implementation = Assert.Single(run.ChildStarts(Pr));
            Assert.Equal("7", implementation.GetProperty("IssueNumber").GetString());
            Assert.Equal(Downstream, implementation.GetProperty("DownstreamRepo").GetString());
            Assert.Equal("Update the dependency pin.", implementation.GetProperty("DownstreamInstruction").GetString());
            Assert.True(implementation.GetProperty("Autonomous").GetBoolean());
        }
        else
        {
            Assert.Equal(WorkflowExecutionStatus.Failed, run.Status);
            Assert.Empty(run.ChildStarts(Pr));
        }
        Assert.Empty(run.ChildStarts("FireAndForgetTaskWorkflow"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AutonomousDocMaintenanceRequiresAnExactApplyReceipt(bool correctDigest)
    {
        var input = RequireAcceptanceTests.Input();
        input["Autonomous"] = true;
        input["PrNumber"] = 7;
        input["PrepAgent"] = "doc-author";
        var reported = correctDigest ? Body : new string('d', 64);

        var run = await SeedHarness.RunAsync("UweDocMaintenanceWorkflow", input,
            call => call.Step switch
            {
                "prepare" => DocArtifact(),
                "apply_approved_docs" => $"APPLIED_ARTIFACT_SHA256: {reported}",
                _ => Reply(call),
            }, (_, _) => Task.CompletedTask, allowFailure: true, usePublicSeed: true);

        Assert.Equal(Body, Assert.Single(run.ConsensusInputs).ReviewRef);
        Assert.Single(run.Calls, c => c.Step == "apply_approved_docs");
        Assert.Equal(correctDigest ? WorkflowExecutionStatus.Completed : WorkflowExecutionStatus.Failed, run.Status);
    }

    private static string DocArtifact() =>
        $"PREP: ARTIFACT\nARTIFACT_SHA256: {Body}\n-----BEGIN DOC ARTIFACT-----\nExample\n-----END DOC ARTIFACT-----";

    private static string Reply(Call call) => call.Step switch
    {
        "draft_design" => $"ISSUE_NUMBER: 7\nBODY_SHA256: {Body}",
        "verify_design" => $"BODY_SHA256: {Body}",
        "implement" => $"IMPLEMENTATION: complete\nPR_URL: https://github.com/{Repo}/pull/7\nHEAD_SHA: {Head}",
        "check_ci" => $"HEAD_OID: {Head}\nCI: success",
        "merge_reviewed_head" => $"MERGED_SHA: {Merge}",
        "prepare" => "PREP: NO_DOC",
        _ when call.Step.StartsWith("review-", StringComparison.Ordinal) =>
            $"SUMMARY: checked\nVERDICT: approved\nREVIEWED_REF: {(call.Instruction.Contains(Body, StringComparison.Ordinal) ? Body : Head)}\nPUBLIC_SCRUB: pass",
        _ => "ok",
    };
}
