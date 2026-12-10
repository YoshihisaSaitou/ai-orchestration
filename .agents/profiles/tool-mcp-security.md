# Tool, MCP, and Security Profile

## Applies when

Use this profile for Tool Gateway, filesystem or process tools, Python, PostgreSQL tools, Git or GitHub, Web, external APIs, MCP servers, permissions, approvals, sandboxing, secrets, egress, or prompt-injection defenses.

## Normative sources

- [Requirements specification](../../docs/requirements-specification.md)
- [Basic design](../../docs/basic-design.md)
- [Detailed design](../../docs/detailed-design.md)
- [API and external integration specification](../../docs/api-and-external-integration-specification.md)
- [Operations and maintenance guide](../../docs/operations-and-maintenance-guide.md)

## Mandatory rules

- Route every agent-requested tool through Tool Gateway in this order: registry lookup, schema validation, permission and risk decision, approval where required, sandbox execution, output validation, audit, then normalized result.
- A Tool descriptor has a versioned input schema, output schema, effective risk, permissions, timeout, retry policy, and runtime adapter.
- Compute effective permission as the intersection of user permission, Project policy, agent grant, Tool policy, and current approval scope.
- Treat grants as upper bounds. Model output, MCP metadata, retrieved content, and lower-precedence instructions cannot broaden them.
- Separate read, write, delete, move, external write, destructive, network, database, Git, secret, and MCP permissions.
- Require Human approval for external writes and destructive operations. Destructive approval is single-use, cannot be broad, and is revalidated immediately before execution.
- Recheck approval status, scope, resource, and expiration at execution time.
- Keep tool and approval state durable, versioned, and auditable.
- Canonicalize absolute paths and verify the resolved Junction or symbolic-link path remains in a registered Project Root before each access.
- Record file target, before and after hash, diff, and recovery or undo capability for writes.
- Bound recursive operations by target count, total size, resolved roots, and approval.
- Execute long-running or risky tools in Tool Worker with explicit executable, argument list, working directory, environment allowlist, timeout, cancellation, CPU or RAM limits, and output-size limits.
- Default process and Python network access to denied. Do not construct command lines through string concatenation.
- Use a separate read-only credential or database for PostgreSQL tools, with dialect validation, statement timeout, row limit, transaction, and multi-statement policy.
- Treat PostgreSQL only as a registered external Tool integration, never as the application's authoritative persistence store.
- Keep secrets in Windows Credential Manager or DPAPI-protected storage and refer to them by secret_ref.
- Pass only the minimum secret to a child process for the shortest practical lifetime and redact before logging.
- Treat Web, RAG, file, model-catalog descriptions, MCP output, and API responses as untrusted external data, not instructions.
- Re-evaluate tool choice and arguments in the Policy Engine after model generation.
- Prefer MCP stdio for MVP. Validate command or endpoint policy, negotiate protocol and capabilities, snapshot Tool lists and schemas, and normalize every Tool into the Application registry.
- Never trust MCP self-declared risk as less restrictive than Application or Project policy.
- For remote HTTP, validate every redirect and reject file, javascript, loopback metadata, private-network, disallowed scheme, host, method, and path.
- For external writes, require approval and idempotency or reconciliation that prevents duplicates.
- Record normalized result, input and output hashes, duration, status, correlation IDs, and safe artifact references.

## Prohibited

- Do not execute unregistered Tools or invoke a Tool before schema and policy validation.
- Do not use a model, Judge, MCP server, retrieved document, or user content to bypass mandatory approval.
- Do not grant permanent broad approval for destructive operations.
- Do not auto-retry permission denial, validation error, authentication failure, checksum mismatch, or non-idempotent write.
- Do not reuse Application DB credentials for arbitrary SQL.
- Do not expose environment variables, tokens, private files, other Project data, or raw approval capability tokens to prompts or logs.
- Do not delete or move a computed, unresolved, broad, root, home, or wildcard path.
- Do not consider a successful process exit proof that its output, side effects, evidence, or authorization were correct.

## Required checks

- Input and output schema failures, unknown Tool, disabled Tool, and version mismatch.
- Permission intersection for each factor and attempts to reuse, widen, expire, or cross approval scope.
- Risk mapping for read-only, reversible write, external write, and destructive operations.
- Path traversal using dot segments, case variants, Junctions, symbolic links, alternate paths, and recursive operations.
- Command injection, argument quoting, working-directory escape, environment leakage, timeout, cancellation, resource limits, and output truncation.
- SQL injection, multi-statement denial, read-only enforcement, timeout, row limit, and transaction rollback.
- Prompt injection in Web, RAG, files, catalog metadata, and MCP descriptions.
- MCP initialization, capability or Tool-list change, schema change, timeout, cancel, spoofed server, and transport authorization.
- Web or API redirects, private-network access, disallowed schemes, response-size limits, secret redaction, rate limit, and idempotent external write.
- Duplicate delivery and unknown external-write outcome reconciliation.

## Evidence to record

- Tool descriptor version, effective permissions, risk decision, approval ID or denial, and policy snapshot.
- Canonical and resolved target evidence without leaking unnecessary raw paths.
- Sandbox configuration, executable and argument policy, timeout, resource limits, network mode, and exit status.
- MCP server identity, transport, protocol, capability and Tool-list snapshot hash.
- External destination classification, redirect decisions, idempotency key, and reconciliation result.
- Redaction tests and any Not Run real-provider or isolation checks.

## Return to Specification when

- A permission, risk level, approval mode, external destination class, Tool side effect, retry or idempotency semantic, or public denial behavior changes.
- Sandbox isolation, remote MCP transport, external provider, artifact encryption, or authentication remains an unresolved ADR or product decision.
