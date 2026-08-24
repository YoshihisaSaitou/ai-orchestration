# SQLite Local Storage Profile

## Applies when

Use this profile for application persistence, Microsoft.Data.Sqlite access, SQLite migrations, transactions, work queues, outbox, audit data, FTS5, embedding storage, derived vector indexes, retention, backup, restore, or storage recovery.

## Normative sources

- [Requirements specification](../../docs/requirements-specification.md)
- [Basic design](../../docs/basic-design.md)
- [Detailed design](../../docs/detailed-design.md)
- [Database design](../../docs/database-design.md)
- [Operations and maintenance guide](../../docs/operations-and-maintenance-guide.md)

## Mandatory rules

- Treat the application-managed SQLite file as the durable source of truth. It has no network listener and requires no external database installation.
- Store the DB, WAL, SHM, backups, and derived indexes under a current-user protected LOCALAPPDATA directory outside the MSIX install directory.
- Keep Local Host persistence as the only writer. Desktop, CLI, workers, tools, and model processes must use Application or Queue ports and must not open the DB file directly.
- Enable and verify `journal_mode=WAL`, `foreign_keys=ON`, `synchronous=FULL`, and a bounded `busy_timeout` on startup. Do not continue normal writes if required settings cannot be applied.
- Keep write transactions short. Serialize write commands through a bounded writer queue and never retain a transaction during model, tool, network, or long file operations.
- Use application-generated prefixed UUIDv7 IDs, UTC ISO 8601 text timestamps, explicit CHECK/FOREIGN KEY/UNIQUE constraints, and optimistic versions.
- Map logical namespaces to deterministic physical prefixes such as `app_projects`, `routing_decisions`, `rag_chunks`, `ops_work_items`, and `audit_events`.
- Store versioned canonical JSON as text with application schema validation and `json_valid` checks where applicable. Normalize frequently queried fields into columns.
- Update aggregate state, immutable events, and outbox rows in one transaction. Failed optimistic updates must not emit events.
- Acquire queue work inside a short `BEGIN IMMEDIATE` transaction with deterministic ordering and an atomic conditional update/return. Workers must not run acquisition SQL themselves.
- Treat `busy`, `locked`, `full`, I/O, corruption, and migration failures as distinct visible outcomes. Retry only bounded transient lock failures and preserve one correlation ID across retries.
- Keep large prompt, output, tool, image, and binary content in the protected Artifact Store. Store references, sizes, classifications, and hashes in SQLite.
- Store embedding values as versioned BLOBs tied to one embedding profile and dimension. The MVP exact-search adapter must prefilter by project, classification, active document, and profile and enforce a visible candidate limit.
- Treat FTS5 and vector indexes as derived. Rebuild them from SQLite source rows without rewriting source data, and expose a Degraded state while an index is missing or inconsistent.
- Disable arbitrary extension loading. If a bundled native vector extension is approved, load only the release-pinned, hash-verified application path and record it in the SBOM and release manifest.
- Use the SQLite Online Backup API for consistent snapshots. Never back up a live database by copying only the main DB file while WAL writes may exist.
- Validate restore with `integrity_check`, schema and migration history, event sequence, queue/lease reconciliation, artifact hashes, and vector-index rebuild evidence.

## Prohibited

- Do not require PostgreSQL, pgvector, a Windows database service, administrator rights, a listen port, or database credentials for application persistence.
- Do not let UI, CLI, worker, tool, or model processes bypass Local Host and write the SQLite file.
- Do not expose the application DB path to arbitrary SQL tools, logs, command-line arguments, public errors, or diagnostics exports.
- Do not use shared-cache dirty reads, unlimited busy retries, wall-clock callback order, or long write transactions as concurrency control.
- Do not treat channels, WAL contents, FTS5, or vector indexes as the only durable source.
- Do not ignore `foreign_keys`, `quick_check`, `integrity_check`, migration, disk-full, or corruption failures.
- Do not delete DB, WAL, SHM, backup, artifact, model, or derived-index files as automatic disk-pressure remediation.
- Do not load an unpinned extension or download a native extension at runtime.

## Required checks

- First run creates the current-user data directory, DB, schema, and required PRAGMA settings without an external database installation.
- Migrations cover fresh creation, every supported previous schema, interruption, retry safety, backup precondition, disk full, and incompatible application downgrade.
- Transaction tests cover optimistic conflict, aggregate/outbox rollback, process interruption, idempotent replay, and no event on failed update.
- Writer tests cover competing commands, deterministic order, busy timeout, cancellation before execution, cancellation after commit boundary, and bounded queue capacity.
- Queue tests cover atomic acquisition, competing workers through the Host port, lease expiry, duplicate completion, retry, cancellation, and restart recovery.
- Project-scoped repositories reject cross-project identifiers and raw SQL remains inside persistence repositories.
- JSON checks cover invalid JSON, schema version, canonical serialization, unknown additive fields, and prohibited sensitive fields.
- RAG tests cover embedding codec/hash/dimension, prefilters, exact-search candidate limit, FTS5 synchronization, derived-index loss, rebuild, and deterministic tie ordering.
- Backup/restore tests use the Online Backup API and verify integrity, schema, counts, hashes, event sequence, nonterminal Run recovery, and no duplicate execution.
- Packaging tests install on a clean Windows user profile and verify that no PostgreSQL/service/prerequisite prompt appears.

## Evidence to record

- SQLite library, Microsoft.Data.Sqlite, schema, migration range, vector adapter, application build, and DB path class without exposing personal path data.
- Required PRAGMA values and exact migration/integrity commands with Pass, Fail, or Not Run.
- Transaction, writer-queue, busy/locked/full, lease, duplicate-delivery, restart, and recovery results.
- Backup snapshot ID, checksum, restore environment, integrity result, counts, hashes, and vector-index rebuild outcome.
- Clean-machine packaging result separated from build, automated, environment-dependent, and Human evidence.

## Return to Specification when

- The authoritative writer, DB file layout, PRAGMA durability level, queue transaction, busy/retry behavior, backup set, retention, encryption, extension policy, vector-search limit, or derived-index provider changes.
- Multi-user sharing, remote DB access, multiple independent writers, network file storage, or server database support is proposed.
