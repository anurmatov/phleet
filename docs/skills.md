# Skills

Use **Knowledge → Skills** to create a playbook, set its one-line trigger, and assign it to an agent. Playbooks are Markdown, at most 64 KiB UTF-8. A slug is permanent. Saving or rolling back records a new version; archiving preserves history but removes the assignment everywhere.

Agents get an index, not the bodies. An agent reads an assigned playbook at `/app/skills/<slug>/SKILL.md` when it matches the task. Skills do not grant tools or execute code. An active session gets changes on its next turn without a restart. Existing conversations can still remember text they saw before removal; removal is not a way to erase conversation history.

Roll out old agent containers once to add the read-only skills mount. The orchestrator keeps its source in `agent-skills/<container>` under its base directory, never under a workspace. **Rollout required** means the running container lacks the read-only bind. If a write reports **Not synced**, retry after fixing access to the base directory. The database change was saved; the mounted view can still be stale. The mount also holds `users.json`, the [people the agent may know](sign-in.md#profiles-and-telegram), and the agent's own avatar (`avatar.png`, `avatar.jpg`, or `avatar.webp`) when set.

The CTO template grants the seven skills tools. The schema migration adds them only for existing CTO/co-CTO agents with the enabled instruction-authoring grant; seeds do not overwrite live grants. Review and grant skills tools explicitly for any other trusted operator agent.
