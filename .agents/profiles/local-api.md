# Local API and Contract Profile

## Applies when

Use this profile for ASP.NET Core Local Host endpoints, typed clients, authentication, endpoint discovery, SSE events, API DTOs, errors, retries, idempotency, versioning, or integration contracts.

## Normative sources

- [Requirements specification](../../docs/requirements-specification.md)
- [Basic design](../../docs/basic-design.md)
- [Detailed design](../../docs/detailed-design.md)
- [API and external integration specification](../../docs/api-and-external-integration-specification.md)

## Mandatory rules

- Bind Local Host only to 127.0.0.1 or ::1. Reject 0.0.0.0, LAN addresses, and public interfaces.
- Select the port at startup and write base URL, process ID, start time, token reference, and API version to an endpoint file readable only by the current user.
- Validate the endpoint-file process ID and health before a client trusts it.
- Generate a cryptographically random session token of at least 256 bits for each Host lifecycle. Send it only as an Authorization bearer token.
- Keep tokens out of URLs, command-line arguments, logs, errors, and persisted public events.
- Validate Host and Origin for state-changing requests and do not enable general-purpose CORS.
- Keep the public prefix versioned at /api/v1. Version events independently as event.name.v1.
- Use UTC ISO 8601 timestamps, prefixed UUIDv7 IDs, opaque cursor paging, and endpoint-specific sort allowlists.
- Use Idempotency-Key for message/run start, message edit/regeneration, image upload, model installation, routing promotion/rollback, evaluation start, and external writes. Scope keys by current user, endpoint, and project.
- Return the stored response for the same key and request hash; return conflict for the same key with a different request hash.
- Use ETag and If-Match for concurrent updates. Treat mismatches as explicit precondition failures.
- Normalize errors to code, message, retryable, correlation_id, and safe details with the documented HTTP mapping.
- Keep Desktop and CLI behind the typed Client and Contracts boundary. They must not write the database or call Model Runtime directly.
- Propagate cancellation and deadlines through Host, worker, model, and tool boundaries. A child deadline must not exceed its parent Run deadline.
- Keep circuit breakers isolated per provider, endpoint, or tool.
- SSE sequence is monotonically increasing per Run. Clients persist the last applied sequence, reconnect with after_sequence, and ignore duplicates.
- Emit heartbeats without exposing secrets, unredacted tool arguments, private model output, or internal reasoning.
- Keep Chat Folder, System Prompt Version, edit/regeneration Branch, validated image attachment, Reasoning mode, and Routing Policy contracts explicitly versioned. Edit/regeneration endpoints append a branch and never mutate source Message/Run records.
- Accept image attachments only through bounded multipart validation and return validated metadata/reference, never raw image bytes in events or logs.
- Expose only public answer deltas. Provider Reasoning/Thinking deltas are not SSE or Log events.
- Log-query/follow endpoints return redacted Application records, and Startup settings report the effective Windows state instead of assuming a requested state was applied.
- Routing Decision responses identify Feature Schema/Policy Version, candidates, hard-filter reason codes, scores, selection, and Outcome without prompt/image/secret/private-reasoning content.
- Additive fields must remain safe for clients that ignore unknown fields. Field removal or semantic change requires a major contract version.

## Prohibited

- Do not expose Local Host outside loopback.
- Do not accept client-supplied project scope as authoritative without server-side authorization.
- Do not expose stack traces, credentials, environment variables, prompt bodies, private agent output, or raw capability tokens.
- Do not retry validation errors, authorization failures, authentication failures, or non-idempotent writes automatically.
- Do not use transport state or SSE delivery as the durable source of Run state.
- Do not change an existing field meaning under the same major API or event version.

## Required checks

- Authentication: missing, invalid, expired, rotated, and cross-process token cases.
- Endpoint discovery: stale process ID, inaccessible file, wrong ACL, unhealthy Host, and restart.
- API: validation, paging bounds, sort allowlist, ETag, idempotency, error mapping, and cancellation.
- Chat/media: project and branch scope, immutable edit/regenerate, System Prompt Version, JPEG/PNG/WebP validation, attachment expiry, VLM and Reasoning unsupported errors.
- Routing/operations: deterministic decision fixture, outcome link, promotion concurrency/approval, rollback, redacted Log follow, and effective Startup state.
- SSE: ordered delivery, duplicate delivery, resume after disconnect, heartbeat, terminal event, and authorization.
- Security: non-loopback bind rejection, Host and Origin validation, secret redaction, cross-project ID access, and public-error content.
- Compatibility: old client with additive fields, unsupported provider or API version, and documented major-version rejection.

## Evidence to record

- Bound addresses, endpoint-file permission check, token lifecycle test, and API version.
- Contract fixtures or schemas and exact Contract-test commands.
- SSE sequence and reconnect scenarios with Pass, Fail, or Not Run.
- Idempotency and optimistic-concurrency cases.
- Redaction and cross-project authorization results.

## Return to Specification when

- A change alters endpoint semantics, public DTOs, status mapping, event ordering, authentication, idempotency scope, or version compatibility.
- Named pipes, HTTPS, browser clients, remote access, or multi-user authentication are proposed.
