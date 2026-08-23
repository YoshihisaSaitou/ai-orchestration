# AI Orchestration Application Database Design

## 1. Document information

| Item | Value |
|---|---|
| Document | Database design specification |
| Database | Local PostgreSQL + pgvector |
| Access | Loopback only |
| Application data access | C#/.NET, EF Core, Npgsql |
| Status | MVP logical and physical baseline |

## 2. Purpose

本書は、Project、Chat、Agent Workflow、Model、Tool、RAG、Evaluation、Auditを保存するDatabase Schema、制約、Index、Transaction、Migration、Retentionを定義する。

## 3. Design principles

1. PostgreSQLをDurable stateの正本とする。
2. Aggregate invariantはDomainとDB Constraintの両方で保護する。
3. Run状態変更とEvent/Outbox追加を同一Transactionで行う。
4. 外部Model/Tool Call中にDB Transactionを保持しない。
5. Project Scopeを全データへ伝播し、Cross-project参照を防止する。
6. 大容量ContentはArtifact Storeへ分離し、DBにはReferenceとHashを保存する。
7. Model、Prompt、Workflow、Datasetは再現性のためVersion/Snapshotを保存する。
8. CacheとQueueは消失可能とし、DBから再構築できるようにする。
9. Archive、Retention、Physical deletionを区別する。
10. UTCの`timestamp with time zone`を使用する。

## 4. Database topology

```mermaid
flowchart LR
    H["C# Local Host"] --> P["Local PostgreSQL"]
    W["C# Orchestrator Worker"] --> P
    T["C# Tool Worker"] -->|restricted result write via Host/queue| P
    P --> V["pgvector"]
    P --> O["Outbox / Work Queue"]
    B["Backup job"] --> P
    P -. reference .-> A["Local Artifact Store"]
    P -. reference .-> M["Local Model Directory"]
```

- Listen addressは`127.0.0.1`/`::1`に限定する。
- Application用RoleとMigration用Roleを分離する。
- Toolが任意SQLを実行する場合、Application DBのCredentialを再利用しない。
- pgvector extensionをApplication Schema Migrationで検査する。

## 5. Schemas

| Schema | Purpose |
|---|---|
| `app` | Project、Chat、Run、Model、Tool、Evaluationの正本 |
| `routing` | Routing Policy、Feature、Candidate、Decision、Outcome、Promotion |
| `rag` | RAG Source、Document、Chunk、Embedding |
| `ops` | Outbox、Queue、Lease、Migration metadata |
| `audit` | Append-only audit event |

Application codeはSchemaを省略しない。`public` SchemaへApplication tableを作成しない。

## 6. Naming and type conventions

| Item | Convention |
|---|---|
| Table/column/index | `snake_case` |
| Primary key | `id varchar(40)`; application-generated prefixed UUIDv7 |
| Foreign key | `<entity>_id` |
| Timestamp | `timestamptz` |
| Optimistic version | `version bigint` |
| Enum | `varchar` + CHECK constraint; PostgreSQL enumは使用しない |
| JSON | `jsonb` with application schema validation |
| Hash | algorithm-prefixed lowercase text or bytea |
| Size/count | `bigint` for bytes/tokens/counters |
| Soft archive | `archived_at timestamptz null` |
| Physical deletion marker | `deletion_requested_at`, `deleted_at` where needed |

Prefix付きID例は`prj_`, `cfd_`, `cht_`, `cbr_`, `msg_`, `att_`, `run_`, `tsk_`, `atm_`, `tcl_`, `evd_`, `mdl_`, `ins_`, `evr_`, `rtp_`, `rtd_`とする。ID生成はApplicationで行い、DB sequenceへ依存しない。

## 7. Entity relationship overview

```mermaid
erDiagram
    PROJECTS ||--o{ PROJECT_FOLDERS : contains
    PROJECTS ||--o{ CHATS : contains
    PROJECTS ||--o{ CHAT_FOLDERS : organizes
    CHAT_FOLDERS ||--o{ CHATS : groups
    CHATS ||--o{ CHAT_BRANCHES : branches
    CHATS ||--o{ SYSTEM_PROMPT_VERSIONS : versions
    CHATS ||--o{ MESSAGES : contains
    MESSAGES ||--o{ MESSAGE_ATTACHMENTS : attaches
    CHATS ||--o{ RUNS : executes
    RUNS ||--o{ TASKS : decomposes
    TASKS ||--o{ ATTEMPTS : retries
    RUNS ||--o{ AGENT_EXECUTIONS : invokes
    RUNS ||--o{ TOOL_CALLS : invokes
    RUNS ||--o{ CLAIMS : produces
    CLAIMS ||--o{ CLAIM_EVIDENCE : supported_by
    EVIDENCE ||--o{ CLAIM_EVIDENCE : links
    CLAIMS ||--o{ VERIFICATIONS : verified_by
    RUNS ||--o{ JUDGE_RESULTS : judged_by
    MODEL_PACKAGES ||--o{ MODEL_VARIANTS : offers
    MODEL_VARIANTS ||--o{ MODEL_INSTALLATIONS : installed_as
    MODEL_INSTALLATIONS ||--o{ MODEL_CAPABILITY_RESULTS : probed_by
    PROJECTS ||--o{ MODEL_ROLE_ASSIGNMENTS : configures
    PROJECTS ||--o{ RAG_SOURCES : owns
    RAG_SOURCES ||--o{ RAG_DOCUMENTS : versions
    RAG_DOCUMENTS ||--o{ RAG_CHUNKS : chunks
    RAG_CHUNKS ||--o{ RAG_EMBEDDINGS : embeds
    ROUTING_POLICY_VERSIONS ||--o{ ROUTING_DECISIONS : decides
    ROUTING_DECISIONS ||--o{ ROUTING_CANDIDATES : evaluates
    ROUTING_DECISIONS ||--o| ROUTING_OUTCOMES : produces
```

