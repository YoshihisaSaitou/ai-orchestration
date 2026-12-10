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

The first production Planner consumer reads protected `planner-context-v1` only while it owns the `run.execute.v1` Lease, invokes the explicitly configured local Runtime outside every transaction, and submits only a strictly parsed `task-plan-v1` through the existing Plan commit authority. One schema-repair generation is permitted inside the same deadline. Cancellation or Lease loss cancels generation without durable Plan mutation; exhausted invalid output or normalized Runtime failure atomically fails the Run/work and emits only a safe public code.

Task Attempt loss is recovered by reacquiring the same running Attempt after its lease expires. A completed failed Attempt consumes one Task attempt. A retryable failure returns the Task to `ready` only while `attempt_count < max_attempts`; otherwise the Task becomes `failed`. Successful completion releases dependent Tasks only when every dependency is `succeeded`.

The first Worker generation slice uses the same Attempt as the generation idempotency boundary. The Worker renews the Run work and Attempt leases while a local model call runs outside every database transaction. Lease loss, Run cancellation, or process shutdown cancels the call and leaves terminal authority to the Local Host; an expired lease permits same-Attempt regeneration because the call has no external write. Only an identical canonical terminal result may replay after commit.

The bounded post-Task fold remains Local Host-owned. When all Tasks succeed, exactly one DAG sink with a successful public generation result becomes a persisted answer-candidate reference; the Run advances only to `criticizing`, the execution work completes, and one review work item is queued atomically. This does not bypass Critic, Verifier, Judge, or final-answer authority. When a Task exhausts its attempts, remaining nonrunning Tasks are cancelled and the Run/execution work fail atomically. A versioned Run-task outcome row is the exact replay authority for response-loss recovery.

The Critic boundary is also Local Host-owned and provider-independent. A Critic-enabled Worker explicitly acquires `run.review.v1`; default execution acquisition does not consume Review work. The valid lease owner reads protected `critic-context-v1`, invokes the explicit local Runtime outside every transaction, permits one structural repair inside the same deadline, and submits only a strictly validated `critic-result-v1`. Accepted critique queues verification, a repairable blocking critique consumes one bounded Run revision and queues revision, and a critical safety rejection or exhausted revision budget fails the Run. Oversized Context, exhausted invalid output, and normalized Runtime failure use a distinct atomic generation-failure commit rather than impersonating a safety rejection. Critique or failure persistence, Run/work state, optional next work, Event, and Outbox are atomic, while protected text is excluded from public payloads.

The first Verifier consumer is deterministic and provider-independent. A Verifier-enabled Worker explicitly acquires `run.verify.v1`, reads protected `verification-context-v1`, and submits a strictly bounded `verification-result-v1`; it does not start a model, network request, arbitrary process, or external tool. This slice classifies the whole candidate as one claim, verifies only complete decimal arithmetic expressions and JSON syntax, and records every unsupported candidate as `not_run`. The Local Host revalidates and atomically commits a replay-authoritative verification batch, claim, result, completed work, Run=`judging`, one `run.judge.v1` work item, ordered public events, and matching Outbox rows. Candidate, claim, and observed text never enter public payloads. Revision execution, Judge execution, external evidence verification, and final-answer publication remain separate boundaries.

## Consequences

- Workflow behavior is deterministic and recoverable from the SQLite source of truth.
- There is no framework-specific Domain dependency or second scheduler database.
- Parallel workers, debate workflows, and framework adapters remain Post-MVP changes requiring a later ADR.
- External writes still require idempotency or explicit reconciliation; an expired lease alone is not proof that an external action did not happen.

## Rejected alternatives

- In-memory-only state machine: cannot satisfy restart recovery.
- A second workflow framework database: creates competing authorities and transaction gaps.
- Callback completion order: is nondeterministic and conflicts with durable versions/sequences.
