# .NET and WinUI Profile

## Applies when

Use this profile for changes to the C# solution, WinUI 3 Desktop, CLI, Local Host, workers, shared contracts, dependency injection, NuGet configuration, or UI-facing behavior.

## Normative sources

- [Requirements specification](../../docs/requirements-specification.md)
- [Basic design](../../docs/basic-design.md)
- [Detailed design](../../docs/detailed-design.md)
- [Operations and maintenance guide](../../docs/operations-and-maintenance-guide.md)

When these documents disagree, follow the authority rules in the detailed design and route material ambiguity to Specification.

## Mandatory rules

- Target the project-pinned supported .NET LTS baseline and Windows App SDK Stable. The current baseline is Windows 11 x64, .NET 10, C#, XAML, and WinUI 3.
- Pin the .NET SDK in global.json and centrally manage NuGet versions. Treat lock-file changes as reviewed dependency updates.
- Preserve the dependency direction:
  - Domain depends only on the .NET BCL and approved domain-only packages.
  - Application may reference Domain and Contracts.
  - Client may reference Contracts only.
  - Infrastructure projects implement Application ports and may reference Application, Domain, and Contracts.
  - Host and workers compose Application, Contracts, and selected Infrastructure adapters.
  - Desktop and CLI use Client and Contracts and do not directly reference Persistence or model runtime SDKs.
- Keep boundary DTOs versioned and separate from Domain and persistence entities.
- Enable nullable reference types. Use Task or IAsyncEnumerable with CancellationToken for I/O boundaries.
- Use DateTimeOffset in UTC and application-generated prefixed UUIDv7 identifiers where the product contract requires IDs.
- Use typed arguments and parameters for commands, SQL, paths, and HTTP requests.
- Keep WinUI views limited to XAML and UI interaction. Put observable state, commands, validation, and cancellation in ViewModels.
- Route ViewModel use cases through the Local API client. Do not access DB, files, model runtimes, or tools from the UI thread.
- Dispatch UI updates through a presentation abstraction, buffer streaming deltas, prevent duplicate long-running commands, and release subscriptions and CancellationTokenSource instances when a ViewModel is disposed.
- Pass IDs as navigation parameters instead of DbContext, aggregates, or large content.
- Preserve distinct visible states for Failed, Not Run, Unknown, and Contradicted. Do not communicate state by color alone.
- Provide keyboard operation, automation names, deterministic focus order, high-contrast support, 200 percent scaling checks, and controlled screen-reader announcements.
- Keep CLI behavior aligned with the same Local Host use cases as Desktop. Version JSON or NDJSON output and preserve documented exit-code meanings.
- Implement Chat Folder, System Prompt editing, message edit/regenerate, and Split View through Application use cases. Message edit/regenerate must create a new immutable branch; a ViewModel must never rewrite displayed history as if the original did not exist.
- Keep the conversation and Run-inspector panes on one shared state model. At narrow widths collapse to an accessible pane switch without losing selection, stream position, or cancellation state.
- Route JPEG/PNG/WebP selection through the Host image-validation endpoint. A Desktop or CLI preview is not authority for media type, size, dimensions, or VLM capability.
- Expose Reasoning as `model_default`, `enabled`, or `disabled`; do not display or persist provider-private Reasoning/Thinking content.
- CLI interactive Chat and Log follow use the typed Client, support streaming reconnection and cancellation, and never tail protected files or call the runtime directly.

## Prohibited

- Do not introduce WinUI, ASP.NET Core, Microsoft.Data.Sqlite or another persistence provider, model-runtime SDK, MCP, or agent-framework dependencies into Domain.
- Do not duplicate Application behavior in Desktop or CLI.
- Do not use async void outside UI event handlers.
- Do not synchronously block the UI thread on I/O, model generation, tools, or database work.
- Do not serialize Domain or persistence entities directly across API boundaries.
- Do not store secrets in source, project files, command-line arguments, logs, or public errors.
- Do not broaden the supported OS, CPU architecture, packaging mode, or UI framework without Specification and the required ADR.

## Required checks

- Restore with the committed dependency policy and verify unexpected lock-file drift is absent.
- Build the complete solution, not only the changed project.
- Run affected Unit, Contract, Integration, Security, and Desktop tests.
- Check project references for prohibited dependency edges.
- For ViewModel changes, test command enablement, validation, cancellation, state mapping, disposal, and repeated invocation.
- For UI changes, perform keyboard, automation-name, focus-order, high-contrast, scaling, streaming-responsiveness, and cancellation checks.
- For advanced Chat changes, test Folder scope/sort, System Prompt version selection, branch preservation after edit/regenerate, Split View collapse/restore, image validation errors, and Reasoning unsupported state.
- For CLI contract changes, test human-readable output, versioned JSON or NDJSON, exit codes, cancellation, and Host-unavailable behavior.
- Treat mock-model success as implementation evidence only, never as real-model quality evidence.

## Evidence to record

- SDK, Windows App SDK, Windows SDK, and package versions used.
- Exact restore, build, formatter, analyzer, and test commands and their outcomes.
- Changed projects and verified dependency edges.
- UI checks separated into automated, environment-dependent, and Human verification.
- Warnings, Not Run checks, and platform or packaging limitations.

## Return to Specification when

- A change alters supported Windows versions, architecture, packaging, public UI state semantics, CLI exit codes, public DTOs, or Application boundaries.
- The required WinUI toolkit, UI-test technology, Windows App SDK pin, or packaging decision is not resolved by an approved ADR.