## 8. Project and conversation tables

### 8.1 `app.projects`

| Column | Type | Null | Description |
|---|---|---:|---|
| `id` | varchar(40) | No | Project ID |
| `name` | varchar(200) | No | Display name |
| `description` | text | Yes | Description |
| `status` | varchar(20) | No | `active`, `archived` |
| `pinned_at` | timestamptz | Yes | Pin timestamp |
| `created_at` | timestamptz | No | Created |
| `updated_at` | timestamptz | No | Updated |
| `archived_at` | timestamptz | Yes | Archived |
| `version` | bigint | No | Optimistic concurrency |

Constraints:

- `name`は空白だけを禁止する。
- `status='archived'`と`archived_at IS NOT NULL`を整合させる。
- Project名の重複は許可し、IDで識別する。

Indexes:

- `(status, pinned_at desc nulls last, updated_at desc)`
- `lower(name)`

### 8.2 `app.project_folders`

| Column | Type | Null | Description |
|---|---|---:|---|
| `id` | varchar(40) | No | Folder registration ID |
| `project_id` | varchar(40) | No | Owner project |
| `display_name` | varchar(200) | No | Display name |
| `canonical_path` | text | No | Normalized absolute path |
| `resolved_path_hash` | varchar(100) | No | Junction/Symlink解決後Path hash |
| `kind` | varchar(30) | No | `repository`, `documentation`, etc. |
| `is_primary` | boolean | No | Primary flag |
| `is_active` | boolean | No | Registration active |
| `created_at` | timestamptz | No | Created |
| `deactivated_at` | timestamptz | Yes | Deactivated |
| `version` | bigint | No | Concurrency |

Indexes/constraints:

```sql
create unique index ux_project_folders_primary
on app.project_folders(project_id)
where is_primary and is_active;

create unique index ux_project_folders_resolved_path
on app.project_folders(project_id, resolved_path_hash)
where is_active;
```

Raw pathをTelemetryへ出さない。Folder access時はDB値だけを信用せず、現在のResolved pathを再検査する。

### 8.3 `app.project_instruction_snapshots`

| Column | Type | Description |
|---|---|---|
| `id` | varchar(40) | Snapshot ID |
| `project_id` | varchar(40) | Project |
| `run_id` | varchar(40) | Applied run |
| `source_path_ref` | text | Redacted/canonical reference |
| `content_hash` | varchar(100) | File content hash |
| `precedence` | integer | Resolution order |
| `captured_at` | timestamptz | Capture time |

本文保存はProject policyに従い、保存しない場合はArtifact referenceまたはHashだけを保持する。

### 8.4 `app.chats`

| Column | Type | Description |
|---|---|---|
| `id` | varchar(40) | Chat ID |
| `project_id` | varchar(40) | Owner project |
| `chat_folder_id` | varchar(40) null | Project内Chat Folder。nullは未分類 |
| `title` | varchar(300) | Chat title |
| `status` | varchar(20) | `active`, `archived` |
| `forked_from_chat_id` | varchar(40) null | Fork source chat |
| `forked_from_message_id` | varchar(40) null | Fork point |
| `active_branch_id` | varchar(40) | 現在UIで表示するBranch |
| `current_system_prompt_version_id` | varchar(40) null | 次回送信に使用するSystem Prompt |
| `pinned_at` | timestamptz null | Pin timestamp |
| `created_at`, `updated_at`, `archived_at` | timestamptz | Lifecycle |
| `version` | bigint | Concurrency |

Folder、Fork source、System Prompt Versionは同一Project/ChatであることをApplicationとdeferred validationで保証する。

### 8.5 `app.messages`

| Column | Type | Description |
|---|---|---|
| `id` | varchar(40) | Message ID |
| `chat_id` | varchar(40) | Chat |
| `branch_id` | varchar(40) | 所属Branch |
| `parent_message_id` | varchar(40) null | 直前Message。Branch先頭はnull |
| `replaces_message_id` | varchar(40) null | 編集元Message |
| `role` | varchar(20) | `user`, `assistant`, `system_summary` |
| `public_content` | text | User-visible content |
| `content_format` | varchar(20) | `markdown`, `plain`, `json` |
| `classification` | varchar(20) | Data classification |
| `source_message_ids` | jsonb | Summary source IDs |
| `created_at` | timestamptz | Created |

MessageはInsert-onlyとし、`public_content`、`branch_id`、親参照を更新しない。発言編集と途中再生成は新Branchと新Messageを追加する。Internal reasoningを`messages.public_content`へ保存せず、ProviderのReasoning/Thinking contentもArtifact化しない。

### 8.6 `app.chat_folders`

| Column | Type | Description |
|---|---|---|
| `id` | varchar(40) | Chat Folder ID |
| `project_id` | varchar(40) | Owner project |
| `name` | varchar(200) | Project内表示名 |
| `sort_order` | integer | UI表示順 |
| `created_at`, `updated_at` | timestamptz | Lifecycle |
| `version` | bigint | Concurrency |

Unique `(project_id, lower(name))`。Folder削除は空の場合だけ許可し、Chat削除へCascadeしない。

### 8.7 `app.chat_branches`

| Column | Type | Description |
|---|---|---|
| `id` | varchar(40) | Branch ID |
| `chat_id` | varchar(40) | Owner Chat |
| `parent_branch_id` | varchar(40) null | 派生元Branch |
| `branch_point_message_id` | varchar(40) null | 派生地点 |
| `reason` | varchar(30) | `initial`, `fork`, `edit`, `regenerate` |
| `created_at` | timestamptz | Created |

### 8.8 `app.chat_system_prompt_versions`

