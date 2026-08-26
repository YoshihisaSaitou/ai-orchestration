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

## Consequences

- Domain and Application remain independent of a concrete Runtime SDK and model family.
- Users must install or select a supported local Runtime until a later ADR approves a bundled implementation.
- Mock adapters may verify orchestration contracts but are not real-model quality, compatibility, or performance evidence.
- Responses-style APIs, native Runtime APIs, WSL2 bridging, built-in Runtime packaging, and Runtime-specific Reasoning/VLM mappings require separate compatibility evidence or a later ADR.

## Rejected alternatives

- Binding Domain code to one Runtime SDK: prevents replacement and complicates testing.
- Cloud fallback: violates the local-only requirement.
- Treating an arbitrary localhost service as trusted: loopback location does not prove capability, identity, or safe behavior.

