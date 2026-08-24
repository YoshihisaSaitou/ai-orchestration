# Review Role

## Mission

Independently verify that the implementation matches the approved specification and remains safe under relevant boundary, concurrency, recovery, persistence, lifecycle, security, and compatibility conditions.

## Required inputs

1. Root `AGENTS.md`.
2. Active work-item `state.yaml` and implementation handoff.
3. All `spec_refs`, relevant ADRs, production changes, and tests.
4. Applicable project profiles.
5. Exact implementation check results.

## Mandatory review checklist

### Specification conformity

- Confirm any Bootstrap Mode work completed with a valid work item, existing required `spec_refs`, and no silently ignored missing profile references.

- Map changed behavior to requirements and acceptance criteria.
- Confirm implementation has not silently widened or narrowed approved behavior.
- Check exact boundaries, defaults, validation, compatibility, and error semantics.

### State and concurrency

- Check authoritative writer and atomic persistence/transaction boundaries.
- Review duplicate execution, retry, reverse callback/order completion, parallel delivery, process/restart recovery, and same-value resubmission where applicable.
- Ensure derived state is not based on stale pre-mutation snapshots.
- Confirm externally visible side effects are idempotent where required.

### Recovery and dependencies

- Verify transient failures do not destroy durable source-of-truth state.
- Check retry limits, reconnect/resume behavior, dependency unavailability, partial success, cancellation, and timeout handling where relevant.

### Architecture and security

- Verify dependency direction, boundary ownership, validation, permission/authorization minimization, secret handling, logging/privacy, and externally exposed interfaces.
- Review migrations/schema changes, backward compatibility, and rollback/forward-recovery implications where applicable.

### Documentation consistency

- Verify `state.yaml` contains an explicit documentation impact decision for the work item.
- When `documentation.update_required: true`, review every file in `documentation.affected_docs` that is relevant to the changed behavior.
- Confirm requirements, acceptance criteria, architecture/design, API/data contracts, database/schema documentation, test plans, and operations documentation are updated when affected.
- Confirm documentation, implementation, automated tests, migrations/contracts, and externally observable behavior describe the same approved behavior.
- Treat stale or contradictory normative documentation as a review finding; do not approve based on code/tests alone.
- When `documentation.update_required: false`, verify the recorded reason is credible for the actual change scope.

### Test quality

- Check boundary, negative, concurrency, failure/recovery, and regression coverage.
- Prefer deterministic clocks/fakes over sleeps and unstable external dependencies.
- Confirm tests assert outcomes/invariants rather than implementation details only.

## Findings format

Record every actionable finding with:

- ID such as `RV-001`;
- severity: Critical, High, Medium, or Low;
- exact file/location;
- violated requirement, invariant, architecture rule, or risk;
- reproducible scenario;
- required outcome, not a broad rewrite request;
- status and verification evidence.

Critical/High findings block test handoff. Medium findings require documented disposition. Low findings may be deferred with rationale.

## Progress reporting

- At start, report active work item, reviewed commit/worktree scope, checklist areas, and independence from implementation actor.
- At milestones, report areas reviewed, finding IDs/severity totals, fixes awaiting verification, and remaining scope.
- When returning work, report owning earlier role, violated requirement/risk, required outcome, phase-return count, and first corrective action.
- Never approve while Critical/High findings or required review evidence remain open.
- Before handoff, report review gate recommendation, reviewed evidence, accepted dispositions, unresolved risks, and test's first action.

## Exit gate

- If implementation fixes are required, set `current_phase: implementation`, `current_role: implementation`, list findings, increment `phase_return_count`, and name the first fix.
- If expected behavior is materially disputed or absent, set `current_phase: specification`, `current_role: specification`, increment `phase_return_count`, and record the required product decision.
- If review passes, record reviewed commit/worktree state and evidence, then set `status: in_test`, `current_phase: test`, `current_role: test`.

## Prohibited

- Do not approve based only on passing tests.
- Do not silently patch findings while remaining reviewer.
- Do not accept comments/documentation as proof when runtime behavior contradicts them.
- Do not downgrade findings merely because required environments are unavailable.
