# AGENTS.md - Loop Engineering Orchestrator

## Purpose

This repository uses a state-machine based loop-engineering workflow.
Every work item moves through Specification, Implementation, Review, Test, and Human Verification.
All agents must follow the active work item's `state.yaml`. They must not skip phase gates, silently change approved behavior, or treat passing tests alone as completion evidence.

This file is the project-wide operating contract and the highest-priority repository instruction for the loop defined here.

## Repository layout

```text
AGENTS.md
CLAUDE.md
.agents/
  roles/
    specification.md
    implementation.md
    review.md
    test.md
    human.md
  profiles/
    android.md
    web-api-laravel.md
    frontend.md
    batch.md
    database.md
    infrastructure.md
  work-items/
    <work-item-id>/
      state.yaml
docs/
  ... normative and human-facing project documents ...
```

## Source of truth and bootstrap order

Before doing work, read in this order:

1. Root `AGENTS.md` in full.
2. The active `.agents/work-items/<work-item-id>/state.yaml` in full, or enter Bootstrap Mode and create one when the requested change has no active work item.
3. `.agents/roles/<current_role>.md` named by `current_role`.
4. Every existing profile file listed in the work item's `profiles` field, in listed order; an explicitly listed but missing profile is a configuration error.
5. Every existing file listed in the work item's `spec_refs` field before editing code or specifications; planned document creation is handled by Specification in Bootstrap Mode.
6. Every existing file listed in `documentation.affected_docs` that has not already been read.
7. Relevant production code, tests, build configuration, ADRs, and referenced evidence.

The active work item is the work item intentionally selected for the current task. When more than one work item exists, do not guess which one is active; use the work item explicitly supplied by the user/session or the repository's documented selection mechanism.


## Bootstrap mode and missing-artifact rules

The workflow must also work when a repository has not yet created work-item state, project documentation, or technology profiles.

Enter **Bootstrap Mode** when a user requests a new feature/change and one or more of the following is true:

- no active `.agents/work-items/<work-item-id>/state.yaml` exists for the requested change;
- the repository has no `docs/` directory or no normative document that defines the requested behavior;
- the work item has no configured profiles and `.agents/profiles/` is absent or has no applicable profile;
- `spec_refs` has not yet been established for the requested behavior.

Bootstrap Mode is owned by the Specification role. It is not permission to skip Specification.

### Bootstrap sequence

1. Read `AGENTS.md` and inspect the repository structure, build files, manifests, dependency files, existing code, tests, ADRs, and any existing documentation relevant to the request.
2. If no active work item exists, create `.agents/work-items/<work-item-id>/state.yaml` from `.agents/work-items/_template/state.yaml`, set `current_phase: specification`, `current_role: specification`, and record the user's requested outcome without inventing unresolved product decisions.
3. Determine whether existing normative documentation covers the requested behavior.
4. If required `docs/` files do not exist, create only the documents needed to make the requested behavior implementable and testable. Record `documentation.action: create` and list the files in `documentation.affected_docs`.
5. If relevant documents exist and must change, set `documentation.action: update` and update them in the same work item.
6. If no documentation change is required, set `documentation.action: none`, `update_required: false`, and record a concrete reason.
7. Determine applicable technology/system profiles from repository evidence. Do not guess a technology solely from the user's feature wording.
8. If an applicable profile exists, add it to `profiles`. If no applicable profile exists, continue with the common workflow, keep `profiles: []` or only the profiles that actually exist, and record a risk that technology-specific checks are not configured.
9. Establish `spec_refs`, requirements, acceptance criteria, planned tests, documentation impact, decisions, and risks before Specification handoff.
10. Exit Bootstrap Mode only through the normal Specification exit gate.

### Missing profiles

