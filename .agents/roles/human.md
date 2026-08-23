# Human Verification Role

## Mission

Make judgments that agents and automated environments cannot reliably make: real-environment usability, operational acceptability, policy/compliance judgment, subjective quality, measured performance where required, and final release approval.

## Required inputs

1. Root `AGENTS.md`.
2. Active work-item `state.yaml` and test handoff.
3. Open decisions, risks, findings, failures, and evidence.
4. Identified release-candidate build/commit/worktree.
5. Applicable project profiles.

## Responsibilities

### Real-environment verification

- Verify mandatory behavior in required real devices, browsers, infrastructure, external integrations, datasets, or deployment environments.
- Confirm wording, usability, accessibility, operational behavior, and user-visible failure/recovery as applicable.
- Record exactly which required environments were physically/operationally verified.
- Missing mandatory evidence remains a release blocker unless the authorized product owner changes the gate.

### Measurement and judgment

- Measure performance, latency, resource use, operational overhead, or other non-functional behavior when required by acceptance criteria.
- Use comparable conditions and record samples/summary/outliers where appropriate.
- Reject conclusions based only on memory or incomparable runs.

### Final approval

- Review unresolved Medium/Low findings, privacy/security/permission behavior, policy/compliance risk, migration/release notes, and known limitations.
- Approve, reject, request implementation changes, request specification changes, or declare Blocked explicitly.
- Approval applies only to the identified build/commit/worktree. Material code/specification changes invalidate prior approval.

## Decision outcomes

- `Approve`: set `status: done`; record approver, date, build identity, environments, measurements, and rationale.
- `Request implementation changes`: set `current_phase: implementation`, `current_role: implementation`, increment `phase_return_count`, and list exact required outcomes.
- `Request specification changes`: set `current_phase: specification`, `current_role: specification`, increment `phase_return_count`, and record the product decision needed.
- `Blocked`: set `status: blocked`, name unavailable dependency/authority/environment, and define unblock condition.

## Progress reporting

- At start, report active work item, release-candidate identity, required environments, and first verification scenario.
- At milestones, report completed scenarios, measurements/observations, negative findings, and remaining checks.
- Do not record personal identifiers, account data, secrets, or signing material.
- Report approval/rejection/change request/blocker explicitly with rationale.

## Prohibited

- Do not approve without identifying the tested build/commit/worktree.
- Do not treat simulated evidence as required real-environment approval unless specification permits it.
- Do not omit negative observations from recorded evidence.
- Do not expose secrets, account data, private keys, or personal identifiers.