| Column | Type | Description |
|---|---|---|
| `id` | varchar(40) | Version ID |
| `chat_id` | varchar(40) | Owner Chat |
| `version_number` | integer | Chat内単調増加Version |
| `content_artifact_id` | varchar(40) null | Policyが本文保存を許す場合のArtifact |
| `content_hash` | varchar(100) | Prompt hash |
| `created_at` | timestamptz | Created |

Unique `(chat_id, version_number)`。既存Versionは更新せず、Runは使用Version IDをSnapshotする。

### 8.9 `app.message_attachments`

| Column | Type | Description |
|---|---|---|
| `id` | varchar(40) | Attachment ID |
| `message_id` | varchar(40) | Owner Message |
| `artifact_id` | varchar(40) | Original/normalized image Artifact |
| `media_type` | varchar(50) | `image/jpeg`, `image/png`, `image/webp` |
| `size_bytes` | bigint | 検証済みSize |
| `width`, `height`, `frame_count` | integer | Decode検証結果 |
| `content_hash` | varchar(150) | Content hash |
| `validation_status` | varchar(20) | `valid`, `rejected`, `quarantined` |
| `created_at` | timestamptz | Created |

`valid`だけをModel requestへ関連付ける。Animated WebP、上限超過、Magic/MIME不一致はRun開始前に拒否する。

## 9. Orchestration tables

### 9.1 `app.runs`

| Column | Type | Description |
|---|---|---|
| `id` | varchar(40) | Run ID |
| `project_id` | varchar(40) | Denormalized scope |
| `chat_id` | varchar(40) | Chat |
| `chat_branch_id` | varchar(40) | Conversation Branch snapshot |
| `request_message_id` | varchar(40) | Trigger message |
| `system_prompt_version_id` | varchar(40) null | Applied System Prompt Version |
| `reasoning_mode` | varchar(20) | `model_default`, `enabled`, `disabled` |
| `state` | varchar(30) | Current state |
| `route` | varchar(20) null | `simple`, `standard`, `complex` |
| `completion_reason` | varchar(40) null | Accepted/retry limit/etc. |
| `config_snapshot_id` | varchar(40) | Immutable execution config |
| `routing_decision_id` | varchar(40) null | Active Routing Decision |
| `revision_count` | integer | Run revision count |
| `max_revisions` | integer | Limit snapshot |
| `deadline_at` | timestamptz null | Overall deadline |
| `started_at`, `completed_at` | timestamptz null | Lifecycle |
| `created_at`, `updated_at` | timestamptz | Audit |
| `version` | bigint | Optimistic lock |

Valid states:

`accepted`, `routing`, `simple_execution`, `planning`, `executing`, `criticizing`, `revising`, `verifying`, `judging`, `awaiting_approval`, `paused`, `completed`, `failed`, `cancelled`。

Indexes:

- `(project_id, created_at desc)`
- `(chat_id, created_at desc)`
- `(state, updated_at)` for recovery
- Partial index on nonterminal states

### 9.2 `app.run_events`

| Column | Type | Description |
|---|---|---|
| `id` | varchar(40) | Event ID |
| `run_id` | varchar(40) | Run |
| `sequence` | bigint | Per-run sequence |
| `event_type` | varchar(100) | Versioned event name |
| `event_version` | integer | Payload schema version |
| `payload` | jsonb | Public/operational event payload |
| `classification` | varchar(20) | Data classification |
| `created_at` | timestamptz | Created |

`unique(run_id, sequence)`。Eventは更新せず追記する。SSE再接続は`sequence`をCursorとして使用する。

### 9.3 `app.tasks`

| Column | Type | Description |
|---|---|---|
| `id` | varchar(40) | Task ID |
| `run_id`, `project_id` | varchar(40) | Scope |
| `parent_task_id` | varchar(40) null | Hierarchy |
| `type` | varchar(40) | research/code/review/etc. |
| `title` | varchar(300) | Task title |
| `objective` | text | Objective |
| `acceptance_criteria` | jsonb | String list/schema |
| `required_capabilities` | jsonb | Capability list |
| `risk_level` | varchar(20) | low/medium/high/critical |
| `state` | varchar(30) | pending/ready/running/etc. |
| `attempt_count`, `max_attempts` | integer | Retry |
| `created_at`, `updated_at` | timestamptz | Audit |
| `version` | bigint | Lock |

### 9.4 `app.task_dependencies`

Composite primary key `(task_id, depends_on_task_id)`。自己依存をCHECKで禁止する。CycleはTask Plan確定前にApplicationで検査する。

### 9.5 `app.task_attempts`

| Column | Type | Description |
|---|---|---|
| `id` | varchar(40) | Attempt ID |
| `task_id`, `run_id`, `project_id` | varchar(40) | Scope |
| `attempt_number` | integer | 1-based |
| `state` | varchar(30) | queued/running/succeeded/failed/cancelled |
| `lease_owner` | varchar(100) null | Worker instance |
| `lease_expires_at` | timestamptz null | Recovery lease |
| `error_code` | varchar(100) null | Standard error |
| `started_at`, `finished_at` | timestamptz null | Timing |

`unique(task_id, attempt_number)`。

### 9.6 `app.checkpoints`

| Column | Type | Description |
|---|---|---|
| `id` | varchar(40) | Checkpoint ID |
| `run_id` | varchar(40) | Run |
| `state_name` | varchar(50) | Workflow state |
| `state_version` | integer | Serialization version |
| `state_json` | jsonb | Minimal resumable state |
| `created_at` | timestamptz | Created |

CheckpointへSecret、生の巨大Output、非公開推論を保存しない。Artifact/Evidence IDを参照する。

### 9.7 `app.agent_executions`

