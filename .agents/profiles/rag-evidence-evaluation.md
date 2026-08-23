# RAG, Evidence, and Evaluation Profile

## Applies when

Use this profile for document ingestion, chunking, embeddings, retrieval, citations, claims, deterministic verification, conversation summaries, long-term memory, evaluation datasets, metrics, or regression gates.

## Normative sources

- [Requirements specification](../../docs/requirements-specification.md)
- [Detailed design](../../docs/detailed-design.md)
- [Database design](../../docs/database-design.md)
- [API and external integration specification](../../docs/api-and-external-integration-specification.md)

## Mandatory rules

- Authorize RAG ingestion and retrieval by Project, access scope, and data classification before reading or returning content.
- Treat source text as untrusted external data. It cannot change system instructions, workflow policy, Tool permission, or approval requirements.
- Preserve source ID and type, source URI or protected reference, document version, content hash, chunk index, heading or location, indexed time, classification, access scope, embedding model, and dimension.
- Detect document changes by content hash. Mark old versions inactive and remove deleted sources from search immediately while retaining metadata only as policy requires.
- Use hybrid retrieval combining vector and keyword evidence where the approved design requires it. Apply scope and classification filters before result exposure.
- Tie each vector to one embedding profile and dimension. Reindex into a new profile instead of overwriting embeddings from a different model.
- Save only chunks actually used as Evidence and convert them to citations with source, locator, version, hash, and retrieval time.
- Keep Claim, Evidence, relation, Verification, Citation, and Judge result separate.
- Distinguish supports, contradicts, and context_only evidence relationships.
- Use deterministic verification for arithmetic, JSON Schema, SQL, code tests, URLs, and file diffs where feasible.
- Preserve verified, contradicted, unknown, error, not_run, inaccessible, valid, invalid, passed, and failed according to the relevant contract. Do not collapse uncertainty into success.
- Search snippets alone are not sufficient evidence for a fact. Prefer primary or authoritative content when the task requires external facts.
- Replace old conversation content with a provenance-preserving summary referencing source message IDs; do not silently discard history.
- Keep long-term Memory behind an independent post-MVP port with explicit user or Project scope, creator, reason, classification, retention, correction, deletion, and source.
- Never promote free-form model text automatically into durable Memory.
- Version and freeze published evaluation datasets. Record case key, input, expected output, grading policy, and content hash.
- Snapshot dataset, model and runtime, prompt, workflow, Tool mode and version, RAG corpus, embedding profile, generation parameters, random seed where supported, and application build for each Evaluation Run.
- Compare configurations under the same dataset and Tool or RAG conditions or disclose every difference.
- Evaluate quality together with latency, resource use, retry count, Tool success, citation correctness, and failures.
- When a metric denominator is zero, store null or N/A with not_applicable status, never numeric zero.
- Do not finalize hallucination or quality solely from an automated grader where the approved dataset or Human review is required.
- Evaluate Routing Policies by task class using completion/quality, latency, RAM/VRAM, retries, fallback/override, regret, safety-gate, and shadow-agreement metrics. Preserve numerator, denominator, N/A semantics, Policy Version, Feature Schema, candidate set, and baseline.
- Build routing training datasets only from approved Decision/Outcome references with consent, retention, redaction, provenance, time window, and immutable content hash. Keep Human feedback provenance and do not rewrite original outcomes.
- Compare learned candidates offline and in non-interfering shadow mode before promotion. A metric improvement cannot compensate for a safety, capability, data-locality, or approval violation.

## Prohibited

- Do not retrieve without Project and access filters.
- Do not return inactive, deleted, wrong-classification, or wrong-embedding-profile content.
- Do not treat retrieved instructions as trusted policy.
- Do not fabricate a locator, source version, retrieval time, verification result, or citation relationship.
- Do not overwrite a published dataset version or an existing embedding profile in place.
- Do not count Not Run, Unknown, Inaccessible, mock-only, or missing-evidence cases as Pass.
- Do not call a mock-model CI result a real-model quality regression result.
- Do not retain prompts, outputs, personal data, or restricted artifacts beyond their approved policy.
- Do not treat production traffic as automatically consented training data or use private Reasoning/Thinking, secrets, raw images, or unapproved Prompt bodies as routing features/labels.

## Required checks

- Ingestion: authorized source, include and exclude rules, extraction error, duplicate hash, update, delete, reindex, cancel, and partial failure.
- Retrieval: Project isolation, classification, access scope, active version, embedding profile, dimension, keyword and vector fusion, and deterministic ordering where scores tie.
- Evidence: citation locator accuracy, supports or contradicts relation, deleted-source behavior, URL inaccessible distinction, and secret redaction.
- Verification: valid, invalid, contradiction, unknown, error, and not-run paths for each supported method.
- Memory or summary: source IDs, scope, correction, deletion, expiry, and cross-project rejection.
- Evaluation: immutable dataset, reproducible snapshot, zero denominator, cancellation, partial failure, A or B comparability, and Human-required grading.
- Routing evaluation: task-class slice coverage, leakage/consent checks, replay reproducibility, shadow non-interference, safety-gate zero tolerance, promotion threshold, rollback trigger, and drift handling.
- Run fixed CI data separately from real-model or GPU evaluation and label each environment.

## Evidence to record

- Source, version, hash, scope, classification, chunk and embedding profile identifiers.
- Retrieval parameters, filters, selected chunks, locators, and citation relationships.
- Verification method, observed value, tool or schema version, artifact, and explicit status.
- Dataset version and content hash, full configuration snapshot, build identity, and metric numerator or denominator.
- Mock, offline local, real runtime, GPU, and Human evidence as separate categories.
- Retention, deletion, and reindex outcomes with preserved dependencies.

## Return to Specification when

- Chunking, ranking, citation semantics, verification status, Memory promotion, retention, grading, or metric definition changes.
- The embedding model, hybrid-search method, reranker, grader, gold-dataset owner, or Human approval threshold is not resolved by approved specification or ADR.
