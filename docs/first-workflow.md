# From Web Chat to a reviewed pull request

Suppose an orders table shows 25 rows at a time. You ask for a CSV export. A reviewer tries a filter that matches 83 orders and finds only 25 in the file. Who fixes it, and how do you know which version you’re approving?

Select **Coding** in the [interactive examples](https://phleet.org/#demo) or [watch a real PR go through Phleet on YouTube](https://youtu.be/DIx7Y3GfmGc). The CSV scenario is illustrative. The steps below use the design-to-PR workflow included with a fresh install.

## Try the task with one agent

After [setup](setup.md), open **Web Chat** with your lead agent (the Co-CTO). You can skip GitHub and Telegram for this part. Send this prompt.

> Plan a CSV export for a filtered orders table. The table shows 25 orders per page. Give me three test cases with expected results. Stay in chat and don’t change files or start a workflow.

Look for a test with more than one page of results. Ask what the CSV should contain when the filter matches zero orders. This gives you acceptance criteria you can refine before granting repository access.

## Prepare a repository and reviewers

The next steps can create issues, push a branch, open a pull request and, with your approval, merge it. Choose a test repository where you want those changes. Adapt the prompt to a feature that exists there.

1. [Connect a GitHub App](projects.md#connect-github) in the setup wizard or **Settings → Integrations**. Give it access to the test repository and use **Settings → Repositories → Import from GitHub**. Choose a repository with CI so the workflow can check the commit.
2. Ask the Co-CTO to create a developer and a separate reviewer, or use **Agents → New agent**. Give each the [role, tools and project context](agents.md) it needs. Have the developer handle both design and implementation. The reviewer must be independent of the author and the Co-CTO.
3. Give the intended agents the [GitHub Env Refs](projects.md#agent-credentials-and-disconnecting). If you added GitHub after launching the agents, [reprovision](agents.md#creating-and-reprovisioning-agents) them to pick up the new configuration. Check that they can access the repository. The developer needs to write issues and branches and open PRs. The reviewer needs to read the issue and diff. The Co-CTO needs permission to merge. Agents can share a [provider](providers/README.md) or use different ones.

## Start a run in Web Chat

Replace the repository and agent names with yours.

> Start UweDesignToPrWorkflow for example-org/shop. Let users export all filtered orders to CSV across all pages. Use agent1 for design and implementation and agent2 for independent review. Keep human approval for both the design and the merge. Send me the run link.

Open **Workflows** in the dashboard. The design agent drafts a GitHub issue and the reviewer checks it. You can follow the conversation in chat. Make approval decisions in **Workflows**.

## Review the design

At **design-approval**, read the issue. Does it specify all matching orders, the columns to include and how to handle an empty result? Request changes if something is missing. Approve when the issue describes what you want built.

Approval starts a separate implementation run. If the first run says **Implementation started**, follow the implementation ID in **Workflows** to see the PR and its reviews.

## Decide what merges

In the CSV example, a reviewer catches the missing 58 rows. The developer fixes pagination and adds a regression test. Phleet runs independent review again and checks CI for the new commit.

At **merge-approval**, open the PR and check the diff, tests and commit. You have three choices.

| Decision | What happens |
| --- | --- |
| Request changes | Add a comment such as “Test that an empty result exports just the header.” The developer revises the PR and the new commit goes through review and CI again. |
| Reject | Give a reason. The workflow ends without merging. |
| Approve | The Co-CTO rechecks the PR and CI and attempts to merge only the commit you approved. Check the run result for confirmation. |

A separate push can change the PR while you’re reading it. Your approval does **not** transfer to that new commit. Inspect the run result and review the current revision before proceeding.

See [consensus review](workflows.md#consensus-review) for how multiple reviewers handle disagreements, or [edit a workflow](workflows.md#visual-workflow-editor) to adapt the process.