| Column | Type | Description |
|---|---|---|
| `id` | varchar(40) | Execution ID |
| `project_id`, `run_id`, `task_id` | varchar(40) | Scope |
| `attempt_id` | varchar(40) null | Attempt |
| `role` | varchar(30) | planner/worker/critic/judge |
| `model_snapshot_id` | varchar(40) | Exact installed variant/runtime config |
| `prompt_template_version` | varchar(100) | Prompt version |
| `prompt_hash`, `response_hash` | varchar(100) | Trace hashes |
| `request_artifact_id`, `response_artifact_id` | varchar(40) null | Protected content |
| `state` | varchar(30) | running/succeeded/failed/cancelled |
| `usage` | jsonb | Tokens/context/throughput |
| `started_at`, `finished_at` | timestamptz | Timing |
| `error_code` | varchar(100) null | Error |

## 10. Model management tables

### 10.1 `app.model_catalog_sources`

| Column | Type | Description |
|---|---|---|
| `id` | varchar(40) | Source ID |
| `provider` | varchar(50) | Adapter type |
| `display_name` | varchar(200) | Name |
| `config` | jsonb | Non-secret config |
| `secret_ref` | varchar(300) null | Secret Store reference |
| `is_active` | boolean | Enabled |
| `last_synced_at` | timestamptz null | Sync time |

MVPの標準Rowは`provider='huggingface'`とする。`config`にはBase URI、許可Redirect Host、Proxy/mirror等の非Secret値だけを置き、Tokenは`secret_ref`で参照する。

### 10.2 `app.model_packages`

| Column | Type | Description |
|---|---|---|
| `id` | varchar(40) | Package ID |
| `catalog_source_id` | varchar(40) | Source |
| `catalog_model_id` | text | Provider stable ID |
| `repository_id` | text | 正規化済み`namespace/model` |
| `display_name`, `publisher`, `family` | text | Metadata |
| `parameter_count` | bigint null | Declared count |
| `architecture` | varchar(100) null | Architecture |
| `declared_capabilities` | jsonb | Unverified capabilities |
| `license_metadata` | jsonb | ID, URL, acceptance |
| `source_uri` | text | Provenance |
| `gated_status` | varchar(20) | `public`, `gated`, `private`, `unknown` |
| `metadata` | jsonb | Provider-specific metadata |
| `fetched_at` | timestamptz | Freshness |

`unique(catalog_source_id, catalog_model_id)`。Hugging Face Sourceでは`catalog_model_id=repository_id`とし、URL入力からも同じCanonical IDへ収束させる。

### 10.3 `app.model_variants`

| Column | Type | Description |
|---|---|---|
| `id` | varchar(40) | Variant ID |
| `model_package_id` | varchar(40) | Package |
| `requested_revision` | text | Userが指定したBranch/Tag/Commit |
| `resolved_revision` | text | Install Manifestに固定する不変Commit SHA |
| `format` | varchar(30) | gguf/other |
| `quantization` | varchar(50) | Q4_K_M/etc. |
| `size_bytes` | bigint | Download size |
| `checksum` | varchar(150) null | Expected checksum |
| `requirements` | jsonb | CPU/RAM/VRAM/Disk estimate |
| `provider_variant_ref` | text | Download reference |
| `etag` | text null | Source metadata |

Unique `(model_package_id, resolved_revision, format, quantization, provider_variant_ref)`。Install/Replayは`requested_revision`ではなく`resolved_revision`を参照する。

### 10.4 `app.model_download_jobs`

| Column | Type | Description |
|---|---|---|
| `id` | varchar(40) | Job ID |
| `model_variant_id` | varchar(40) | Variant |
| `provider_job_ref` | text null | External/local runtime job |
| `state` | varchar(30) | selected/queued/downloading/paused/verifying/installing/probing/completed/failed/cancelled |
| `bytes_downloaded`, `total_bytes` | bigint | Progress |
| `resume_ref` | text null | Protected resume token reference |
| `license_acceptance_id` | varchar(40) null | Acceptance proof |
| `error` | jsonb null | Standard error |
| `created_at`, `updated_at`, `completed_at` | timestamptz | Lifecycle |
| `version` | bigint | Concurrency |

### 10.5 `app.model_license_acceptances`

| Column | Type | Description |
|---|---|---|
| `id` | varchar(40) | Acceptance ID |
| `model_package_id` | varchar(40) | Package |
| `license_id`, `license_url` | text | License identity |
| `license_content_hash` | varchar(100) null | Presented content hash |
| `accepted_by` | varchar(100) | Local user identity reference |
| `accepted_at` | timestamptz | Timestamp |

### 10.6 `app.model_installations`

| Column | Type | Description |
|---|---|---|
| `id` | varchar(40) | Installation ID |
| `model_variant_id` | varchar(40) | Variant |
| `runtime_provider` | varchar(50) | Runtime adapter |
| `runtime_model_id` | text | Runtime-visible model ID |
| `local_path_ref` | text | Protected/local reference |
| `state` | varchar(30) | ready/ready_with_warnings/removing/removed/failed |
| `content_hash` | varchar(150) | Verified content hash |
| `installed_size_bytes` | bigint | Disk usage |
| `installed_at`, `last_used_at`, `removed_at` | timestamptz null | Lifecycle |
| `runtime_binding` | jsonb | Runtime-specific non-secret config |
| `version` | bigint | Concurrency |

### 10.7 `app.model_capability_results`

| Column | Type | Description |
|---|---|---|
| `id` | varchar(40) | Probe result ID |
| `model_installation_id` | varchar(40) | Installation |
| `probe_version` | varchar(100) | Probe suite |
| `capability` | varchar(100) | `structured_output`, `tool_calling`, `image_input`, `reasoning_control`, etc. |
| `status` | varchar(20) | verified/failed/unknown/not_run |
| `observed` | jsonb | Context、Latency、画像上限/形式、Reasoning mode、Error |
| `tested_at` | timestamptz | Timestamp |

### 10.8 `app.model_role_assignments`