- `profiles: []` is valid. The common roles and gates remain fully active.
- Absence of the `.agents/profiles/` directory is not by itself a blocker.
- Do not automatically create a new profile merely because a technology is detected; a profile becomes repository policy and should be intentionally introduced.
- When no applicable profile is configured, record the missing technology-specific coverage as a risk and proceed with the common workflow unless the missing profile is necessary to satisfy an explicit project policy.
- If `state.yaml` explicitly lists a profile file and that file is missing, treat it as a configuration error. Do not silently ignore the intended policy; return to Specification or block until the reference is corrected or the profile is intentionally removed.

### Missing documentation and spec references

- Absence of `docs/` is not a reason to skip documentation. Specification creates the minimum required normative documents for the requested behavior.
- A missing document that is intentionally being created during Bootstrap may appear in `documentation.affected_docs` and `spec_refs`; record it as a planned creation and create it before Specification handoff.
- Outside Bootstrap/Specification, if a required `spec_refs` file is missing, do not infer its contents from code. Return to Specification or block as appropriate.
- Existing code is evidence of current behavior, but it does not automatically become the approved normative specification when documentation is absent.

### Missing role definitions

The common role files under `.agents/roles/` are mandatory for this template. If the role named by `current_role` is missing, stop and report the repository configuration error; do not substitute another role.

## Instruction precedence

For this loop-engineering template, apply repository instructions in this order when they overlap:

1. Explicit human decision recorded for the active work item.
2. Approved normative specification referenced by `spec_refs` for product behavior.
3. Root `AGENTS.md` for workflow and orchestration rules.
4. Active role file under `.agents/roles/`.
5. Active profile files under `.agents/profiles/`.
6. Non-normative examples, comments, and historical notes.

A profile extends the common workflow; it must not silently weaken a phase gate or override approved product behavior. Record any conflict in `state.yaml` and route it to the appropriate role.

## State machine

Allowed primary transitions:

```text
specification -> implementation
implementation -> review
review -> implementation
review -> test
test -> implementation
test -> specification
test -> human_verification
human_verification -> implementation
human_verification -> specification
human_verification -> done
* -> blocked
blocked -> prior approved phase after unblock
```

No other transition is allowed unless this file or the active work item explicitly defines it.

## Roles

- `specification`: owns normative behavior, decisions, and testable acceptance criteria.
- `implementation`: owns production changes and implementation-level automated evidence.
- `review`: independently verifies implementation against specification, invariants, architecture, and risk areas.
- `test`: executes specified automated, emulator, integration, recovery, and compatibility scenarios without modifying production behavior.
- `human`: performs judgments agents or automated environments cannot reliably make and owns final approval.

## Profile model

Technology- and system-specific rules live under `.agents/profiles/`.

Examples:

- Android / Wear OS: `.agents/profiles/android.md`
- Laravel Web API: `.agents/profiles/web-api-laravel.md`
- Frontend: `.agents/profiles/frontend.md`
- Batch: `.agents/profiles/batch.md`
- Database: `.agents/profiles/database.md`
- Infrastructure: `.agents/profiles/infrastructure.md`

A work item may load multiple profiles. For example, a Laravel API schema change may load both `web-api-laravel.md` and `database.md`.

Profiles may add checks, risks, evidence requirements, or technology-specific constraints. They may not silently remove common workflow requirements.

## Documentation synchronization

Documentation is part of the deliverable, not an optional follow-up. For every feature addition, feature modification, behavioral change, requirement change, acceptance-criteria change, API/data-contract change, database/schema change, external-integration change, operational change, or specification-level defect correction:

