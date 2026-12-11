namespace Fleet.Orchestrator.Services;

/// <summary>
/// Static registry of workflow signal definitions.
/// Maps workflow type name → available signals with predefined button payloads.
///
/// <para>
/// The buttons are the human path and carry no <c>GrantId</c>, so a gate's
/// <c>delegatedGuard</c> always accepts them (#436). A delegated approval under an epic grant has
/// exactly five fields — <c>{"Decision":"approved","GrantId","VisitId","ArtifactRef","Evidence"}</c> —
/// and is sent only by the orchestrator's <c>POST /api/epic-grants/{id}/decisions</c> path, never
/// from a button here.
/// </para>
/// </summary>
public static class SignalRegistry
{
    public record SignalButton(string Label, string Payload, bool RequiresComment = false);

    /// <summary>
    /// Defines a signal that can be sent to a workflow.
    /// ValidPhases: if non-null, the signal button is only shown when the workflow's Phase
    /// search attribute matches one of the listed values. Null means always show.
    /// </summary>
    public record SignalDef(string Name, string Label, SignalButton[] Buttons, string[]? ValidPhases = null, string? BindAttribute = null);

    private static readonly SignalDef GoAutonomousSignal = new(
        GateSignal.GoAutonomous,
        "autonomous mode",
        [new SignalButton("Go Autonomous", """{"Autonomous":true}""")],
        ValidPhases: null);

    private static readonly Dictionary<string, SignalDef[]> _registry =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["UweHumanInputWorkflow"] =
            [
                new SignalDef(GateSignal.RequestInput, "human input", [new SignalButton("Answer", "{}")],
                    ValidPhases: ["request-input"], BindAttribute: "GateRef"),
            ],
            ["ExternalAdvisoryWorkflow"] =
            [
                new SignalDef(GateSignal.AdvisoryReview, "advisory review", [
                    new SignalButton("Approve", """{"Decision":"approved"}"""),
                    new SignalButton("Reject",  """{"Decision":"rejected"}""", RequiresComment: true),
                ]),
            ],
            // UWE workflow variants — mirror the compiled workflow signal definitions above
            ["UweDesignWorkflow"] =
            [
                new SignalDef(GateSignal.DesignApproval, "design approval", [
                    new SignalButton("Approve",         """{"Decision":"approved"}"""),
                    new SignalButton("Request Changes", """{"Decision":"changes_requested"}""", RequiresComment: true),
                    new SignalButton("Reject",          """{"Decision":"rejected"}""",          RequiresComment: true),
                ], ValidPhases: ["design-approval"]),
                GoAutonomousSignal,
            ],
            ["UweDesignToPrWorkflow"] =
            [
                GoAutonomousSignal,
            ],
            ["UweDocMaintenanceWorkflow"] =
            [
                new SignalDef(GateSignal.DocReview, "doc review", [
                    new SignalButton("Approve",         """{"Decision":"approved"}"""),
                    new SignalButton("Request Changes", """{"Decision":"changes_requested"}""", RequiresComment: true),
                    new SignalButton("Reject",          """{"Decision":"rejected"}""",          RequiresComment: true),
                ], ValidPhases: ["doc-review"]),
                GoAutonomousSignal,
            ],
            ["UwePrImplementationWorkflow"] =
            [
                new SignalDef(GateSignal.HumanReview, "human review", [
                    new SignalButton("Approve",         """{"Decision":"approved"}"""),
                    new SignalButton("Request Changes", """{"Decision":"changes_requested"}""", RequiresComment: true),
                    new SignalButton("Reject",          """{"Decision":"rejected"}"""),
                ], ValidPhases: ["human-review"]),
                new SignalDef(GateSignal.MergeApproval, "merge approval", [
                    new SignalButton("Approve Merge",    """{"Decision":"approved"}"""),
                    new SignalButton("Request Changes",  """{"Decision":"changes_requested"}""", RequiresComment: true),
                    new SignalButton("Reject",           """{"Decision":"rejected"}""",          RequiresComment: true),
                ], ValidPhases: ["merge-approval"], BindAttribute: "GateRef"),
                new SignalDef(GateSignal.AcceptanceDecision, "acceptance decision", [
                    new SignalButton("Continue", """{"Decision":"continue"}"""),
                    new SignalButton("Stop", """{"Decision":"stop"}"""),
                ], ValidPhases: ["acceptance-continue", "acceptance-blocked"], BindAttribute: "GateRef"),
                new SignalDef(GateSignal.EscalationDecision, "escalation", [
                    new SignalButton("Approve",         """{"Decision":"approved"}"""),
                    new SignalButton("Request Changes", """{"Decision":"changes_requested"}""", RequiresComment: true),
                    new SignalButton("Cancel",          """{"Decision":"cancel"}"""),
                ], ValidPhases: ["escalation"]),
                GoAutonomousSignal,
            ],
            ["UweAutonomousPrWorkflow"] =
            [
                new SignalDef(GateSignal.EscalationDecision, "escalation", [
                    new SignalButton("Retry",    """{"Decision":"retry"}"""),
                    new SignalButton("Continue", """{"Decision":"continue"}"""),
                    new SignalButton("Skip",     """{"Decision":"skip"}"""),
                ], ValidPhases: ["escalation"]),
            ],
            ["UweAutonomousDeliveryWorkflow"] =
            [
                new SignalDef(GateSignal.EscalationDecision, "escalation", [
                    new SignalButton("Retry",    """{"Decision":"retry"}"""),
                    new SignalButton("Continue", """{"Decision":"continue"}"""),
                    new SignalButton("Skip",     """{"Decision":"skip"}"""),
                ], ValidPhases: ["escalation"]),
            ],
        };

    public static IReadOnlyDictionary<string, SignalDef[]> All => _registry;

    public static SignalDef[]? Get(string workflowType) =>
        _registry.TryGetValue(workflowType, out var sigs) ? sigs : null;
}