| Column | Type | Description |
|---|---|---|
| `id` | varchar(40) | Assignment ID |
| `scope_type` | varchar(20) | application/project/run |
| `scope_id` | varchar(40) | Scope owner |
| `role` | varchar(30) | planner/worker/critic/judge |
| `mode` | varchar(20) | fixed/auto/disabled |
| `model_installation_id` | varchar(40) null | Fixed model |
| `selection_policy` | jsonb | Auto capability/weights |
| `created_at`, `updated_at` | timestamptz | Audit |
| `version` | bigint | Concurrency |

`fixed`ではInstallation ID必須、`auto/disabled`ではnullをCHECKで保証する。

### 10.9 `app.model_runtime_snapshots`

Run再現用にInstallation、Revision、Quantization、Runtime/API version、Load parameter、Context、GPU offload、Generation parameterをImmutable JSONとして保存する。

## 11. Tool, approval, and evidence tables

### 11.1 `app.tool_definitions`

`id`, `name`, `version`, `description`, `input_schema`, `output_schema`, `risk`, `required_permissions`, `timeout_ms`, `retry_policy`, `runtime_adapter`, `is_active`, timestamps。

Unique `(name, version)`。SchemaはJSON Schema Draft/VersionをMetadataへ持つ。

### 11.2 `app.tool_grants`

`id`, `scope_type`, `scope_id`, `agent_role`, `tool_definition_id`, `permissions`, `constraints`, `created_at`, `expires_at`。

Grantは許可の上限であり、User/Project/Approval Policyを上書きしない。

### 11.3 `app.tool_calls`

| Column | Type | Description |
|---|---|---|
| `id` | varchar(40) | Tool call ID |
| `project_id`, `run_id`, `task_id` | varchar(40) | Scope |
| `agent_execution_id` | varchar(40) null | Requesting Agent |
| `tool_definition_id` | varchar(40) | Tool version |
| `state` | varchar(30) | requested/validating/awaiting_approval/running/succeeded/failed/denied/cancelled |
| `risk` | varchar(20) | Effective risk |
| `idempotency_key` | varchar(200) null | External write guard |
| `input_hash`, `output_hash` | varchar(100) null | Trace |
| `input_artifact_id`, `output_artifact_id` | varchar(40) null | Protected payload |
| `attempt_count`, `max_attempts` | integer | Retry |
| `started_at`, `finished_at` | timestamptz null | Timing |
| `error_code` | varchar(100) null | Error |

### 11.4 `app.approvals`

`id`, `project_id`, `run_id`, `tool_call_id`, `status`, `risk`, `requested_scope`, `approved_scope`, `request_summary`, `requested_at`, `expires_at`, `decided_at`, `decided_by`, `decision_reason`, `version`。

Statusは`pending`, `approved`, `rejected`, `expired`, `cancelled`。Destructive approvalのScope再利用を禁止する。

### 11.5 `app.claims`

`id`, `project_id`, `run_id`, `task_id`, `text`, `claim_type`, `confidence`, `created_at`。

### 11.6 `app.evidence`

`id`, `project_id`, `source_type`, `source_uri`, `source_version`, `locator`, `content_hash`, `excerpt_artifact_id`, `classification`, `fetched_at`, `created_at`。

### 11.7 `app.claim_evidence`

Composite key `(claim_id, evidence_id)`、`relation`は`supports`, `contradicts`, `context_only`。

### 11.8 `app.verifications`

`id`, `claim_id`, `method`, `status`, `observed`, `artifact_id`, `verified_at`, `verifier_version`。

Statusは`verified`, `contradicted`, `unknown`, `error`, `not_run`。

### 11.9 `app.judge_results`

`id`, `run_id`, `agent_execution_id`, `decision`, `scores`, `reasons`, `retryable`, `created_at`。重大Safety failureがある場合はScoreに関係なくRejectしたことをReasonへ残す。

## 12. RAG tables

### 12.1 `rag.sources`

`id`, `project_id`, `source_type`, `source_uri`, `display_name`, `access_scope`, `classification`, `status`, `created_at`, `updated_at`, `deleted_at`。

### 12.2 `rag.documents`

`id`, `source_id`, `project_id`, `document_version`, `content_hash`, `mime_type`, `metadata`, `is_active`, `indexed_at`, `superseded_at`。

Unique `(source_id, document_version)`。同一SourceのActive documentは1つに制限する。

### 12.3 `rag.chunks`

`id`, `document_id`, `project_id`, `chunk_index`, `content`, `content_hash`, `heading_path`, `locator`, `token_count`, `classification`, `created_at`。

Unique `(document_id, chunk_index)`。Search結果をProject Filterなしで返すQueryをRepositoryに実装しない。

### 12.4 `rag.embeddings`

| Column | Type | Description |
|---|---|---|
| `id` | varchar(40) | Embedding ID |
| `chunk_id`, `project_id` | varchar(40) | Scope |
| `embedding_profile_id` | varchar(40) | Model/dimension/normalization |
| `dimension` | integer | Dimension |
| `embedding` | vector | pgvector value |
| `created_at` | timestamptz | Created |

複数Dimensionを許容するためColumnはtypmodなし`vector`とし、採用Embedding profileごとにcastを使用するPartial expression indexをMigrationで作成する。

例（1536 dimension profileの場合）:

```sql
create index ix_rag_embeddings_profile_1536_hnsw
on rag.embeddings
using hnsw ((embedding::vector(1536)) vector_cosine_ops)
where embedding_profile_id = 'emb_profile_1536';
```

Dimension追加時はProfileと対応IndexをMigrationで追加する。Profile混在Queryを禁止する。

### 12.5 `rag.embedding_profiles`

`id`, `model_installation_id`, `runtime_provider`, `dimension`, `distance_metric`, `normalization`, `created_at`, `retired_at`。