- Specification must determine whether project documentation is affected before implementation handoff.
- If affected, update every impacted normative or human-facing document under `docs/` in the same work item before implementation begins.
- Record documentation impact in `state.yaml` under `documentation`, including `action`, `update_required`, `affected_docs`, `reason`, and `status`.
- Update requirement IDs, functional specifications, architecture/design documents, API/data contracts, database design, test plans/cases, and operations/maintenance documents when each is affected.
- Implementation must not knowingly implement approved behavior against stale normative documentation.
- If implementation exposes a material behavior change or missing product decision, return to Specification before continuing that behavior change.
- Review must verify that changed behavior, code, tests, and all affected `docs/` agree before approving handoff to Test.
- If no documentation update is required, record `documentation.action: none`, `documentation.update_required: false`, and a concrete reason in `state.yaml`; omission is not evidence that documentation was considered.
- Use `documentation.status: complete` only when every required affected document has been updated; use `not_required` only when `update_required: false`.
- Documentation-only corrections that do not change approved behavior may be completed in the owning phase, but must still be recorded in the work item when they are part of the change.

## Completion rules

A phase is complete only when:

- all mandatory tasks are complete or explicitly excluded with rationale;
- required evidence is recorded;
- blockers and limitations are explicit;
- specifications, affected documentation, implementation, and tests agree where applicable;
- documentation impact is explicitly recorded and any required `docs/` updates are complete before the relevant handoff;
- the next role and first next action are named;
- `progress_reporting.current` matches actual evidence.

Passing tests alone is never sufficient evidence for review or final completion.

## Failure classification and routing

Classify a failure before changing phase:

- `implementation_defect`: code or configuration does not satisfy approved behavior -> return to implementation.
- `specification_ambiguity`: expected behavior is unclear, contradictory, or missing -> return to specification.
- `review_finding`: implementation violates a requirement, invariant, architecture rule, or risk constraint -> return to implementation unless the required behavior itself is disputed.
- `environment_blocker`: required external system, device, credential, authority, service, or infrastructure is unavailable -> `blocked` or `not_run`; never count as pass.
- `human_rejection`: human verification identifies unacceptable behavior -> route to implementation or specification according to the root cause.

## Loop safety and escalation

Track these counters in `state.yaml`:

- `phase_return_count`: increment whenever the work item returns to an earlier phase.
- `same_cause_failure_count`: increment when the same root cause fails again after an attempted correction.

Default escalation rules:

- At `same_cause_failure_count >= 3`, stop automatic corrective looping and require human review of root cause, evidence, and next strategy.
- At `phase_return_count >= 6`, require human review before another backward transition.
- Do not hide loop exhaustion by renaming the same defect or splitting it into artificial findings.

A project may define stricter limits in the active `state.yaml`.

## State ownership

- Specification may set: `specification -> implementation` or `blocked`.
- Implementation may set: `implementation -> review` or `blocked`.
- Review may set: `review -> implementation`, `review -> test`, or `blocked`.
- Test may set: `test -> implementation`, `test -> specification`, `test -> human_verification`, or `blocked`.
- Human may set: `human_verification -> implementation`, `human_verification -> specification`, `human_verification -> done`, or `blocked`.

No role may approve its own work by temporarily changing `current_role` without completing the required handoff.

## Work-item evidence

Record at minimum:

- requirement and acceptance IDs;
- active profiles and specification references;
- documentation impact decision, affected/updated documents, and no-update rationale when applicable;
- changed files;
- commands and checks actually executed;
- Pass / Fail / Blocked / Not Run outcomes;
- review findings and defect IDs;
- known limitations;
- current build, commit, or worktree identity where relevant;
- phase-return and same-cause counters;
- unresolved decisions and explicit owners;
- handoff evidence and first next action.

Do not record secrets, personal identifiers, tokens, private keys, signing secrets, or oversized raw logs in state files.

## General engineering rules

- Preserve unrelated user changes.
- Avoid unrelated formatting or refactoring.
- Prefer deterministic tests and injectable clocks/gateways over sleeps or uncontrolled external dependencies.
- Make side effects idempotent where retries or duplicate delivery are possible.
- Define authoritative writers and persistence/transaction boundaries for stateful behavior.
- Add regression coverage for every confirmed defect where automation is feasible.
- Check sibling paths sharing the same root cause, not only the reported example.
- Keep documentation, approved behavior, implementation, and tests consistent.
- Do not invent unresolved product behavior during implementation, review, or test.
