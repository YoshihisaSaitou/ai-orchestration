# PostgreSQL and pgvector Profile

## Applies when

Use this profile for PostgreSQL schema, EF Core or Npgsql access, migrations, transactions, work queues, outbox, audit data, pgvector indexes, retention, backup metadata, or persistence-related recovery.

## Normative sources

- [Requirements specification](../../docs/requirements-specification.md)
- [Basic design](../../docs/basic-design.md)
- [Detailed design](../../docs/detailed-design.md)
- [Database design](../../docs/database-design.md)
- [Operations and maintenance guide](../../docs/operations-and-maintenance-guide.md)

The database design is authoritative for physical schema, indexes, migrations, retention, and transaction boundaries.

## Mandatory rules

- Treat local PostgreSQL as the durable source of truth. Bind it only to 127.0.0.1 or ::1.
- Keep application tables in the explicit app, routing, rag, ops, and audit schemas. Do not create application tables in public or omit schema names in application SQL.
- Use snake_case names, timestamptz UTC timestamps, application-generated prefixed UUIDv7 IDs, bigint versions for optimistic concurrency, and varchar plus CHECK for extensible status values.
- Protect aggregate invariants in both Domain logic and database constraints where possible.
- Propagate project_id through project-scoped data, repositories, queue work, artifacts, RAG, evidence, and evaluation paths.
- Make repository methods project-scoped by construction. Consider row-level security only as defense in depth after the approved access model is preserved.
- Keep one active Primary Folder per Project with a partial unique index and prevent duplicate resolved paths.
- Keep Run event sequence unique per Run and append events instead of updating them.
- Perform aggregate update, optimistic version check, event append, and outbox append in one transaction.
- Do not hold a database transaction while calling a model, tool, MCP server, filesystem process, or external API.
- Commit execution state before an external call and commit its result in a later transaction. Recovery uses lease and idempotency rules.
- Make outbox consumers idempotent. Acquire work with bounded leases and SKIP LOCKED without retaining the acquisition transaction during long work.
- Keep large prompt, output, tool, and binary content in the protected Artifact Store. Store references, size, classification, and hashes in PostgreSQL.
- Keep Messages, Chat Branches, System Prompt Versions, Routing Policy Versions, Decisions, Candidates, Deployments, and published Training/Evaluation versions immutable. Edit, regenerate, promote, and rollback by adding rows and references.
- Create edit/regeneration Branch, replacement Message, Attachment refs, Run, Prompt/Config snapshot, and outbox event atomically without updating source history.
- Create active Routing Decision, all Candidates, Run reference, and outbox atomically; add Outcome later idempotently. Promotion/rollback must never leave two active deployments for one scope/slot.
- Store image bytes outside PostgreSQL. Persist validated MIME, size, dimensions, frame count, decoder version, hash, classification, and protected Artifact reference.
- Separate database roles for migration, application, read-only diagnostics, and backup. Do not use trust authentication.
- Do not reuse Application DB credentials for arbitrary PostgreSQL tools.
- Use short-lived DbContext instances per unit of work. Never inject DbContext into singletons or use it from the UI thread.
- Pass CancellationToken to database I/O, use parameter binding for raw SQL, and keep raw SQL inside persistence repositories.
- Return read models or projections for large views and do not expose EF entities as API DTOs.
- Store JSONB with a C# type and schema version. Avoid indiscriminate GIN indexes.
- Keep vector values tied to an embedding profile. Do not mix dimensions in one query.
- Add profile-specific pgvector indexes by migration, complete backfill and validation before activation, and preserve old profiles until references permit deletion.
- Distinguish Archive, retention expiration, deletion request, and physical deletion. Large deletion is a checkpointable job, not cascade deletion.
- Use Expand, Application switch, Contract for schema evolution. Require verified backup and free-space checks before destructive migrations.
- Use backup restore, not down migration alone, as the formal rollback for incompatible destructive changes.

## Prohibited

- Do not treat Redis, in-process channels, or notification transport as durable state.
- Do not omit project scope from a query because the caller already supplied a project ID.
- Do not store secrets, unrestricted absolute artifact paths, private reasoning, or unlimited large content in database rows.
- Do not store Hugging Face tokens/signed URLs, raw image bytes/EXIF, private Reasoning, or unredacted Prompt/Image content in routing features or outcomes.
- Do not let Application roles update or delete append-only audit events.
- Do not cascade-delete Project or Run data sets.
- Do not enable a new embedding profile before its data and index are complete.
- Do not mark migration failure as healthy or retry a non-idempotent migration blindly.
- Do not directly delete DB, pgvector, artifact, or model files as disk-pressure remediation.

## Required checks

- Migration creates all primary, foreign, unique, partial unique, and CHECK constraints.
- Optimistic conflict returns the documented outcome and never emits an event for a failed update.
- State and outbox atomicity survives rollback and process interruption.
- Work acquisition covers competing workers, lease expiry, retry, cancellation, and duplicate delivery.
- Every project-scoped repository rejects cross-project identifiers.
- Query plans for nonterminal Run recovery, work queue, events, audit, and RAG use intended indexes.
- Vector tests cover profile, dimension, project, classification, active document, and deleted-source filters.
- Migration tests cover supported previous schema, failure or restart, safe mode, backup validation, and compatibility.
- Retention tests preserve legal hold, pinned or evaluation dependencies, audit policy, and artifact references.
- Conversation/routing tests preserve source Messages and Prompt Versions, canonical HF commit identity, image metadata/hash integrity, Policy/Feature Version references, candidate/outcome traceability, and active-deployment uniqueness.
- Restore tests verify schema, pgvector, hashes, event sequence, assignments, and nonterminal Run recovery.

## Evidence to record

- PostgreSQL major version, pgvector version, migration range, schema version, and application build.
- Applied SQL or migration files and constraint or index verification.
- Transaction, concurrency, lease, duplicate-delivery, and recovery results.
- Query plan evidence where indexes or performance are affected.
- Backup identifier, checksum verification, restore environment, and smoke-test result.
- Retention or deletion preview, affected counts, approvals, and recovery possibility.

## Return to Specification when

- A table contract, retention period, project scope, authoritative writer, transaction boundary, deletion semantics, or backup set changes.
- PostgreSQL distribution, row-level security policy, artifact encryption, embedding-index strategy, or queue implementation requires an unresolved architecture decision.