Embedding Model変更時は既存値を上書きせず、新Profileで再Indexする。

### 12.6 Hybrid search

- `rag.chunks.content`へ言語設定を含むGIN full-text indexを用意する。
- Vector Top-KとKeyword Top-Kを取得し、ApplicationでReciprocal Rank Fusionまたは設定済み方式で統合する。
- `project_id`, `classification`, `access_scope`, `is_active`を検索前Filterに含める。

## 13. Evaluation tables

### 13.1 `app.evaluation_datasets`

`id`, `name`, `version`, `description`, `content_hash`, `schema`, `status`, `created_at`, `frozen_at`。Published versionを更新せず新Versionを作る。

### 13.2 `app.evaluation_cases`

`id`, `dataset_id`, `case_key`, `input`, `expected`, `grading_policy`, `tags`, `created_at`。Unique `(dataset_id, case_key)`。

### 13.3 `app.evaluation_runs`

`id`, `dataset_id`, `config_snapshot_id`, `state`, `application_build`, `aggregate_metrics`, `started_at`, `completed_at`, `error`。

### 13.4 `app.evaluation_case_results`

`id`, `evaluation_run_id`, `evaluation_case_id`, `run_id`, `status`, `scores`, `metrics`, `grader_artifact_id`, `created_at`。

### 13.5 Metric storage

Metric名、Version、Value、Unit、Numerator、Denominatorを保持する。分母0はValueをnull、Statusを`not_applicable`とする。

## 14. Routing policy and learning tables

### 14.1 `routing.feature_schemas`

`id`, `schema_key`, `version`, `json_schema`, `content_hash`, `status`, `created_at`。Published Schemaを更新せず、新Versionを追加する。Feature名、型、欠損処理、分類、Privacy属性を固定する。

### 14.2 `routing.policy_versions`

| Column | Type | Description |
|---|---|---|
| `id` | varchar(40) | Policy Version ID |
| `policy_key` | varchar(100) | Logical policy name |
| `version` | varchar(100) | Immutable version |
| `policy_type` | varchar(30) | `deterministic`, `learned` |
| `feature_schema_id` | varchar(40) | Input schema |
| `config` | jsonb | Weights/rules等の非Secret設定 |
| `artifact_id` | varchar(40) null | Learned artifact。MVP deterministicではnull可 |
| `content_hash` | varchar(150) | Config/artifact hash |
| `status` | varchar(20) | `draft`, `approved`, `active`, `shadow`, `retired` |
| `created_at`, `approved_at`, `retired_at` | timestamptz null | Lifecycle |

Unique `(policy_key, version)`。`active`/`shadow`切替はVersion Rowを変更せず、後述のDeployment recordで管理する。

### 14.3 `routing.policy_deployments`

`id`, `scope_type`, `scope_id`, `slot`, `policy_version_id`, `activated_at`, `deactivated_at`, `approved_by_ref`, `reason`, `metrics_snapshot_id`。`slot`は`active`または`shadow`。Scope/slotごとにActive期間が重複しないExclude/Transaction検証を行う。

### 14.4 `routing.decisions`

| Column | Type | Description |
|---|---|---|
| `id` | varchar(40) | Routing Decision ID |
| `run_id` | varchar(40) | Target Run |
| `policy_version_id` | varchar(40) | Actual Policy Version |
| `feature_schema_id` | varchar(40) | Feature Schema Version |
| `feature_snapshot` | jsonb | Redacted/versioned feature values |
| `selected_candidate_id` | varchar(40) null | 選択Candidate。全除外時null |
| `decision_reasons` | jsonb | Reason code/list |
| `decision_kind` | varchar(20) | `active`, `shadow`, `replay` |
| `created_at` | timestamptz | Decision time |

Active DecisionはRun/Decision stageごとに1つとする。Feature SnapshotにPrompt/画像本文、Secret、内部Reasoningを保存しない。

### 14.5 `routing.candidates`

`id`, `decision_id`, `candidate_key`, `route`, `workflow_definition_id`, `role_assignments`, `model_installation_refs`, `hard_filter_status`, `hard_filter_reasons`, `score`, `rank`, `resource_estimate`, `created_at`。除外候補も理由を残すが、URL/Path等はRedactする。

### 14.6 `routing.outcomes`

`id`, `decision_id`, `run_id`, `task_class`, `status`, `quality_metrics`, `latency_metrics`, `resource_metrics`, `retry_count`, `fallback_count`, `safety_gate_result`, `human_feedback_ref`, `completed_at`。Unique `(decision_id)`。遅延Human feedbackは新しいFeedback table/Eventとして追記し、元Outcomeを監査不能に上書きしない。

### 14.7 `routing.training_datasets`

Post-MVP用。`id`, `name`, `version`, `selection_query_hash`, `source_window`, `feature_schema_id`, `content_hash`, `consent_policy_version`, `redaction_version`, `status`, `created_at`, `frozen_at`。Datasetは承認済みDecision/Outcome参照だけを持ち、Published versionは不変とする。

### 14.8 `routing.policy_evaluations`

`id`, `policy_version_id`, `baseline_policy_version_id`, `training_dataset_id`, `evaluation_run_id`, `mode`, `metrics`, `safety_violations`, `gate_result`, `created_at`。`mode`は`offline`, `replay`, `shadow`。Promotionは`gate_result='passed'`とHuman approval参照を必須にする。

## 15. Artifact and configuration tables

### 15.1 `app.artifacts`

`id`, `project_id`, `run_id`, `kind`, `storage_provider`, `storage_key`, `content_hash`, `size_bytes`, `mime_type`, `classification`, `encryption_key_ref`, `metadata`, `created_at`, `expires_at`, `deleted_at`。画像Artifactの`metadata`には検証済みWidth/Height/Frame/Decoder versionを保持し、EXIF等の不要Metadataを複製しない。

