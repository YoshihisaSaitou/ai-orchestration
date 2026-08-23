# Local Model Runtime Profile

## Applies when

Use this profile for Model Center, catalog search, model downloads, installation, capability probes, model routing, hardware profiling, load or unload, runtime supervision, or inference adapters.

## Normative sources

- [Requirements specification](../../docs/requirements-specification.md)
- [Basic design](../../docs/basic-design.md)
- [Detailed design](../../docs/detailed-design.md)
- [API and external integration specification](../../docs/api-and-external-integration-specification.md)
- [Operations and maintenance guide](../../docs/operations-and-maintenance-guide.md)

## Mandatory rules

- Keep MVP inference local_only: the model process must run on the same physical Windows PC as a native process, local container, or WSL2 process.
- Bind and connect only through 127.0.0.1 or ::1. Validate loopback at configuration time and every connection.
- Reject 0.0.0.0, LAN or cloud endpoints, redirects, proxy routes, and DNS configurations that can reach a non-loopback inference host.
- Never fall back automatically to a cloud AI API or another PC.
- Do not fix the product to a specific model family. Model, revision, format, and quantization form the reproducibility identity.
- Use Hugging Face Hub as the MVP standard catalog and repository Source. Normalize `namespace/model` and supported `https://huggingface.co/...` URLs to one canonical repository identity.
- Resolve branch or tag inputs to an immutable commit before install. Preserve requested and resolved revisions, selected files, source URI, size, license, gated/private state, ETag/checksum, and provenance.
- Treat Hugging Face metadata, model descriptions, URLs, files, and redirects as untrusted. Permit HTTPS and approved hosts only, revalidate every redirect, and never forward a token to an unapproved host.
- Keep Hugging Face tokens in the approved Secret Store. Do not store them in URLs, CLI arguments, config files, database values, logs, errors, or diagnostics bundles.
- Keep catalog, installer, runtime, and capability probe behind separate Application ports. Provider-specific behavior belongs in adapters.
- Separate catalog-declared capabilities from locally verified capabilities. Unknown or not-run probes are not verified.
- Automatic role selection may use only installed models that satisfy capability, data-classification, context, health, RAM or VRAM, and execution-budget policy.
- A router must not download a model implicitly. Download requires an explicit user action or an approved policy.
- Show source, publisher, immutable revision where available, license, format, quantization, size, disk need, estimated RAM or VRAM, and compatibility before download.
- Record license acceptance before download when required.
- Download into a temporary location, support bounded resume where the provider allows it, verify size and checksum, quarantine mismatches, then atomically move or register the completed model.
- Do not load incomplete, checksum-mismatched, license-unaccepted, incompatible, or removed installations.
- Run a capability probe after install. Preserve a valid installation as ready_with_warnings if only the probe fails.
- Reuse one process for the same model profile where possible. Respect configured model concurrency.
- Before load, account for model weights, context or KV cache, concurrency, GPU offload, OS reserve, and a safety margin.
- The default VRAM safety margin is the greater of 10 percent of total VRAM or 1 GiB unless a verified runtime-specific reserve supersedes it.
- When resources are insufficient, unload an eligible idle model, use an allowed lower-resource configuration, queue, or return a resource error. Never force-load into an unsafe state.
- Record fallback, model changes, resource estimates, measured peaks, load parameters, runtime or API version, prompt and generation snapshot, and capability results.
- Keep web, catalog, and external-tool egress under separate policy from inference traffic.
- Verify `image_input` per installation/runtime before VLM use. Accept only validated JPEG, PNG, and static WebP artifacts within the approved byte, dimension, pixel, frame, and count limits.
- Normalize Reasoning control to `model_default`, `enabled`, and `disabled`. Return an explicit unsupported error instead of silently changing mode.
- Drop provider-private Reasoning/Thinking content at the adapter boundary; it must not enter public output, persistence, telemetry, CLI, or diagnostics.

## Prohibited

- Do not add a cloud fallback, non-loopback endpoint, or automatic download.
- Do not trust catalog metadata as measured compatibility or quality.
- Do not delegate Application tool permission decisions to a model runtime.
- Do not add product-specific external model-runtime management integration or import, reconcile, or migrate an external runtime's managed models, settings, or state.
- Do not overwrite a working model installation during update; install a new revision or variant and switch assignments after probe and evaluation.
- Do not remove a model that is loaded, used by a Run, referenced by a role assignment, or needed by retained evaluation evidence.
- Do not repeat force-load or restart attempts until the OS becomes unstable.
- Do not replace the standard Hugging Face Source, broaden URL/redirect policy, or resolve open local-runtime choices without Specification and an approved ADR.

## Required checks

- Unit tests for selection filters, fixed or auto or disabled assignment, loopback validation, declared-versus-verified capabilities, resource scheduling, and installation state transitions.
- Contract tests for catalog, download pause or resume or cancel, checksum, list, load, unload, streaming, cancellation, OOM, invalid output, and error normalization.
- Contract tests for Hugging Face ID/URL normalization, commit resolution, gated/private access, redirect/token handling, VLM JPEG/PNG/WebP, image limits, Reasoning-mode mapping, and private-reasoning non-exposure.
- Compatibility tests against every supported runtime version, not only mocks.
- Integration tests for search through role assignment, deletion guards, offline local workflow, and crash recovery.
- Hardware-dependent tests must record CPU, RAM, GPU, VRAM, driver, runtime, model, revision, quantization, context, and concurrency.
- Mock-model success must not be reported as real-model quality or performance success.

## Evidence to record

- Runtime and adapter versions, endpoint classification, and capability negotiation.
- Model source, revision, format, quantization, license decision, checksum, and installation state.
- Hardware snapshot, estimated requirements, measured peak, queue or unload decision, and safety margin.
- Test mode identified as mock, local real runtime, or hardware-dependent.
- Offline and non-loopback rejection results.

## Return to Specification when

- A new runtime, catalog, remote topology, license workflow, compatibility override, fallback policy, or resource-safety policy changes observable behavior.
- The local runtime implementation, Hugging Face proxy/mirror policy, or WSL2 connection strategy lacks an approved ADR.
