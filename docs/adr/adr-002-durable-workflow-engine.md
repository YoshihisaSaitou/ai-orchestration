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

## Consequences

- Workflow behavior is deterministic and recoverable from the SQLite source of truth.
- There is no framework-specific Domain dependency or second scheduler database.
- Parallel workers, debate workflows, and framework adapters remain Post-MVP changes requiring a later ADR.
- External writes still require idempotency or explicit reconciliation; an expired lease alone is not proof that an external action did not happen.

## Rejected alternatives

- In-memory-only state machine: cannot satisfy restart recovery.
- A second workflow framework database: creates competing authorities and transaction gaps.
- Callback completion order: is nondeterministic and conflicts with durable versions/sequences.