`storage_key`はAllowlisted base directoryに対するLogical keyとし、任意Absolute pathを許可しない。

### 15.2 `app.config_snapshots`

`id`, `project_id`, `schema_version`, `config_json`, `config_hash`, `application_build`, `created_at`。Secret値は含めず`secret_ref`だけを保持する。

### 15.3 `app.workflow_definitions`

`id`, `name`, `version`, `definition`, `content_hash`, `status`, `created_at`。RunはDefinition ID/versionを固定する。

### 15.4 `app.prompt_templates`

`id`, `role`, `name`, `version`, `template_artifact_id`, `content_hash`, `status`, `created_at`。本文Retention policyを適用する。

## 16. Operational tables

### 16.1 `ops.outbox_messages`

`id`, `aggregate_type`, `aggregate_id`, `event_type`, `event_version`, `payload`, `created_at`, `available_at`, `processed_at`, `attempt_count`, `last_error`。

`processed_at is null`のPartial indexを作成する。Consumerは冪等に処理する。

### 16.2 `ops.work_items`

`id`, `work_type`, `run_id`, `task_id`, `priority`, `state`, `payload`, `available_at`, `lease_owner`, `lease_expires_at`, `attempt_count`, `max_attempts`, timestamps。

Worker取得例:

```sql
select id
from ops.work_items
where state = 'queued'
  and available_at <= now()
order by priority desc, available_at
for update skip locked
limit 1;
```

取得Transaction内で`running`とLeaseを設定してCommitする。長時間処理中にTransactionを保持しない。

### 16.3 `ops.instance_heartbeats`

`instance_id`, `process_type`, `process_version`, `started_at`, `last_seen_at`, `metadata`。Stale instance検出とDiagnosticsに使用する。

### 16.4 `audit.events`

| Column | Type | Description |
|---|---|---|
| `id` | varchar(40) | Audit ID |
| `project_id` | varchar(40) null | Scope |
| `actor_type`, `actor_id` | varchar | user/agent/process |
| `action` | varchar(150) | Action name |
| `resource_type`, `resource_id` | varchar | Target |
| `result` | varchar(30) | allowed/denied/succeeded/failed |
| `correlation_id`, `run_id`, `tool_call_id` | varchar null | Trace |
| `details` | jsonb | Redacted details |
| `created_at` | timestamptz | Timestamp |

Update/Delete権限をApplication Roleに与えない。月単位Partitionを採用できる。

## 17. Transaction design

### 17.1 Aggregate update

1. Aggregateを`id, version`で取得する。
2. Domain invariantを検証する。
3. `where id=@id and version=@expected`で更新する。
4. 影響行0ならConcurrency conflictとする。
5. EventとOutboxを同一Transactionで追加する。
6. Commit後に通知する。

### 17.2 External call

1. Execution/Tool Callを`running`へ確定してCommitする。
2. DB Transaction外でModel/Toolを呼び出す。
3. 結果Artifactを安全に書き込む。
4. 新TransactionでExecution結果、Claim/Evidence、Eventを確定する。
5. Process停止時はLease期限後にRecovery policyを適用する。

### 17.3 Approval

Approvalの`pending -> approved/rejected/expired`はOptimistic lockで一度だけ遷移する。Tool Call開始時にApprovalの状態、Scope、有効期限を再検査する。

### 17.4 Chat branch and routing decision

- 編集/再生成ではChat Branch、置換Message、Attachment参照、Run、System Prompt/Config Snapshotを1 Transactionで追加し、元Messageを更新しない。
- Active RoutingではDecision、Candidate、選択ID、RunへのPolicy Version参照、Outbox Eventを1 Transactionで確定する。
- Model/Tool実行後のOutcomeは別Transactionで冪等Upsertし、DecisionがないOutcomeを作らない。
- Policy Promotion/Rollbackは新Deployment Rowの追加と旧Deploymentの終了を1 Transactionで行い、同一ScopeのActive slotを二重化しない。

## 18. Referential actions

| Relationship | Delete behavior |
|---|---|
| Project -> Chat/Run/RAG | RESTRICT; Archive/retention jobを使用 |
| Chat -> Message/Run | RESTRICT |
| Chat Folder -> Chat | RESTRICT; empty folderだけ削除可 |
| Message -> Attachment/Branch | RESTRICT; retention jobを使用 |
| Run -> Task/Event/Execution | RESTRICT |
| Model Package -> Variant | RESTRICT if installation exists |
| Installation -> Role Assignment | RESTRICT |
| RAG Source -> Document/Chunk | Logical deactivate, later retention delete |
| Artifact reference | RESTRICT until reference count/retention permits |
| Routing Policy -> Decision/Deployment | RESTRICT; retire only |
| Routing Decision -> Candidate/Outcome | RESTRICT |

Cascade deleteをRun/Projectの大量データへ使用しない。削除JobをCheckpoint可能なBatchとして実行する。

## 19. Security

### 19.1 Database roles

| Role | Permission |
|---|---|
| `aiorch_migrator` | Schema DDL、Migrationのみ |
| `aiorch_app` | Application CRUD、Audit append |
| `aiorch_readonly` | Diagnostics/report read |
| `aiorch_backup` | Backupに必要な最小権限 |

- `trust`認証を使用しない。
- CredentialはSecret Storeで管理する。
- Network interfaceはLoopbackだけにBindする。
- Tool SQL用CredentialをApplication DBへ接続させない。
- Project scope漏れをIntegration Testで検査し、必要に応じてRLSをDefense in depthとして有効化する。

### 19.2 Sensitive data

