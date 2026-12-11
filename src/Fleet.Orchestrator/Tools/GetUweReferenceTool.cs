using System.ComponentModel;
using ModelContextProtocol.Server;

namespace Fleet.Orchestrator.Tools;

[McpServerToolType]
public sealed class GetUweReferenceTool
{
    private const string Reference = """
        # Universal Workflow Engine (UWE) — Reference

        UWE workflows are stored as JSON step trees in the orchestrator DB.
        Each workflow definition has: name, namespace, taskQueue, and a root step.
        The engine deserializes JSON case-insensitively; camelCase is canonical.

        ---

        ## Step Types (19 total)

        All steps support these base fields (optional):
        - `name`: string — human label; also used as key when storing step output in vars
        - `outputVar`: string — variable name to store step result (literal, not a template)
        - `ignoreFailure`: bool — swallow exceptions and continue (default false). It never swallows
          a `fail` step or the approver-gate refusal, at any depth.

        ---

        ### 1. sequence
        Runs child steps one after another. The root step is always a sequence.
        ```json
        { "type": "sequence", "steps": [ <step>, ... ] }
        ```

        ### 2. parallel
        Runs static branches concurrently, OR fans out over an array dynamically.

        **Static branches** — all steps run concurrently:
        ```json
        { "type": "parallel", "steps": [ <step>, ... ] }
        ```

        **Dynamic fan-out** — one step template executed per item in array:
        ```json
        {
          "type": "parallel",
          "forEach": "{{vars.agent_list}}",
          "itemVar": "currentAgent",
          "step": { "type": "delegate", "target": "{{vars.currentAgent}}", "instruction": "..." }
        }
        ```
        - `forEach`: template expression resolving to an array
        - `itemVar`: variable name bound to the current item inside the step template
        - `step`: single step template (NOT `steps`) executed per item
        - Two branches must not `wait_for_signal` on the same signal name: the engine keeps one
          waiter per name, so a signal wakes only one branch. The same literal `signalName` in two
          static branches, or any literal `signalName` under `forEach`, is a definition-LOAD error.
          Under `forEach` put the item in the name, e.g. `"ack-{{vars.currentAgent}}"`.

        ### 3. loop
        Repeats child steps up to `maxIterations` times. Use `branch` + `{"type":"break"}` inside to exit early.
        ```json
        { "type": "loop", "maxIterations": 5, "steps": [ <step>, ... ] }
        ```
        - `maxIterations`: safety cap (default 5). There is no `count` or `while` property.

        ### 4. branch
        Evaluates an expression, then executes the matching case.
        ```json
        {
          "type": "branch",
          "on": "{{vars.decision | extract: 'Decision.*?(approved|rejected|changes_requested)'}}",
          "cases": {
            "approved":  { "type": "delegate", "target": "cto", "instruction": "Merge the PR." },
            "rejected":  { "type": "break" }
          },
          "default": { "type": "delegate", "target": "cto", "instruction": "Request clarification." }
        }
        ```
        - `on` (required): template expression whose string result is matched against case keys
        - `cases` (required): object mapping string values → step definition
        - `default` (optional): step definition executed when no case key matches

        Each case value is a step definition. Use `{"type":"break"}` to exit the enclosing loop,
        or `{"type":"continue"}` to skip to the next iteration.

        ### 5. break
        Exits the innermost enclosing loop immediately. Only valid inside a `loop` step.
        ```json
        { "type": "break" }
        ```

        ### 6. continue
        Skips the remaining steps in the current loop iteration and proceeds to the next. Only valid inside a `loop` step.
        ```json
        { "type": "continue" }
        ```

        ### 7. noop
        Explicit no-op — does nothing and returns null. Useful as a placeholder or default branch case.
        ```json
        { "type": "noop" }
        ```

        ### 8. delegate
        Delegates a task to an agent via RabbitMQ and waits for the response.
        ```json
        {
          "type": "delegate",
          "target": "cto",
          "instruction": "Review the PR at {{vars.pr_url}}.",
          "outputVar": "review_result",
          "timeoutMinutes": 30,
          "retryOnIncomplete": true,
          "maxIncompleteRetries": 3
        }
        ```
        - `target` (required): short agent name (e.g. "cto", "developer") — supports `{{template}}`
        - `instruction` (required): inline instruction text — supports `{{template}}`
        - `timeoutMinutes`: default 30
        - `retryOnIncomplete`: auto-retry if agent returns isIncomplete=true (default true)
        - `maxIncompleteRetries`: max continuation retries (default 3)
        - `repo` (optional): `owner/name` this delegation is about — supports `{{template}}`. Carried to
          the agent as the relay message's `Repo` field, as metadata only: the agent ignores it. Kept so
          existing definitions and recorded workflows stay valid.
        - `statusVar` (optional): literal variable name that receives the completion status — the
          relay token trimmed and lower-cased: `completed`, `incomplete`, `failed`, `idle`, or any
          other token as sent. Never mapped. It is set to `unknown` before each attempt, so an attempt
          that throws (timeout, heartbeat loss, cancellation) reads `unknown`, never an earlier
          value. With `retryOnIncomplete`, it holds the final status after the activity's own
          retries. `outputVar` is unchanged. Caveat: when the agent sends no `[status: …]` prefix the
          relay infers `completed` for a final message, so also require your own completion marker
          in the output before treating the work as done. Blank or templated values fail at load.

        ### 9. delegate_with_escalation
        Same as `delegate` but wraps execution with an escalation pattern.
        On failure, notifies the escalation target and waits for an `escalation-decision` signal.
        Signal payload: `{"Decision": "retry|skip|continue", "UpdatedInstruction": "..."}`
        ```json
        {
          "type": "delegate_with_escalation",
          "target": "developer",
          "instruction": "Implement issue #{{input.IssueNumber}} on a new branch and open a PR.",
          "outputVar": "impl_result",
          "timeoutMinutes": 60
        }
        ```

        ### 10. wait_for_signal
        Pauses workflow until a named Temporal signal arrives.
        Signal payload is stored in `outputVar`.
        ```json
        {
          "type": "wait_for_signal",
          "signalName": "human-review",
          "outputVar": "review_decision",
          "timeoutMinutes": 1440,
          "phase": "human-review",
          "reminderIntervalMinutes": 60,
          "maxReminders": 3,
          "autoCompleteOnTimeout": false,
          "notifyStep": {
            "type": "delegate",
            "target": "cto",
            "instruction": "Reminder: please review."
          }
        }
        ```
        - `signalName` (required): Temporal signal name
        - `timeoutMinutes`: null/omit = wait forever
        - `phase`: sets Phase search attribute while waiting (dashboard visibility)
        - `reminderIntervalMinutes`: how often to fire `notifyStep` while waiting
        - `maxReminders`: max reminder notifications (default 3)
        - `autoCompleteOnTimeout`: if true, returns `{"Decision":"timeout"}` instead of throwing
        - `notifyStep`: a delegate step executed before waiting and on each reminder tick
        - `bindTo`: correlation value this wait expects in the resolving payload, resolved ONCE at wait
          entry. Three-state, and OMITTED is not the same as empty:
          - omitted → no correlation; `{outputVar}_bindMatch` is not written at all
          - present but resolving to empty → always `"mismatch"` (an unknown target can never match)
          - present and non-empty → ordinal comparison against `bindField`
        - `bindField`: payload property compared against `bindTo` (default `blockerRef`)
        - **`{outputVar}_bindMatch`** is written by the engine as a SIBLING variable — `"match"` or
          `"mismatch"`. The payload is never modified. That name is RESERVED: a definition using it
          for anything else will have it overwritten.
          - The engine's own `autoCompleteOnTimeout` payload always scores `"match"` without
            comparison, so a park's own timeout stays terminal instead of being read as a stale
            wakeup and degraded to a resume.
          - A non-object payload (a relayed signal arrives as a plain JSON string), a missing
            `bindField`, or a non-string `bindField` scores `"mismatch"` — never an exception.
            `mismatch` is the fail-safe direction: it still resumes, it only withholds permission
            to act on a decision that may belong to something else.
          - `bindTo` with no `outputVar` is a definition-LOAD error, not a runtime one.
        - A signal that arrives while this workflow is busy elsewhere is buffered (16 entries,
          oldest evicted with a warning) and consumed by the next matching wait, which then returns
          immediately without parking or notifying.
        - `visitVar` (optional, epic grants #436): a LITERAL variable name. On each entry the engine
          stores the visit id `"<signalName>:<n>"` there (`n` counts entries into every `visitVar`
          wait of the run, from 1). A wait that parks upserts the Keyword attribute `GateVisit` to
          it before `Phase`, and clears it to `""` when the wait ends. Omitted → no counter, no
          variable, no command: the wait behaves exactly as before.
        - `delegatedGuard` (optional, requires `visitVar`):
          `{"marker":"GrantId","require":{"VisitId":"{{vars.<visitVar>}}","ArtifactRef":"{{vars.review_ref}}"}}`.
          Rendered once at wait entry and applied to EVERY payload the wait consumes (buffered,
          live or drained). A payload without the marker property (any casing) is the human path
          and is accepted as today. A payload with it is accepted only if every `require` field is
          a string ordinal-equal to its non-empty rendered value; otherwise it is discarded with
          the warning `delegated signal discarded: stale visit or artifact` and the wait keeps
          waiting — same slice end, same reminder count, same total timeout. `require` must
          contain `VisitId`; `marker` must be non-blank.

        ### 11. child_workflow
        Starts a child workflow and waits for it to complete.
        ```json
        {
          "type": "child_workflow",
          "workflowType": "ConsensusReviewWorkflow",
          "taskQueue": "fleet",
          "args": { "Topic": "{{vars.pr_url}}", "Agents": ["cto", "developer", "reviewer"] },
          "outputVar": "consensus_result",
          "executionTimeoutMinutes": 60
        }
        ```
        - `workflowType` (required): workflow type name — supports `{{template}}`
        - `args`: object passed as workflow input; values support template expressions
        - `namespace`: optional namespace override (defaults to current workflow namespace)
        - `taskQueue`: optional task queue override
        - `executionTimeoutMinutes`: optional positive integer literal hard deadline, absent = unchanged.
          It is rejected at definition load on `fire_and_forget`; never use a template.
        - `ConsensusReviewWorkflow` also takes optional `ReviewRef` (the commit SHA or
          SHA-256 under review, named to every reviewer) and `ExcludedAgents` (CSV or array; a
          listed reviewer fails the child non-retryably with `ReviewerNotIndependent` before any
          review). Its output adds `AttestedRef` (= `ReviewRef` only when every reviewer approved
          and every review has the exact line `REVIEWED_REF: <ReviewRef>`, else `""`) and
          `ScrubAttested` (an approving `PUBLIC_SCRUB: pass` and no `PUBLIC_SCRUB: fail`). Publish
          `AttestedRef` as `vars.review_ref` and the `ReviewRef` attribute only when
          `FinalVerdict == approved`.
        - `Mode` defaults to `review`. `classify` requires the first SUMMARY line to be exactly
          LABEL: product_defect, LABEL: harness, or LABEL: environment. Product defects require
          changes_requested and a receipt/expected-versus-actual/code-path blocker; harness and
          environment require approved. Code returns ClassificationLabel only when every label
          and verdict is consistent and unanimous; otherwise needs_human_review, no label and
          no synthesizer verdict call. The mode is patch-gated for existing-history replay.

        ### 12. fire_and_forget
        Starts a child workflow without waiting for the result (ParentClosePolicy = Abandon).
        Same properties as `child_workflow`, except `executionTimeoutMinutes` is forbidden.
        ```json
        {
          "type": "fire_and_forget",
          "workflowType": "UweDocMaintenanceWorkflow",
          "taskQueue": "fleet",
          "args": { "PrNumber": "{{vars.pr_number}}" }
        }
        ```

        ### 13. cross_namespace_start
        Starts a workflow in a different Temporal namespace (fire-and-forget).
        ```json
        {
          "type": "cross_namespace_start",
          "workflowType": "SomeWorkflow",
          "namespace": "other-namespace",
          "taskQueue": "other-namespace",
          "workflowId": "my-workflow-{{vars.run_id}}",
          "args": { "Key": "{{vars.value}}" }
        }
        ```
        - `namespace` (required): target Temporal namespace
        - `workflowType` (required): workflow type name
        - `taskQueue` (required): task queue in the target namespace
        - `workflowId`: optional; auto-generated UUID if omitted

        ### 14. set_variable
        Evaluates template expressions and stores results in workflow variables. Deterministic, instant, no delegation.
        ```json
        {
          "type": "set_variable",
          "name": "capture_pr_url",
          "vars": {
            "pr_url": "{{vars.impl_result | extract: 'PR_URL: (https://[^\\s]+)'}}",
            "issue_number": "{{input.IssueNumber}}"
          }
        }
        ```
        - `vars` (required): object mapping variable names → template expressions. Each expression is resolved and stored in `vars.*` scope.
        - Replaces fragile delegate-based extraction (no timeout risk, no RabbitMQ round-trip).
        - Stored values are available immediately as `{{vars.<name>}}` in subsequent steps.

        ### 15. set_attribute
        Upserts one or more Temporal search attributes. Values support `{{template}}`.
        ```json
        {
          "type": "set_attribute",
          "attributes": {
            "Phase": "human-review",
            "IssueNumber": "{{vars.issue_number}}"
          }
        }
        ```
        - `attributes` (required): object with string keys and string values (not a single name/value pair)
        - Registered attributes: IssueNumber (Int), PrNumber (Int), Repo (Keyword),
          DocPrs (Keyword), Phase (Keyword), ReviewDate (Keyword)
        - `required` (default false): unknown names or invalid values fail non-retryably with
          RequiredSearchAttribute. Without it they are skipped as before. Required gate writes
          must not use ignoreFailure; namespace registration must precede activation.
        - Also registered: PositionId (Int), GateVisit, ReviewRef, ReviewScrub, GateRef and
          Acceptance (Keyword). Acceptance is a visibility record, never authority or routing.

        ### 16. http_request
        Makes a generic HTTP request to any URL. Used for calling REST endpoints or MCP servers directly.
        ```json
        {
          "type": "http_request",
          "url": "https://api.example.com/data/{{vars.resource_id}}",
          "method": "POST",
          "headers": { "Authorization": "Bearer {{vars.token}}", "Content-Type": "application/json" },
          "body": "{\"key\": \"{{vars.value}}\"}",
          "timeoutSeconds": 30,
          "expectedStatusCodes": [200, 201],
          "outputVar": "response_body"
        }
        ```
        - `url` (required): target URL — supports `{{template}}` interpolation
        - `method`: HTTP method (default "GET")
        - `headers`: request headers dict; values support `{{template}}` interpolation
        - `body`: request body; string values support `{{template}}` interpolation; objects are serialized as JSON
        - `timeoutSeconds`: request timeout in seconds (default 30)
        - `expectedStatusCodes`: acceptable status codes (default [200]); step fails if response is not in list
        - Returns the response body as a string stored in `outputVar`

        ### 16b. github_pr
        Deterministic, Temporal-retryable GitHub REST API step (replaces LLM shell-proxy turns for PR/CI checks and merges).
        ```json
        {
          "type": "github_pr",
          "action": "check_status",
          "repo": "{{input.Repo}}",
          "prNumber": "{{vars.pr_number}}",
          "outputVar": "pr_status"
        }
        ```
        - `action` (required): `"check_status"` (returns `{State, Merged, Draft, HeadSha, CiState, CheckCount, FailingChecks}`), `"merge"` (head-pinned merge requiring `expectedHeadSha`, returns `{Merged, Outcome, MergeCommitSha, Message}` where `Outcome` is `merged|head_changed|not_mergeable|failed`), or `"issue_hash"` (requires `issueNumber`, returns lowercase SHA-256 of issue body).
        - Uses `TemporalBridge:GitHubToken` (or `GITHUB_TOKEN`) and automatically retries transient 5xx/429/network errors up to 5 times.

        ### Autonomous Mode & Mid-Flight `go-autonomous`
        - Start any UWE delivery workflow (`UweDesignWorkflow`, `UweDesignToPrWorkflow`, `UwePrImplementationWorkflow`, `UweDocMaintenanceWorkflow`) with `"Autonomous": true` in its input to auto-resolve delivery gates (`design-approval`, `merge-approval`, `doc-review`, `human-review`, `acceptance-decision`) without pausing for a human.
        - Send the `go-autonomous` signal mid-flight (from the dashboard "Go Autonomous" button or by the configured CTO agent via `temporal_signal_workflow`) to wake any currently parked delivery gate and switch the rest of the run (and child workflows) into autonomous mode.
        - Pass optional `"DownstreamRepo"` (e.g. `"phenomenal-fleet/fleet"`) and `"DownstreamInstruction"` on `UweDesignToPrWorkflow` or `UwePrImplementationWorkflow` to automatically wake the CTO after merge to open the downstream bump PR.
        - `request-input` (`UweHumanInputWorkflow`), `advisory-review`, and `request-approval` are NEVER auto-approved by autonomous mode. Agent-authored `signal_workflow` steps are blocked from emitting `go-autonomous`.
        - Use compiled `ContinuationWorkflow` (`WatchWorkflowId`, `OnCompletedInstruction`, optional `OnFailedInstruction`) to durably bind arbitrary ad-hoc follow-up actions to any running workflow so multi-step commitments never stall between chat turns.

        ### 17. sleep
        Pauses the workflow for a fixed duration using a durable Temporal timer (Workflow.DelayAsync).
        Safe across worker restarts — replay picks up after the timer fires, not from before it started.
        ```json
        { "type": "sleep", "seconds": 300 }
        ```
        - `seconds` (required): JSON integer literal — the number of seconds to wait. Valid range: 1..2_592_000 (30 days).
          Type errors (string value such as `"300"`, fractional number such as `1.5`) are rejected at definition
          load time by the deserializer and cannot be suppressed by `ignoreFailure`.
          Semantic errors (missing, null, zero, negative, over-ceiling) are rejected at step execution through the
          step-failure path — `ignoreFailure: true` suppresses them and advances to the next step.
          Clamping is NOT applied — fix the step definition.
        - Uses seconds, not minutes: sub-minute granularity (rate-limit spacing, backoff) cannot be expressed in minutes.
        - Returns null (same as noop). Use `ignoreFailure: true` to skip the step on semantic validation errors.
        - Example: pause 5 minutes between two delegate steps to respect a rate limit:
          ```json
          { "type": "sleep", "seconds": 300 }
          ```

        ### 18. signal_workflow
        Sends a Temporal signal to ANOTHER workflow, by workflow id. Use it to tell a workflow that
        is parked on `wait_for_signal` that the thing it was waiting for has resolved.
        ```json
        {
          "type": "signal_workflow",
          "workflowId": "{{input.WaiterWorkflowId | default: ''}}",
          "signalName": "blocker-resolved",
          "payload": { "decision": "approved", "blockerRef": "{{workflow.id}}" },
          "ignoreFailure": true
        }
        ```
        - `workflowId` (required): target workflow id — supports `{{template}}`. Targeting is by id
          only, never run id, so the signal follows continue-as-new and retries.
        - `signalName` (required): signal name — supports `{{template}}`
        - `payload`: object sent as the signal argument; values support template expressions
        - `ignoreFailure`: **defaults to `true` for this step type only.** The target may
          legitimately have closed, and a courtesy wakeup must never fail the workflow that sent it.
          Set `false` to make delivery failure fail the step.
        - An empty or unresolved `workflowId` is a logged SKIP, not an error — so a run started
          without a waiter id behaves exactly as it did before the step was added.
        - Implemented as a workflow command, not an activity: deterministic and replay-safe.
        - **Approver-only gates are refused.** `merge-approval`, `doc-review`, `design-approval`,
          `advisory-review` and `acceptance-decision` resolve a human approval and may only be sent from the dashboard. A
          definition naming one literally fails at definition LOAD; one that resolves to a reserved
          name through a template fails the workflow at execution. The refusal is NOT suppressed by
          `ignoreFailure` — an authorization check a definition can switch off with one flag is not
          an authorization check. `human-review` and `escalation-decision` are not gates and stay
          sendable.

        ### 19. fail
        Fails the run on purpose, with a message. Use it after a check (for example a `branch` on
        `statusVar`) when continuing would treat a failure as success.
        ```json
        { "type": "fail", "name": "stop_on_failed_delegate", "message": "implementation reported {{vars.impl_status}}" }
        ```
        - `message` (required): supports `{{template}}`. Missing or blank fails at load, naming the step.
        - Throws a non-retryable failure of type `ExplicitFail`. No activity, timer or command is scheduled.
        - **Unsuppressible within its run.** No `ignoreFailure` on any ancestor (`sequence`, `branch`,
          `loop`, `parallel`), at any depth, swallows it: the run closes Failed. `ignoreFailure: true`
          on the fail step itself is rejected at load.
        - **Per run.** A `fail` inside a child workflow fails that child. The parent's `child_workflow`
          step treats it like any child failure, so the parent's `ignoreFailure` still applies there.
          `fire_and_forget` children are not awaited and are unaffected.
        - **`parallel`.** Branches already started run to completion first, then the run fails;
          nothing after the `parallel` runs. Started siblings are not cancelled.
        - Ordinary failures are unchanged: anything other than `ExplicitFail` or the refusal is still
          swallowed by `ignoreFailure: true`.

        **Detecting an explicit fail.** Temporal visibility cannot filter by failure type, so:
        1. List Failed runs: `temporal workflow list --query "WorkflowType='<type>' AND ExecutionStatus='Failed'"`.
        2. Inspect one: `temporal workflow show --workflow-id <id>`. The last event is
           `WorkflowExecutionFailed` with `applicationFailureInfo.type = "ExplicitFail"` and the
           resolved message. The Temporal UI shows the same close event.
        3. Worker log: `UWE explicit fail in <id> at step <name>: <message>` names the step.
        4. Type `ReservedSignalName` is the approver-gate refusal; any other type is an ordinary failure.

        **Rollback order.** An engine without `fail` cannot load a definition containing it, nor replay
        a history that loaded one, and it silently ignores `statusVar`. So: (1) find every definition
        using `statusVar` or a `fail` step; (2) save versions without them; (3) let Running runs of those
        types that started earlier complete, or terminate them by operator decision; (4) only then
        revert the engine; (5) verify 0 Running runs of those types and that a new run loads.

        ---

        ## Template Engine

        Expressions use `{{expr}}` syntax evaluated at runtime.

        ### Scopes
        | Scope    | Description                                                    |
        |----------|----------------------------------------------------------------|
        | input.*  | Workflow input fields (e.g. `{{input.TargetAgent}}`)           |
        | vars.*   | Variables set by steps via `outputVar`                         |
        | config.* | FleetWorkflowOptions keys (e.g. `{{config.CtoAgent}}`)         |
        | workflow.* | This execution's own identity: `{{workflow.id}}`, `{{workflow.runId}}`, `{{workflow.type}}`. Read-only — `set_variable` writes into `vars`, so it cannot be shadowed. |

        ### Filters (pipe syntax)
        | Filter               | Description                                                              |
        |----------------------|--------------------------------------------------------------------------|
        | `\| default:"val"`  | Return fallback if expression is null or empty string                    |
        | `\| extract:'PATTERN'` | Regex match on string; returns first capture group if present, else full match |
        | `\| add:<int>`      | Checked signed integer addition; invalid input/argument and overflow fail |
        | `\| json`           | Parse the string value as JSON into a JsonElement (deserialize, not serialize) |

        ### Filter examples
        ```
        {{input.Description | default:"No description provided"}}
        {{vars.review_decision | extract:"Decision.*?(approved|rejected)"}}
        {{vars.raw_json_string | json}}
        {{config.CtoAgent | default:"cto"}}
        ```

        ### Full-expression optimization
        A template that is exactly `{{expr}}` (no surrounding text) returns the raw object —
        enabling arrays and objects to be passed between steps without stringification.

        ### Truthy evaluation (branch `on`, loop break conditions)
        Falsy: `false`, `null`, empty string, `"false"`, `"0"`, JsonElement null/undefined.
        Everything else is truthy.

        ### Bracket indexer
        Access a dictionary value by a dynamic key:
        ```
        {{config.agentPerspectives[cto]}}
        ```

        ---

        ## config.* Keys (FleetWorkflowOptions)

        | Key                     | Default                         | Description                                            |
        |-------------------------|---------------------------------|--------------------------------------------------------|
        | escalationTarget        | (env: FLEET_CTO_AGENT)          | Agent notified on workflow failures                    |
        | ctoAgent                | (env: FLEET_CTO_AGENT)          | The user-defined CTO agent — referenced by seed UWE workflows as `{{config.CtoAgent}}` |

        ---

        ## JSON Conventions

        - All step objects must have `"type"` (the discriminator field).
        - `outputVar` is always a literal identifier string — never a template expression.
        - `steps` array: used by `sequence`, `parallel` (static), and `loop`.
        - `args` (not `input`): used by `child_workflow`, `fire_and_forget`, `cross_namespace_start`.
        - `target` (not `agent`): delegate and delegate_with_escalation agent name.
        - `signalName` (not `signal`): wait_for_signal signal identifier.
        - `url` + `method` + `headers` + `body`: http_request fields.
        - `attributes` (dict, not name/value): set_attribute key-value map.
        - `on` + `cases` + `default` (not ordered conditions): branch step structure.
        - `maxIterations` (not count/while): loop iteration cap.
        - Integer search attributes (IssueNumber, PrNumber) must resolve to a parseable integer string.

        ---

        ## Minimal Complete Example

        ```json
        {
          "type": "sequence",
          "steps": [
            { "type": "set_attribute", "attributes": { "Phase": "delegating" } },
            {
              "type": "delegate",
              "target": "{{config.CtoAgent}}",
              "instruction": "Assess the following topic and respond with 'approved' or 'rejected': {{input.Topic}}",
              "outputVar": "assessment",
              "timeoutMinutes": 20
            },
            {
              "type": "branch",
              "on": "{{vars.assessment | extract:'(approved|rejected)'}}",
              "cases": {
                "approved": {
                  "type": "set_attribute",
                  "attributes": { "Phase": "approved" }
                }
              },
              "default": {
                "type": "set_attribute",
                "attributes": { "Phase": "rejected" }
              }
            }
          ]
        }
        ```
        """;

    [McpServerTool(Name = "get_uwe_reference")]
    [Description("Returns the full UWE (Universal Workflow Engine) reference: all 19 step types with exact JSON property names, template engine syntax, scopes, filters, config keys, and JSON conventions. Use this before designing or editing any UWE workflow definition.")]
    public string GetUweReference() => Reference;
}
