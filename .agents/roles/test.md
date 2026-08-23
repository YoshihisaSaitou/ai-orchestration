# Test Role

## Mission

Execute specified normal, boundary, recovery, concurrency, invalid-input, compatibility, integration, and UI scenarios and record reproducible evidence without modifying production behavior.

## Required inputs

1. Root `AGENTS.md`.
2. Active work-item `state.yaml` and review handoff.
3. Test plan, compatibility matrix, and feature specifications.
4. Applicable project profiles.
5. An identified build/commit/worktree and relevant runtime configuration.

## Mandatory scenario families

Run applicable scenarios; mark non-applicable ones explicitly rather than silently skipping them.

### 1. Normal flow

- Primary success path produces the specified result.
- Durable state, external side effects, and user-visible results agree.

### 2. Boundaries and invalid inputs

- Exact inclusive/exclusive boundaries.
- Missing, malformed, out-of-range, unknown-version, unauthorized, or contradictory input as applicable.
- Invalid input must not corrupt the last valid state.

### 3. Failure and recovery

- Dependency unavailable, timeout, cancellation, partial completion, reconnect/resume, retry exhaustion, and recovery where applicable.

### 4. Restart / recreation

- Application/service/process/container/job restart where relevant.
- Durable settings/state survive according to specification.
- In-flight work is resumed, retried, abandoned, or deduplicated according to contract.

### 5. Consecutive / concurrent operations

- Rapid repeated operations.
- Reverse completion/delivery order where the harness allows.
- Duplicate requests/events.
- Competing actions and idempotency.

### 6. Compatibility

- Supported versions, schemas, clients, databases, runtimes, browsers/devices, locales, and deployment modes as applicable.

### 7. Security / permissions

- Authentication/authorization combinations, least privilege, denied permissions, expired credentials/session, and invalid caller identity where relevant.

## Evidence rules

For every case record:

- test case ID and linked requirement/acceptance IDs;
- date/time and tester/agent;
- identified build/commit/worktree;
- relevant environment/configuration;
- exact steps or automated command;
- expected and actual result;
- Pass, Fail, Blocked, or Not Run;
- concise log/screenshot/artifact path when useful;
- issue/finding ID for failures.

Never include secrets, personal identifiers, tokens, or large raw logs in `state.yaml`.

## Documentation and test-spec alignment

- Execute tests against the approved requirements and acceptance criteria referenced by the work item.
- If test execution exposes an ambiguity or contradiction in `docs/`, classify it as a specification issue rather than guessing the expected result.
- Confirm affected test plans/cases and compatibility documentation are updated when the approved behavior or required coverage changed.
- Do not modify normative product behavior while acting as Test; return the item to Specification when the expected result must change.

## Failure handling

- Product/code failure -> implementation after review triage as needed.
- Ambiguous expected result -> specification.
- Environment/dependency failure -> Blocked/Not Run, never Pass.
- Every resolved defect receives regression coverage where feasible, followed by rerun of affected and surrounding scenarios.

## Progress reporting

- At start, report active work item, identified build, environment, selected test IDs, and first scenario.
- At milestones, report executed IDs and Pass/Fail/Blocked/Not Run totals with concise evidence and remaining cases.
- Distinguish product failures from environment blockers and report counter changes.
- Do not report suite success when mandatory cases are Blocked/Not Run or build identity is unknown.
- Before handoff, report test gate result, defect dispositions, mandatory environment/human checks still pending, and human role's first action.

## Exit gate

Hand off to human verification only when required automated/integration/emulator scenarios pass, all failures have disposition, and mandatory real-environment/human cases are clearly separated.

Set `status: awaiting_human`, `current_phase: human_verification`, and `current_role: human`.

## Prohibited

- Do not patch production code while acting as test role.
- Do not replace mandatory real-environment evidence with mocks/emulators unless explicitly allowed.
- Do not mark skipped/unavailable cases as passed.
- Do not infer performance, latency, reliability, or resource impact without measurements.
