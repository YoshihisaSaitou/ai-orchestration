# Agent Orchestration Profile

## Applies when

Use this profile for Complexity Router, Planner, Worker, Critic, Verifier, Judge, Workflow Engine, Run or Task state, retries, checkpoints, queues, recovery, public answers, or agent contracts.

## Normative sources

- [Requirements specification](../../docs/requirements-specification.md)
- [Basic design](../../docs/basic-design.md)
- [Detailed design](../../docs/detailed-design.md)
- [Database design](../../docs/database-design.md)

## Mandatory rules

- Keep Agent, Task, Tool, Workflow, Evaluation, Evidence, and Memory as independent concepts.
- Preserve the approved Run states and transitions. Reject undefined transitions instead of coercing them.
- Persist the configuration and instruction snapshot when a Run starts.
- Store each state transition and its Run event or outbox message in one database transaction.
- Use run ID plus expected version for optimistic concurrency and prevent duplicate transitions.
- Keep SQLite work items, leases, checkpoints, and outbox as the durable queue source. Local Host is the single writer; workers use the authenticated Queue port. In-process channels and optional caches are wake-up or acceleration mechanisms only.
- Perform model and tool calls outside database transactions. Commit running state first, then commit the outcome in a separate transaction.
- Recover expired leases and interrupted nonterminal Runs without blindly duplicating external writes.
- Planner output is a validated DAG. Reject cycles, missing dependencies, unavailable capabilities, and configured-size violations.
- The MVP defaults are at most 12 Tasks and dependency depth 5 unless an approved setting narrows them or a specification change approves another limit.
- Respect independent Run, Task, and Tool retry budgets. Defaults are two Run revisions, two Task attempts, and two Tool retries, bounded by administrator limits.
- Router decisions combine deterministic task, tool, breadth, verification, risk, and context features. LLM classification may assist but cannot override safety rules.
- Separate Feature Extraction, hard eligibility filters, the exchangeable Routing Policy, Outcome recording, and Policy Registry. A policy receives only candidates that already passed capability, VLM, data-locality, safety, resource, and availability filters.
- MVP production routing uses a versioned deterministic policy. Store Feature Schema Version, redacted Feature Snapshot, every candidate/filter reason/score, selected route/workflow/role/model/budget, Policy Version, decision reason, and later Outcome.
- The same deterministic Policy Version, Feature Snapshot, and candidate set must replay to the same decision, including a fixed tie-break order. Configuration changes create a new Policy Version and preserve an approved rollback target.
- Treat learned routing and automatic optimization as Post-MVP. Train only on approved, provenance-preserving, consent/retention/redaction-governed datasets after sufficient evaluation data exists.
- A learned candidate must pass offline replay, shadow execution that cannot affect production, task-class quality/resource gates, zero safety violations, Human-approved promotion, monitoring, and rollback readiness.
- Simple requests avoid unnecessary agents. High or Critical risk forces Verifier and Approval policy regardless of score.
- Agent-to-agent contracts use versioned structured fields. Free-form summaries are explanatory, not the authoritative contract.
- Permit at most one bounded schema-repair attempt for invalid structured model output unless the approved contract says otherwise.
- Planner creates a plan but cannot approve the final answer. Critic requests revisions but does not replace Human approval. Verifier produces explicit observed status. Judge cannot approve dangerous actions.
- Keep Worker self-evaluation separate from Judge evidence. Prefer model-family diversity for Critic or Judge when policy and available models allow it.
- Judge compares requirement coverage, factual support, logic, format, safety, evidence, and independence. It must not select solely by majority vote.
- Safety failure and material unresolved contradiction are hard rejection gates.
- Keep verified, contradicted, unknown, error, and not_run distinct through persistence, events, UI, and final evidence.
- Separate public final answers and citations from private agent context and non-public reasoning.
- Propagate cancellation to child work, save safe checkpoints, and reconcile external writes whose final state is unknown.

## Prohibited

- Do not introduce unbounded agent loops, retries, Tasks, parallelism, token use, time, or resource consumption.
- Do not let a model change workflow policy, tool permission, approval scope, or deterministic safety routing.
- Do not let deterministic, learned, shadow, or automatically optimized Routing Policies bypass hard filters, Tool permissions, data locality, resource ceilings, or Human approval.
- Do not train on secrets, prompt/image bodies without approved retention/consent, private reasoning, rejected/quarantined input, or outcomes lacking provenance.
- Do not treat Judge, Critic, or model confidence as deterministic verification.
- Do not convert retry-limit completion into an unconditional success; record completion reason and unresolved uncertainty.
- Do not expose chain-of-thought or require its persistence.
- Do not infer recovery ordering from wall-clock callback completion when versions, sequences, or leases define authority.
- Do not mark unknown, not_run, inaccessible, or error as verified.

## Required checks

- State-transition table: every allowed transition, every prohibited transition, cancellation, pause, resume, retry limit, and terminal-state immutability.
- Ordering and concurrency: duplicate event, duplicate work-item delivery, competing transition, expired lease, Host restart, worker restart, and cache loss.
- DAG: cycle, missing dependency, maximum Task count, maximum depth, unavailable capability, and only-ready scheduling.
- Router: all score boundaries, simple no-extra-agent behavior, high-risk override, selected reason, and budget.
- Routing policy: feature-schema compatibility, hard-filter precedence, deterministic replay/tie-break, candidate completeness, outcome idempotency, version immutability, promotion gate, shadow non-interference, and rollback.
- Agent contracts: valid and invalid schema, one repair attempt, cancellation, timeout, and version compatibility.
- Judge and Verifier: contradiction gate, safety gate, retry budget, evidence gaps, and distinct verification statuses.
- Recovery: idempotent external write or explicit reconciliation for unknown outcomes.
- Evaluation: compare quality together with latency, GPU, retry, and failure rate under fixed snapshots.

## Evidence to record

- Transition matrix or equivalent invariant model.
- Authoritative writer and atomic transaction boundary for each changed state.
- Run, Task, Tool, deadline, retry, and resource budgets.
- Model, prompt, workflow, tool, RAG, and application snapshot identifiers.
- Routing Policy/Feature Schema versions, complete candidate/filter decision, selected route/model/workflow, Outcome metrics, Dataset/Promotion/Rollback references.
- Recovery, duplicate-delivery, cancellation, and external-write reconciliation results.
- Public evidence and verification status without private reasoning.

## Return to Specification when

- A state, transition, role authority, retry limit, score boundary, Judge gate, public completion meaning, or recovery behavior changes.
- A Feature Schema, training-data consent/retention rule, routing metric, learned-policy promotion threshold, or rollback trigger changes.
- Workflow engine selection, checkpoint format, parallel-worker semantics, or debate behavior lacks an approved ADR or remains an open decision.
