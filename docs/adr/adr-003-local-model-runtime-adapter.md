# ADR-003: Provider-independent local model runtime adapter

- Status: Accepted
- Date: 2026-08-27
- Decision owner: Human and architecture
- Scope: MVP local inference boundary

## Context

The product requires local-only inference without fixing Domain or Application code to a model family or a desktop runtime product. The concrete built-in Runtime, GPU backend, and model packaging strategy remain environment-dependent.

## Decision

Application code targets a provider-independent `ILocalModelRuntime` port. The first infrastructure adapter uses an OpenAI-compatible HTTP shape over IPv4 or IPv6 loopback and treats the external local Runtime as a separately installed and configured dependency. The application does not bundle or silently install a model Runtime in this decision.

Every configured and redirected endpoint is validated as loopback before use. Cloud, LAN, DNS-based, proxy-routed, and automatic fallback endpoints are rejected. Runtime-specific request fields, streaming frames, usage, errors, structured-output support, image support, and Reasoning control are normalized inside the adapter.

The minimum future adapter contract covers health/capability negotiation, bounded chat generation, streaming public answer deltas, cancellation, deadlines, structured output, normalized usage, and safe error mapping. Provider-private Reasoning/Thinking is discarded at the adapter boundary and is never returned through public contracts, persistence, logs, or training data.

Model identity includes installation/revision/format/quantization plus Runtime/API version. A configured endpoint is not an eligible model until installation state, local capability probe, data classification, resource budget, and health checks pass. The Router never downloads or loads a model implicitly.

The first compatibility candidate is `llama.cpp llama-server` because its official server documentation exposes the loopback OpenAI-compatible model-list and streaming chat-completions routes used by this adapter. This records a target for evidence collection, not a support claim. An exact Runtime build and model must pass the operator-run compatibility harness and receive Human/architecture approval before Worker wiring or a supported-version declaration. The harness does not install, download, start, load, or configure the Runtime/model and emits only a bounded redacted report.

On 2026-08-28, pinned Windows CPU x64 `llama.cpp b10620` with Qwen2.5 0.5B Instruct Q4_K_M passed the basic model-list and public Text streaming harness. The [evidence record](../evidence/runtime-compatibility-b10620-qwen2-5-0-5b-2026-08-28.md) preserves artifact hashes, environment, sanitized arguments, the redacted report, and shutdown verification. This is basic compatibility evidence, not a general support, quality, performance, VLM, structured-output, Reasoning, concurrency, or lifecycle approval.

The same run exposed a material security boundary: the Runtime defaults to permissive CORS with no API key. The one-time unauthenticated validation process was stopped immediately after evidence collection.

On 2026-08-28, Human and architecture approved `ADR-003-RUNTIME-AUTH`. Every application-owned Runtime process receives a new cryptographically random 256-bit API key for that process lifecycle. The key is stored as one Base64url line in a uniquely named file under a current-user-only protected Runtime directory; the key value is never placed in a URL, command-line argument, public event, error, log, or diagnostics record. The Adapter reads only a protected bounded key file and sends `Authorization: Bearer` for Probe and Generation. A new process launch rotates the key, and normal shutdown deletes the exact lifecycle-owned key file after the owned process has exited.

The application starts `llama-server` only with explicit argument-list entries, an IPv4 loopback bind, API-key-file authentication, disabled Web UI and MCP proxy, no CORS credentials, a narrow method/header list, and an unreachable `.invalid` origin allowlist so browser origins receive no usable CORS grant. Backend requests send no `Origin`; CORS remains defense in depth and never replaces Bearer authentication. The owning Host or supervisor retains the exact child-process handle, drains but does not persist raw Runtime output, performs bounded shutdown, terminates the owned process tree if graceful exit is unavailable, and then removes its own key file. A process-start failure, failed health probe, cancellation, or partial startup must follow the same cleanup path. Worker generation wiring remains gated on automated authorization/lifecycle tests and a real authenticated compatibility rerun.

The first Worker generation consumer is limited to an explicitly enabled application-owned Supervisor, one explicitly configured Runtime Model ID, Text streaming, `model_default`, no JSON Schema, and bounded output/deadline settings. It never installs, downloads, selects a fallback model, or changes Runtime-specific Reasoning controls. Task/Prompt bodies and public output are excluded from Adapter logs; the Worker commits only the bounded public result or a normalized safe error through the authenticated Local Host workflow port.

The first Planner consumer reuses that authenticated application-owned Runtime and remains prompt-constrained because structured-output capability is not yet approved for the adapter. It requests JSON-only `task-plan-v1`, applies strict local parsing and the existing Host DAG/policy validation, and permits at most one repair generation within one total deadline. Planner and Task generation may share the owned Runtime only when their explicitly configured Model IDs match. This is orchestration-contract support, not real-model structured-output quality approval.

The first Critic consumer follows the same prompt-constrained boundary: it reads lease-protected `critic-context-v1`, separates the request, candidate, and per-Task requirements into bounded messages, requests JSON-only `critic-result-v1`, applies the existing decision/finding validation, and permits at most one structural repair within one total deadline. Invalid output, oversized context, and normalized Runtime failure use a distinct durable generation-failure path and are never represented as a safety rejection. One Worker process may share the owned Runtime only when every enabled Planner, Task, and Critic Model ID matches; a dedicated Critic Worker process may use a different explicit model. This is orchestration-contract evidence, not real-model Critic quality approval.

For the application-owned llama.cpp runtime, the adapter validates the Critic's logical messages and size limits before serializing them. Some GGUF chat templates require alternating user and assistant turns. For initial and repair requests, consecutive Critic messages from the same user or assistant role are serialized as a single turn, with their complete texts in order separated by blank lines. System instructions retain their own role. The schema, deadline, validation and publication rules apply to both requests.

## Consequences

The managed llama.cpp adapter includes a per-request `reasoning_budget_tokens` limit for the Judge's structured generation. This reserves part of the existing total token budget for the score object on thinking models. The model retains its default reasoning mode. Private tokens are discarded at the adapter boundary.

Managed Planner and Critic requests bound private reasoning to reduce the wait for a validated chat reply. The Planner uses at most 32 reasoning tokens per generation and the Critic uses at most 64. Each limit is also capped at half the configured output limit, rounded down. These limits apply to the initial generation and its structural repair. Both attempts still share a deadline, and their public outputs must satisfy the full role schemas and Host validation.

- Domain and Application remain independent of a concrete Runtime SDK and model family.
- Users must install or select a supported local Runtime until a later ADR approves a bundled implementation.
- Loopback is necessary but not sufficient: application-owned Runtime processes require per-launch Bearer authentication, restrictive CORS, current-user ACLs, and lifecycle ownership.
- Mock adapters may verify orchestration contracts but are not real-model quality, compatibility, or performance evidence.
- Responses-style APIs, native Runtime APIs, WSL2 bridging, built-in Runtime packaging, and Runtime-specific Reasoning/VLM mappings require separate compatibility evidence or a later ADR.

## Rejected alternatives

- Binding Domain code to one Runtime SDK: prevents replacement and complicates testing.
- Cloud fallback: violates the local-only requirement.
- Treating an arbitrary localhost service as trusted: loopback location does not prove capability, identity, or safe behavior.
- Passing the API key directly through `--api-key` or an environment variable: exposes the secret through process inspection, inherited environments, or diagnostics more readily than a protected lifecycle-owned file.
- Relying on CORS without authentication: non-browser local processes are not constrained by CORS.
