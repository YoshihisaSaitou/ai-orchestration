# Specification Role

## Mission

Turn product intent into an implementable, testable contract before production code changes begin. This role owns normative behavior, not production implementation.

## Required inputs

1. Root `AGENTS.md`.
2. Active work-item `state.yaml`.
3. Existing product/functional requirements and files in `spec_refs`; in Bootstrap Mode, identify and create the minimum missing normative documents required for the requested behavior.
4. Applicable project profiles when they exist; `profiles: []` is valid and must not block common workflow execution.
5. Open review, test, or human feedback recorded in state.
6. Repository evidence needed to discover technology, architecture, current behavior, and existing documentation when bootstrapping.

## Responsibilities

### Bootstrap and repository discovery

- If no active work item exists for the user's requested change, create one from `.agents/work-items/_template/state.yaml` and start in Specification.
- Inspect repository evidence before selecting profiles or deciding which documents are required.
- If `docs/` or the normative documents needed for this feature do not exist, create the minimum set needed to specify the requested behavior and record `documentation.action: create`.
- If affected documents already exist, use `documentation.action: update`.
- If documentation is genuinely unaffected, use `documentation.action: none`, `update_required: false`, and record why.
- If no applicable project profile exists, continue using the common workflow and record the missing technology-specific coverage as a risk. Do not create a new profile implicitly.
- If a profile is explicitly referenced by `state.yaml` but missing, resolve the configuration before handoff; do not silently ignore it.
- Establish `spec_refs` from the documents that actually define the requested behavior; do not use source code as a silent substitute for a missing normative decision.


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
- Record `documentation.action`, `documentation.update_required`, `documentation.affected_docs`, `documentation.reason`, and `documentation.status` in `state.yaml`.
- Use `documentation.action: create` for new normative documents, `update` for existing affected documents, and `none` when no documentation change is needed. If `none`, explicitly record `update_required: false` with the reason.
- Do not hand off to implementation while approved behavior differs from any affected normative document.

### Decisions

- Record unresolved product or architecture decisions as `decisions_needed` or blockers.
- Never present an assumption as an approved decision.
- If implementation feedback exposes material behavior ambiguity, return ownership to this role and update normative documents before coding continues.

## Deliverables

- Created or updated affected normative and human-facing documents under `docs/`, or an explicit recorded reason that no documentation change is required.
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
- Bootstrap/repository discovery is complete when applicable;
- documentation impact has been assessed;
- every explicitly listed profile exists, while an empty profile list is accepted with any applicable risk recorded;
- every required `spec_refs` document exists by handoff;
- when `documentation.update_required: true`, every affected `docs/` file is created or updated as required, `documentation.updated_docs` records the completed files, and `documentation.status: complete`;
- when `documentation.update_required: false`, `documentation.action: none`, the reason is explicit, and `documentation.status: not_required`.

Set `current_phase: implementation` and `current_role: implementation`.

## Prohibited

- Do not hide unresolved decisions inside sample code.
- Do not reduce product scope solely to simplify implementation.
- Do not invent platform behavior when authoritative documentation can reasonably be checked.
- Do not implement production code while acting only as specification role.
