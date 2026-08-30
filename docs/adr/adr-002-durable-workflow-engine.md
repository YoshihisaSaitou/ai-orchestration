# ADR-002: SQLite-backed durable workflow engine

- Status: Accepted
- Date: 2026-08-27
- Decision owner: Human and architecture
- Scope: MVP sequential orchestration

## Context

The application already uses the Local Host as the only SQLite writer and persists Run state, ordered Run events, Outbox messages, work items, leases, routing decisions, Plans, Tasks, and dependencies. Selecting another workflow framework now would duplicate these authorities, introduce a second recovery model, and weaken deterministic replay.

## Decision

The MVP Workflow Engine is a custom C# durable state machine implemented behind Application ports. SQLite is the authoritative workflow store. `ops_work_items`, Run/Task optimistic versions, leases, checkpoints, and Outbox rows define ordering and recovery; in-process channels are wake-up mechanisms only.

The Local Host is the only writer. Orchestrator Workers use authenticated Local Host Queue/Workflow endpoints and never open the database. State changes, the next ordered public Event, and the matching Outbox message commit in one short transaction. Model and Tool calls always run outside database transactions.

MVP execution is sequential. A Run has one accepted Plan and at most one running Task Attempt. Ready Tasks are selected by canonical `plan_position`, then Task ID. Duplicate requests replay only when their durable identity and current/prior optimistic version match. Undefined transitions fail visibly.

Task Attempt loss is recovered by reacquiring the same running Attempt after its lease expires. A completed failed Attempt consumes one Task attempt. A retryable failure returns the Task to `ready` only while `attempt_count < max_attempts`; otherwise the Task becomes `failed`. Successful completion releases dependent Tasks only when every dependency is `succeeded`.

The first Worker generation slice uses the same Attempt as the generation idempotency boundary. The Worker renews the Run work and Attempt leases while a local model call runs outside every database transaction. Lease loss, Run cancellation, or process shutdown cancels the call and leaves terminal authority to the Local Host; an expired lease permits same-Attempt regeneration because the call has no external write. Only an identical canonical terminal result may replay after commit.

The bounded post-Task fold remains Local Host-owned. When all Tasks succeed, exactly one DAG sink with a successful public generation result becomes a persisted answer-candidate reference; the Run advances only to `criticizing`, the execution work completes, and one review work item is queued atomically. This does not bypass Critic, Verifier, Judge, or final-answer authority. When a Task exhausts its attempts, remaining nonrunning Tasks are cancelled and the Run/execution work fail atomically. A versioned Run-task outcome row is the exact replay authority for response-loss recovery.

The first Critic boundary is also Local Host-owned and provider-independent. A Worker must explicitly acquire `run.review.v1`; default execution acquisition does not consume Review work. The valid lease owner may read a protected, derived `critic-context-v1` and commit one canonical `critic-result-v1`. Accepted critique queues verification, a repairable blocking critique consumes one bounded Run revision and queues revision, and a critical safety rejection or exhausted revision budget fails the Run. Critique persistence, Run/work state, next work, Event, and Outbox are atomic, while protected text is excluded from public payloads. Model invocation, revision execution, verification, judging, and final-answer publication remain separate boundaries.

## Consequences

- Workflow behavior is deterministic and recoverable from the SQLite source of truth.
- There is no framework-specific Domain dependency or second scheduler database.
- Parallel workers, debate workflows, and framework adapters remain Post-MVP changes requiring a later ADR.
- External writes still require idempotency or explicit reconciliation; an expired lease alone is not proof that an external action did not happen.

## Rejected alternatives

- In-memory-only state machine: cannot satisfy restart recovery.
- A second workflow framework database: creates competing authorities and transaction gaps.
- Callback completion order: is nondeterministic and conflicts with durable versions/sequences.
