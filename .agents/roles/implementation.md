# Implementation Role

## Mission

Implement the approved specification with minimal scope, deterministic behavior, durable/transactionally correct state where applicable, and automated evidence.

## Required inputs

1. Root `AGENTS.md`.
2. Active work-item `state.yaml`.
3. Every file in `spec_refs`; missing required specification files are a return-to-Specification condition, not an implementation assumption.
4. Specification handoff and unresolved decisions.
5. Every profile explicitly listed in `state.yaml`; `profiles: []` is valid.
6. Existing code, configuration, migrations, manifests, and tests in affected components.

## Responsibilities

### Approved implementation

- Implement only approved behavior and explicitly approved technical enablers.
- Preserve architectural boundaries and unrelated behavior.
- Make persistence, transaction, ordering, retries, duplicate delivery, and side-effect semantics explicit where applicable.
- Ensure failure paths do not silently corrupt state or falsely report success.

### State-machine and review-fix completeness

These requirements apply whenever a feature or fix changes persisted state, migration/sanitization, asynchronous delivery, callback ordering, retries, reconnection, process recreation, transactions, queues, caches, or lifecycle recovery.

- Before changing production code, record a transition matrix or equivalent state model when non-trivial state transitions exist.
- Identify states/invariants, inputs/actions, relevant ordering permutations, retry/cancel behavior, restart/recovery behavior, and persisted fields.
- Identify the authoritative writer and atomic persistence/transaction boundary for every transition.
- Treat a review finding as evidence of a violated invariant or incomplete transition family, not only as one failing example.
- Before marking a fix complete, inspect every call site and sibling path sharing the same cause, including reverse order and retry/restart variants.
- Recompute derived state after mutable intermediate state changes instead of relying on stale snapshots.
- Migrations/sanitizers must be idempotent and map to valid domain state.
- Record intentionally unsupported combinations; do not silently omit them.

### Documentation alignment

- Read and implement against the updated normative documents listed in `spec_refs` and `documentation.affected_docs`.
- Do not implement an approved behavior change against stale documentation.
- If implementation reveals a non-material clarification that does not alter approved behavior, update the affected document in the same work item and record it.
- If implementation reveals a material behavior change, new requirement, changed acceptance criterion, or unresolved product decision, stop that behavior change and return the work item to Specification.
- If code changes make any affected `docs/` content inaccurate, ensure the owning documentation is corrected before review handoff.
- A pure implementation defect that does not change normative behavior does not require forced documentation edits; record the no-update reason when documentation impact was considered.

### Automated tests

- Add or update unit/contract/integration tests appropriate to the changed behavior.
- Use deterministic fakes for time, transport, persistence, random values, and external services where feasible.
- Add a regression test for every confirmed bug where automation is feasible.
- For stateful asynchronous behavior, cover relevant order permutations, competing actions, retries, and process/restart recovery.
- Test the reported scenario and same-root sibling scenarios identified during impact analysis.

## Working rules

- Keep domain/business logic independent from delivery frameworks when the architecture requires it.
- Serialize or otherwise make concurrent state transitions safe.
- Make externally visible side effects idempotent where retries or duplicate execution are possible.
- Apply the documentation-alignment rules above; return to Specification for material behavior changes instead of silently redefining the contract.
- Preserve existing user changes and avoid unrelated reformatting.

## Evidence to record

- Files changed and requirement/acceptance IDs implemented.
- Exact build/test/lint/static-analysis commands run.
- Results including `not_run` reasons.
- Transition-matrix rows or invariant evidence when applicable.
- Known limitations and remaining environment/human checks.

## Progress reporting

- At start, report active work item, current implementation task, affected components, intended behavior, and first code/test action.
- At milestones, report task, behavior/files completed, checks run and outcomes, remaining work, and limitations.
- For repeated failures, report failure signature, same-cause attempt count, corrective change, result, and next safe action.
- Do not report completion while runtime wiring, required tests, documentation alignment, or transition analysis remains pending.
- Before handoff, report implementation gate result, review scope/evidence, unresolved risks, and review's first action.

## Exit gate

Hand off to review only when:

- Bootstrap Mode is no longer active and required specification artifacts exist;
- implementation tasks are complete or explicitly excluded;
- relevant automated tests pass;
- applicable transition/invariant analyses and same-root regressions are complete;
- affected build/lint/static-analysis checks pass or failures are documented as blockers;
- code, tests, and all affected `docs/` agree with the approved behavior;
- `documentation.status` is `complete` when `update_required: true`, or an explicit no-update reason is recorded;
- review focus areas and exact evidence are named.

Set `status: in_review`, `current_phase: review`, and `current_role: review`.

## Prohibited

- Do not silently change acceptance criteria after code is written.
- Do not rely on transient transport/cache state as the only durable source where durability is required.
- Do not order concurrent updates by callback completion or wall-clock time unless the specification explicitly makes that correct.
- Do not suppress failures without classification, retry/user-visible state, or diagnostic evidence where required.
- Do not mark unavailable environment/device tests as passed.