- Secret本体をDBへ保存しない。
- Prompt/Output/ArtifactはData classificationを持つ。
- Restricted ArtifactはDPAPI保護Keyで暗号化する。
- Path、URL、Prompt本文をLog/Audit detailへ無条件コピーしない。
- Backupにも同じ分類とAccess controlを適用する。
- Hugging Face Token、Download署名URL、Resume credentialをDBへ保存せずSecret/Protected referenceだけを置く。
- Routing Feature/OutcomeにPrompt本文、画像、個人情報、Secret、内部Reasoningを直接保存しない。学習対象可否とRedaction Versionを保持する。

## 20. Retention and deletion

| Data | Default policy | Notes |
|---|---|---|
| Project/Chat metadata | User deletionまで | Archiveは保持 |
| Run/Event/Task | 180 days configurable | Pinned/Evaluation evidence除外可 |
| Prompt/Output Artifact | 30 days configurable | Hash/metricは長期保持可 |
| Tool Artifact | 30 days or Project policy | External write evidence延長可 |
| Audit | 365 days configurable | Compliance policy優先 |
| RAG active source | Source active中 | Deleted sourceは即検索除外 |
| Evaluation Dataset/result | Explicit deletionまで | Comparison再現性 |
| Download job | 30 days after terminal | Installation/provenanceは保持 |
| Removed model metadata | 180 days | Fileは削除、provenance保持 |
| Chat branch/System Prompt Version | Chat retentionと同じ | Run参照中は削除不可 |
| Image Artifact | 30 days configurable | Message/Run/Evaluation参照とProject policyを優先 |
| Routing Decision/Candidate/Outcome | 180 days configurable | Approved training/evaluation参照中は保持 |
| Routing Policy/Feature Schema/Promotion | Explicit deletionまで | 再現/rollback用。参照中Versionは削除不可 |

Retention jobはReference、Legal hold、Evaluation dependencyを検査してから物理削除する。

## 21. Backup and restore

### 21.1 Backup set

- PostgreSQL logical or physical backup
- Artifact manifestと対象Artifact
- Application/Schema version manifest
- Config（Secret本体を除く）
- Model installation manifest（Model file自体は既定で除外し再Download可能）
- RAG source manifest
- Routing Policy/Feature Schema/Deployment manifest

### 21.2 Consistency

DB backup開始時点のArtifact manifestを作成し、manifest参照ArtifactをBackupする。Model/Artifact Download中のTemporary fileは除外する。

### 21.3 Restore validation

- PostgreSQL major/extension互換性
- Schema version
- Artifact hash
- Project Folder存在/権限
- Model installation path/hash
- Embedding profile/index
- Latest nonterminal Run state
- Active/Shadow Routing PolicyとArtifact hash
- Message Branch、System Prompt Version、Image Artifact参照整合性

詳細手順は[運用・保守手順書](operations-and-maintenance-guide.md)を参照する。

## 22. Migration strategy

- Migration IDはRelease順に単調増加する。
- Schema changeはExpand -> Application switch -> Contractを原則とする。
- Destructive Migration前に自動Backupと空き容量検査を要求する。
- 長時間Index作成は進捗とCancel/Retry手順を持つ。
- pgvector profile追加はIndex作成完了まで検索対象にしない。
- Migration失敗時はApplicationをSafe modeで起動し、書き込みを禁止する。
- Down migrationだけに依存せず、Backup restoreを正式Rollback手段とする。

## 23. Performance and maintenance indexes

最低限、次を監視する。

- Nonterminal run/task/work itemのQuery plan
- `run_events`と`audit.events`の増加量
- HNSW index size、検索Latency、Recall evaluation
- Dead tuples、Autovacuum、Table/Index bloat
- DB/Artifact/Model DirectoryのDisk使用量
- Outbox backlog、Lease expiration数
- Routing Decision/Outcome未結合数、Policy別件数、Training Event増加量
- Image Artifact容量とValidation failure率

Indexは実Queryと`EXPLAIN (ANALYZE, BUFFERS)`結果に基づいて変更する。全JSONB columnへ無差別GIN indexを作成しない。

## 24. Data access implementation rules

- EF Core DbContextはUnit of Work単位で短命にする。
- UI threadからDbContextを使用しない。
- CancellationTokenをDB操作へ伝播する。
- N+1 Queryを避け、Run detailはRead model/projectionを使用する。
- Raw SQLはRepository内に閉じ、Parameter bindingを必須とする。
- JSONB payloadはC# typeとSchema versionを持つ。
- Routing JSONBはFeature/Metric Schema VersionとC# typeを必須とし、任意Keyを学習入力へ直接流さない。
- DateTimeはUTC `DateTimeOffset`を基本とする。
- DB EntityをそのままAPI DTOとして返さない。

## 25. Validation checklist

- Primary/Foreign/Unique/Check constraintsがMigrationに存在する
- Project Scopeを外したRepository methodがない
- Nonterminal Run recovery queryにIndexが使用される
- Audit update/delete権限がApplication Roleにない
- Backup/RestoreでArtifact hashが一致する
- Embedding dimension/profileが一致する
- Expired ApprovalでToolが開始されない
- Role参照中Modelを削除できない
- RetentionがEvaluation/Legal holdを破壊しない
- Migration前後でContract TestがPassする
- 発言編集/途中再生成で元Message/System Prompt/Runが更新されない
- Image AttachmentのMagic/MIME/Dimensions/HashとArtifactが一致する
- Hugging Face Repository IDとResolved CommitがCanonical/Immutableである
- Active Routing DecisionがPolicy/Feature Version、全Candidate、Outcomeへ追跡できる
- Routing Feature/Log/DBにSecret、画像本文、内部Reasoningが含まれない
- Policy Promotion/RollbackでActive slotが一意であり、参照済みVersionを変更しない

## 26. Related documents

- [Requirements specification](requirements-specification.md)
- [Basic design](basic-design.md)
- [Detailed design](detailed-design.md)
- [API and external integration](api-and-external-integration-specification.md)
- [Operations and maintenance](operations-and-maintenance-guide.md)
