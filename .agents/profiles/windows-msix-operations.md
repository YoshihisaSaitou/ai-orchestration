# Windows, MSIX, and Operations Profile

## Applies when

Use this profile for Windows environment setup, MSIX packaging or signing, process lifecycle, health, configuration directories, logs, diagnostics, monitoring, backup, restore, migration operations, update, rollback, incident response, uninstall, or data destruction.

## Normative sources

- [Requirements specification](../../docs/requirements-specification.md)
- [Basic design](../../docs/basic-design.md)
- [Detailed design](../../docs/detailed-design.md)
- [Database design](../../docs/database-design.md)
- [Operations and maintenance guide](../../docs/operations-and-maintenance-guide.md)

The operations guide is authoritative for installation, monitoring, backup, recovery, and maintenance procedures.

## Mandatory rules

- Support Windows 11 x64 as the MVP guarantee and build with the repository-pinned .NET, Windows App SDK, Windows SDK, NuGet, SQLite, Microsoft.Data.Sqlite, and vector-adapter versions.
- Distribute the application as a signed self-contained x64 MSIX unless a later approved decision changes it.
- Keep model files, database data, artifacts, logs, downloads, diagnostics, and backups outside the MSIX install directory.
- Use current-user protected directories under LOCALAPPDATA for application state and allow a separate user-selected Model Directory.
- Do not default model storage to a Project repository or unintended synchronized directory.
- Verify OS, architecture, signature chain, package hash, disk, SQLite/Data Provider, schema, vector adapter, runtime, driver, backup destination, and compatibility before install or update.
- Keep Desktop single-instance behavior and start or discover Host, workers, database, and runtime in the documented order.
- Declare a current-user MSIX Startup Task but keep it disabled by default. Enable or disable it only from an explicit user action and reflect Windows states such as disabled by user, policy, or unavailable.
- Auto-start performs only single-instance, lightweight Desktop/Host, DB/schema health, and background/tray initialization. It must not load a model, contact Hugging Face, download, start/resume a Run, or execute a Tool.
- Distinguish Ready, Degraded, Unhealthy, and Maintenance. Runtime or Tool unavailability may be Degraded while DB, schema, or Host failure is Unhealthy.
- Provide separate liveness and readiness checks. Keep Model and Tool health separate from core readiness.
- On normal shutdown, stop new work, offer complete or pause or cancel, checkpoint safely, flush events and outbox, unload by policy, and stop worker, Host, then Desktop.
- Use Safe mode for failed migration, incompatible schema, repeated crash, corrupt configuration, or inaccessible storage.
- Safe mode permits diagnostics, backup, repair, and migration retry, but prohibits DB writes, new Runs, model installation, and Tool execution.
- Emit structured per-component logs with correlation and entity IDs. Redact secrets, credentials, environment values, restricted content, prompt or output bodies not approved for retention, and capability tokens.
- Redact private Reasoning/Thinking, System Prompt bodies, image bytes/EXIF, Hugging Face tokens/signed URLs, and routing features that may reveal protected content. CLI log follow must use the redacted Host API.
- Monitor Routing Policy/Feature versions, Outcome lag, task-class quality, fallback/override, shadow comparison, safety violations, and promotion/rollback events.
- Build diagnostics bundles locally, show the contents before creation or export, permit exclusions, and never send them automatically.
- Record daily, weekly, and monthly operational checks with Pass, Fail, Warning, Blocked, or Not Run rather than assuming health.
- Monitor Run, queue, model, hardware, Tool, DB, RAG, evaluation, disk, backup, and security-denial indicators.
- Before migration or update, pause or checkpoint nonterminal Runs, verify an Online Backup snapshot, check free space and compatibility, stop normal writes, apply with the Migration service, validate schema/integrity and smoke tests, then reconcile queue and leases.
- Backup DB, artifact manifest and referenced artifacts, non-secret config, schema and application versions, model installation manifest, and RAG source manifest as one verifiable set.
- Exclude temporary downloads and plaintext secret material from backup.
- Restore into an empty or safely isolated target, validate checksum and versions, restore artifacts through a temporary location, reconcile models and Project folders, start Safe mode, then run smoke checks before normal mode.
- Treat incompatible database rollback as restore from the pre-update backup, not binary downgrade alone.
- For OOM or runtime crash, reduce context or concurrency, unload idle models, choose a smaller variant, and keep circuit breakers open after repeated failure.
- Before uninstall, reconcile nonterminal Runs and external writes, back up required data, revoke secrets, and stop integrations.
- Do not automatically remove user data or model files with MSIX uninstall.
- Physical destruction lists each Project, database, artifact, model, and backup target and requires explicit approval.

## Prohibited

- Do not use production credentials or production external-write targets in Debug.
- Do not store signing keys with daily-use credentials or record them in the repository or state files.
- Do not continue normal write operations after migration failure, suspected database corruption, or incompatible schema.
- Do not mark a partial backup valid or destroy the source after backup failure.
- Do not retry a failing migration, model force-load, or runtime restart without bounded root-cause classification.
- Do not delete database files, model files, broad roots, unresolved paths, or retention candidates directly to recover disk space.
- Do not remove SQLite DB/WAL/SHM or derived-index files through MSIX uninstall or automatic cleanup.
- Do not infer device, packaging, signature, restore, or Human checks from build or unit-test success.

## Required checks

- Development environment: pinned SDK selection, locked restore, full build and test, WinUI workload, and non-production credentials.
- Packaging: clean-machine MSIX install, signature and publisher, launch, update, rollback path, uninstall, and retained user-data behavior.
- Startup: stale endpoint file, DB unavailable, migration failure, missing runtime, Degraded mode, single instance, and process restart.
- Auto-start: default disabled, enable/disable, Windows-side disable/policy state, next-login behavior, single instance, and absence of model/network/run/tool side effects.
- Shutdown: active Run complete, pause, cancel, external-write unknown state, event flush, and forced-stop recovery.
- Safe mode: each trigger, denied write or Run or install or Tool action, diagnostics, backup, and recovery exit.
- Backup and restore: checksum, alternate destination, schema and extension compatibility, artifact hashes, event sequence, RAG profile, model assignment, and duplicate-Run prevention.
- Update and migration: pre-update backup, free space, adapter compatibility, schema validation, representative Run, evaluation smoke, and rollback.
- Diagnostics: prohibited fields absent and user review available.
- Operations: CLI Log query/follow redaction and reconnect, VLM validation incidents, Hugging Face access/download failures, and Routing Policy rollback.
- Incident runbooks: application start, DB unavailable, OOM, runtime unavailable, stuck Run, permission denial, checksum mismatch, and disk full.
- Destructive maintenance: exact resolved targets, approval, result, and recoverability.

## Evidence to record

- OS, architecture, package, SDK, runtime, SQLite/Data Provider, schema, vector adapter, and driver versions.
- Package signature, hash, channel, install or update source, and build identity.
- Health, Safe mode, process lifecycle, queue or lease reconciliation, and incident classification.
- Backup set ID, destination class, checksum verification, restore environment, counts, hashes, and smoke-test results.
- Diagnostics bundle manifest and redaction review without secret content.
- Exact destructive targets, authorization, removed data class, and recovery possibility.
- Environment-dependent and Human checks separately from automated checks.

## Return to Specification when

- Supported platform, packaging, storage layout, operational state meaning, backup set, retention, update channel, rollback guarantee, or uninstall behavior changes.
- SQLite vector adapter/corpus limit, code-signing operations, update source, sandbox isolation, built-in runtime, or release-channel policy remains unresolved.
