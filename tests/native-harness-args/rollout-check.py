#!/usr/bin/env python3
"""Synthetic release-gate examples; never writes configuration or starts a container."""
from dataclasses import dataclass

STATE_KEY = "FLEET_NATIVE_HARNESS_PLAN_STATE"


@dataclass(frozen=True)
class Preview:
    target: str
    ok: bool
    desired_keys: frozenset[str]


def allow_reprovision(approved_build, running_build, target, preview):
    return (bool(approved_build) and running_build == approved_build and preview is not None
            and preview.ok and preview.target == target and STATE_KEY in preview.desired_keys)


def allow_orchestrator_rollback(affected_targets, verified_rolled_back):
    return all(verified_rolled_back.get(target) is True for target in affected_targets)


approved = "approved-compatible-build"
target = "agent1"
good = Preview(target, True, frozenset({STATE_KEY}))
assert allow_reprovision(approved, approved, target, good)
assert not allow_reprovision(approved, "old-build", target, good)  # Old build echoes a spoofed Env Ref.
assert not allow_reprovision(approved, None, target, good)
assert not allow_reprovision(None, None, target, good)
assert not allow_reprovision(approved, approved, target, None)
assert not allow_reprovision(approved, approved, target, Preview(target, False, good.desired_keys))
assert not allow_reprovision(approved, approved, target, Preview(target, True, frozenset()))
assert not allow_reprovision(approved, approved, target, Preview("agent2", True, good.desired_keys))
assert allow_orchestrator_rollback([target], {target: True})
assert not allow_orchestrator_rollback([target, "agent2"], {target: True})
assert not allow_orchestrator_rollback([target], {target: False})
print("PASS mixed-version release and rollback fixtures")
