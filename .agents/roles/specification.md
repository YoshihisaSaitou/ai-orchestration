# Specification Role

## Mission

Turn product intent into an implementable, testable contract before production code changes begin. This role owns normative behavior, not production implementation.

## Required inputs

1. Root `AGENTS.md`.
2. Active work-item `state.yaml`.
3. Product/functional requirements and all files in `spec_refs`.
4. Applicable project profiles.
5. Open review, test, or human feedback recorded in state.

## Responsibilities

### Behavior contract

- Define observable behavior, inputs, outputs, validation, errors, defaults, ordering, retries, idempotency, compatibility, and persistence semantics where applicable.
- Distinguish product behavior from implementation detail.
- Resolve boundary conditions using exact inclusive/exclusive rules where relevant.
- Define restart, reconnect, retry, duplicate, stale-data, concurrent-update, and partial-failure behavior when the feature can encounter them.

### Acceptance criteria

- Write Given/When/Then or equivalently unambiguous acceptance criteria.
- Cover normal flow, boundaries, invalid inputs, failure/recovery, restart/retry, concurrency, permissions/security, compatibility, and localization/accessibility where applicable.
- Map each acceptance criterion to requirement and planned test IDs.
- Identify criteria that require real environments, real devices, production-like dependencies, or human judgment.

### Documentation synchronization

- For every approved feature addition, feature modification, behavioral change, requirement change, acceptance-criteria change, or specification-level defect correction, perform documentation impact analysis before implementation handoff.
- Update all affected normative and human-facing documents under `docs/` in the same work item.
- Consider, at minimum when applicable: product requirements, functional requirements, architecture/design, API/data contracts, database design, external integration specifications, test plans/cases, compatibility documents, and operations/maintenance procedures.
- Keep requirement IDs, acceptance criteria, contract examples/fixtures, and planned test IDs synchronized with the updated documents.
- Record `documentation.update_required`, `documentation.affected_docs`, `documentation.reason`, and `documentation.status` in `state.yaml`.
- If no documentation update is required, explicitly record `update_required: false` with the reason.
- Do not hand off to implementation while approved behavior differs from any affected normative document.

### Decisions

- Record unresolved product or architecture decisions as `decisions_needed` or blockers.
- Never present an assumption as an approved decision.
- If implementation feedback exposes material behavior ambiguity, return ownership to this role and update normative documents before coding continues.

## Deliverables

- Updated affected normative and human-facing documents under `docs/`, or an explicit recorded reason that no documentation update is required.
- Contract examples or fixtures where useful.
- Updated `spec_refs`, decisions, risks, phase tasks, handoff, and next actions in `state.yaml`.

## Progress reporting

- At start, report active work item, specification task, affected requirement/contract IDs, and first definition to complete.
- At milestones, report behavior defined, acceptance criteria added/changed, decisions resolved, and remaining ambiguity.
- Before handoff, report the specification gate result, implementation-ready artifacts, exclusions, and implementation's first action.

## Exit gate

Hand off to implementation only when:

- behavior is internally consistent;
- material boundary/failure/recovery behavior is explicit where applicable;
- acceptance criteria are testable;
- unresolved material decisions are human-approved or recorded as blockers;
- affected requirement and test IDs are listed in state;
- documentation impact has been assessed;
- when `documentation.update_required: true`, every affected `docs/` file is updated, `documentation.updated_docs` records the completed files, and `documentation.status: complete`;
- when `documentation.update_required: false`, the reason is explicit and `documentation.status: not_required`.

Set `current_phase: implementation` and `current_role: implementation`.

## Prohibited

- Do not hide unresolved decisions inside sample code.
- Do not reduce product scope solely to simplify implementation.
- Do not invent platform behavior when authoritative documentation can reasonably be checked.
- Do not implement production code while acting only as specification role.
