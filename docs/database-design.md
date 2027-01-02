# AI Orchestration Application Database Design

## 1. Document information

| Item | Value |
|---|---|
| Document | Database design specification |
| Database | Application-managed SQLite |
| Access | Current-user local file only; no network listener |
| Application data access | C#/.NET, Microsoft.Data.Sqlite through Persistence ports |
| Status | MVP logical and physical baseline |

## 2. Purpose

本書は、Project、Chat、Agent Workflow、Model、Tool、RAG、Evaluation、Auditを保存するDatabase Schema、制約、Index、Transaction、Migration、Retentionを定義する。

## 3. Design principles

1. `%LOCALAPPDATA%\AiOrchestration\data\ai-orchestration.db`のSQLite fileをDurable stateの正本とする。
2. Aggregate invariantはDomainとDB Constraintの両方で保護する。
3. Run状態変更とEvent/Outbox追加を同一Transactionで行う。
4. 外部Model/Tool Call中にDB Transactionを保持しない。
5. Project Scopeを全データへ伝播し、Cross-project参照を防止する。
6. 大容量ContentはArtifact Storeへ分離し、DBにはReferenceとHashを保存する。
7. Model、Prompt、Workflow、Datasetは再現性のためVersion/Snapshotを保存する。
8. Wake-up CacheとVector Indexは消失可能とし、SQLite正本から再構築できるようにする。Queue/Outbox row自体は正本である。
9. Archive、Retention、Physical deletionを区別する。
10. UTC ISO 8601 textを使用し、Applicationの`DateTimeOffset`で正規化する。
11. Local Host内のPersistence serviceを唯一のWriterとし、Desktop、CLI、Worker、ToolはDB fileを直接開かない。
12. `journal_mode=WAL`, `foreign_keys=ON`, `synchronous=FULL`, bounded `busy_timeout`を起動時に検証する。

SQLiteは同時に保留できるWrite transactionが1つであるため、単一Writerと短いTransactionを製品Invariantとする。[Microsoft.Data.Sqlite transactions](https://learn.microsoft.com/dotnet/standard/data/sqlite/transactions) WAL/Foreign Key/一貫SnapshotはSQLite公式仕様に従う。[WAL](https://www.sqlite.org/wal.html) [Foreign keys](https://www.sqlite.org/foreignkeys.html) [Online Backup API](https://www.sqlite.org/backup.html)

## 4. Database topology

```mermaid
flowchart LR
    H["C# Local Host / single writer"] --> P["SQLite DB + WAL"]
    W["C# Orchestrator Worker"] -->|authenticated Queue port| H
    T["C# Tool Worker"] -->|restricted result port| H
    P --> V["Rebuildable vector index"]
    P --> O["Outbox / Work Queue"]
    B["Backup job"] --> P
    P -. reference .-> A["Local Artifact Store"]
    P -. reference .-> M["Local Model Directory"]
```

- DB file、`-wal`、`-shm`、BackupはCurrent userだけが読書きできるDirectoryへ配置する。
- Local Host以外のProcessはDB path/connectionを受け取らず、Application/Queue port経由で操作する。
- Toolの任意SQL実行機能をApplication SQLite fileへ接続しない。
- First runとUpdateでApplication自身がSchema Migrationを実行し、失敗時はSafe modeへ移行する。

## 5. Logical namespaces and physical table names

| Logical namespace | Purpose |
|---|---|
| `app` | Project、Chat、Run、Model、Tool、Evaluationの正本 |
| `routing` | Routing Policy、Feature、Candidate、Decision、Outcome、Promotion |
| `rag` | RAG Source、Document、Chunk、Embedding |
| `ops` | Outbox、Queue、Lease、Migration metadata |
| `audit` | Append-only audit event |

SQLiteはSchema namespaceを持たないため、本書の論理名`app.projects`、`routing.decisions`、`rag.chunks`、`ops.work_items`、`audit.events`を、それぞれ物理Table `app_projects`、`routing_decisions`、`rag_chunks`、`ops_work_items`、`audit_events`へ一意にMappingする。Migration、Repository、Query plan evidenceでは物理名を使用する。

## 6. Naming and type conventions

| Item | Convention |
|---|---|
| Table/column/index | `snake_case` |
| Primary key | `id varchar(40)`; application-generated prefixed UUIDv7 |
| Foreign key | `<entity>_id` |
| Timestamp | UTC ISO 8601 `text` |
| Optimistic version | `version bigint` |
| Enum | `text` + CHECK constraint |
| JSON | canonical UTF-8 JSON `text` with application schema validation and `json_valid` CHECK where applicable |
| Hash | algorithm-prefixed lowercase text or `blob` |
| Size/count | `bigint` for bytes/tokens/counters |
| Soft archive | `archived_at text null` |
| Physical deletion marker | `deletion_requested_at`, `deleted_at` where needed |

Table catalog中の`varchar`/`bigint`/`boolean`はDomain上の論理型を表す。SQLite Migrationではそれぞれ`TEXT`/`INTEGER`/`INTEGER CHECK(value IN (0,1))`へMappingし、ID/Enum lengthはApplication validationと必要な`length(...)` CHECKで制約する。SQLiteの動的型付けへ暗黙依存しない。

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
| `pinned_at` | text | Yes | UTC pin timestamp |
| `created_at` | text | No | UTC created timestamp |
| `updated_at` | text | No | UTC updated timestamp |
| `archived_at` | text | Yes | UTC archived timestamp |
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
| `created_at` | text | No | UTC created timestamp |
| `deactivated_at` | text | Yes | UTC deactivated timestamp |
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
| `captured_at` | text | UTC capture time |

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
| `pinned_at` | text null | UTC pin timestamp |
| `created_at`, `updated_at`, `archived_at` | text | UTC lifecycle timestamps |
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
| `source_message_ids` | text | Versioned JSON summary source IDs |
| `created_at` | text | UTC created timestamp |

MessageはInsert-onlyとし、`public_content`、`branch_id`、親参照を更新しない。発言編集と途中再生成は新Branchと新Messageを追加する。Internal reasoningを`messages.public_content`へ保存せず、ProviderのReasoning/Thinking contentもArtifact化しない。

### 8.6 `app.chat_folders`

| Column | Type | Description |
|---|---|---|
| `id` | varchar(40) | Chat Folder ID |
| `project_id` | varchar(40) | Owner project |
| `name` | varchar(200) | Project内表示名 |
| `sort_order` | integer | UI表示順 |
| `created_at`, `updated_at` | text | UTC lifecycle timestamps |
| `version` | bigint | Concurrency |

同一Project・同一親（最上位を含む）内で lower(name) を一意とする。子FolderやChatを含む場合は削除を拒否する。

### 8.7 `app.chat_branches`

| Column | Type | Description |
|---|---|---|
| `id` | varchar(40) | Branch ID |
| `chat_id` | varchar(40) | Owner Chat |
| `parent_branch_id` | varchar(40) null | 派生元Branch |
| `branch_point_message_id` | varchar(40) null | 派生地点 |
| `reason` | varchar(30) | `initial`, `fork`, `edit`, `regenerate` |
| `created_at` | text | UTC created timestamp |

### 8.8 `app.chat_system_prompt_versions`

| Column | Type | Description |
|---|---|---|
| `id` | varchar(40) | Version ID |
| `chat_id` | varchar(40) | Owner Chat |
| `version_number` | integer | Chat内単調増加Version |
| `content_artifact_id` | varchar(40) null | Policyが本文保存を許す場合のArtifact |
| `content_hash` | varchar(100) | Prompt hash |
| `created_at` | text | UTC created timestamp |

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
| `created_at` | text | UTC created timestamp |

`valid`だけをModel requestへ関連付ける。Animated WebP、上限超過、Magic/MIME不一致はRun開始前に拒否する。

## 9. Orchestration tables

### 9.1 `app.runs`

| Column | Type | Description |
|---|---|---|
| `id` | varchar(40) | Run ID |
| `project_id` | varchar(40) | Denormalized scope |
| `chat_id` | varchar(40) | Chat |
| `chat_branch_id` | varchar(40) | Conversation Branch snapshot |
| `request_message_id` | varchar(40) | 依頼発言。再生成時は分岐点となる質問のIDを保存し、公開回答の親にも使う。旧版の行は変更しない |
| `system_prompt_version_id` | varchar(40) null | Applied System Prompt Version |
| `reasoning_mode` | varchar(20) | `model_default`, `enabled`, `disabled` |
| `state` | varchar(30) | Current state |
| `route` | varchar(20) null | `simple`, `standard`, `complex` |
| `completion_reason` | varchar(40) null | Accepted/retry limit/etc. |
| `config_snapshot_id` | varchar(40) | Immutable execution config |
| `routing_decision_id` | varchar(40) null | Active Routing Decision |
| `revision_count` | integer | Run revision count |
| `max_revisions` | integer | Limit snapshot |
| `deadline_at` | text null | UTC overall deadline |
| `started_at`, `completed_at` | text null | UTC lifecycle timestamps |
| `created_at`, `updated_at` | text | UTC audit timestamps |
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
| `payload` | text | Versioned canonical JSON event payload |
| `classification` | varchar(20) | Data classification |
| `created_at` | text | UTC created timestamp |

`unique(run_id, sequence)`。Eventは更新せず追記する。SSE再接続は`sequence`をCursorとして使用する。

### 9.2.1 `app.run_plans`

| Column | Type | Description |
|---|---|---|
| `id` | varchar(40) | Plan ID |
| `run_id` | varchar(40) | Run。MVPはUniqueで1 Run 1 accepted Plan |
| `schema_version` | varchar(100) | `task-plan-v1` |
| `content_hash` | varchar(80) | Canonical Plan JSONのSHA-256 |
| `task_count` | integer | 1..12 |
| `created_at` | text | UTC timestamp |

`unique(run_id)`と`unique(run_id, content_hash)`を持つ。Planは更新せず、異なるHashでの再送は競合とする。

### 9.3 `app.tasks`

| Column | Type | Description |
|---|---|---|
| `id` | varchar(40) | Task ID |
| `run_id`, `project_id` | varchar(40) | Scope |
| `plan_id` | varchar(40) | Accepted Plan |
| `task_key` | varchar(100) | Plan内の安定Key |
| `parent_task_id` | varchar(40) null | Hierarchy |
| `type` | varchar(40) | research/code/review/etc. |
| `title` | varchar(300) | Task title |
| `objective` | text | Objective |
| `acceptance_criteria` | text | Versioned JSON string list/schema |
| `required_capabilities` | text | Versioned JSON capability list |
| `risk_level` | varchar(20) | low/medium/high/critical |
| `state` | varchar(30) | pending/ready/running/etc. |
| `plan_position` | integer | Canonical Topological orderの1-based位置 |
| `attempt_count`, `max_attempts` | integer | Retry |
| `created_at`, `updated_at` | text | UTC audit timestamps |
| `version` | bigint | Lock |

`unique(run_id, task_key)`。このbounded Sliceの初期状態は依存なしが`ready`、依存ありが`pending`で、Task実行開始は後続Sliceとする。Title、Objective、Acceptance Criteria、CapabilityはSQLite内部契約であり、公開Eventへ複製しない。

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
| `lease_expires_at` | text null | UTC recovery lease |
| `work_item_id` | varchar(40) | Authoritative Run work item |
| `completion_schema_version` | varchar(50) null | Terminal result schema |
| `completion_hash` | varchar(80) null | Canonical terminal result SHA-256 |
| `result_code` | varchar(100) null | Safe successful result classification |
| `error_code` | varchar(100) null | Standard error |
| `runtime_model_id` | text null | `task-generation-result-v1`で使用した明示設定済みRuntime Model ID |
| `prompt_template_version` | varchar(100) null | `worker-task-text-v1` |
| `public_output` | text null | 1..32768文字の公開Text結果。このbounded SliceではInline保存 |
| `public_output_hash` | varchar(80) null | 公開Text UTF-8のSHA-256 |
| `usage_json` | text null | Version付き非負input/output/total token usage |
| `finish_reason` | varchar(100) null | Provider非依存の安全な終了分類 |
| `started_at`, `finished_at` | text null | UTC timing |
| `created_at`, `updated_at` | text | UTC audit timestamps |
| `version` | bigint | Optimistic lock |

`unique(task_id, attempt_number)`。1 Runにrunning Attemptは最大1件とし、Partial unique indexで固定する。新規AttemptはReady Taskを`plan_position`, Task ID順で取得し、Taskの`attempt_count`とversionを同じTransactionで増やす。Attempt LeaseはRun work Lease期限以下とし、失効後はAttempt ID/attempt numberを変えず別Workerへ再割当できる。

Terminal commitは既存`task-result-v1`またはText生成用`task-generation-result-v1`とCanonical completion hashを保存する。同じHashの現在/直前Task version再送だけをReplayする。`task-generation-result-v1`成功時はRuntime Model ID、Prompt Template Version、公開出力/Hash、Usage、Finish reasonを同じAttempt行へ保存し、失敗時はModel/Templateと安全なErrorだけを保存する。公開出力は32768文字に制限するためこのbounded SliceではInlineとし、より大きい出力、画像、Tool結果、回答候補の長期保持は`app.artifacts`外部化を先に仕様化する。成功時はTask/Attemptを`succeeded`にして全Dependency成功済みTaskを`ready`へ解放する。失敗時はAttemptを`failed`にし、残AttemptがあればTaskを`ready`、なければ`failed`にする。Task/Attempt/Dependency解放/Event/Outboxは同一Transactionで更新し、Run/work itemは後続Workflow Sliceまで`executing/running`を維持する。

### 9.5.1 `app.answer_candidates` and `app.run_task_outcomes`

`app_answer_candidates`は`id`, `run_id`, `project_id`, `source_task_id`, `source_attempt_id`, `public_output_hash`, `state='proposed'`, `created_at`を持ち、`run_id`をUniqueとする。回答本文は複製せず`app_task_attempts.public_output`を正本とし、CandidateはSource参照とHashだけを保持する。Sourceは同じRun/Projectの`succeeded`かつ`task-generation-result-v1` Attemptでなければならない。

`app_run_task_outcomes`は`id`, `work_item_id`, `run_id`, `committed_by_worker_id`, `outcome_schema_version='run-task-outcome-v1'`, `outcome_kind='review_pending|failed'`, `outcome_hash`, `answer_candidate_id` nullable, `response_json`, `created_at`を持ち、`run_id`と`work_item_id`をそれぞれUniqueとする。Outcome hashとResponseはCommit後Response断のExact replay正本である。成功OutcomeはCandidate、Run=`criticizing`、current work=`completed`、`run.review.v1` work、Event/Outboxを同一Transactionで作る。失敗Outcomeは残Task取消、Run/work=`failed`、Event/Outboxを同一Transactionで作り、Candidate/Review workを作らない。

### 9.5.2 `app.critic_reviews`

`app_critic_reviews`は`id`, `project_id`, `run_id`, `work_item_id`, `answer_candidate_id`, `committed_by_worker_id`, `result_schema_version='critic-result-v1'`, `decision='accepted|revision_required|rejected'`, `findings_json`, `review_hash`, `response_json`, `next_work_item_id` nullable, `created_at`を持ち、`work_item_id`をUniqueとする。`findings_json`は1..16件のCanonical finding配列で、`finding_key`, `category`, `severity`, `code`, `evidence_gap`, 任意の`revision_instruction`を保持する。Instruction本文は保護対象であり公開Event/Outboxへ複製しない。

Critic ContextはRun request Message、Candidate source Attempt、Plan/Taskの正本から都度構成し、別のContext本文Rowへ複製しない。Critic commitはReview row、Run state/version/revision count、current `run.review.v1` work終端化、任意の`run.verify.v1`または`run.revision.v1` work、`critic.review.recorded.v1`と後続Phase/Failure Event/Outboxを同一Transactionで保存する。`accepted`はRun=`verifying`、`revision_required`かつ`revision_count < max_revisions`はcountを1増やしてRun=`revising`、重大Safety `rejected`は`completion_reason=critic_rejected`、Revision予算枯渇は`completion_reason=revision_limit_exhausted`でRun=`failed`とする。Review hash/Responseは同時再送と応答断のExact replay正本である。

### 9.5.3 `app.verification_batches`

`app_verification_batches`は`id`, `project_id`, `run_id`, `work_item_id`, `answer_candidate_id`, `source_critic_review_id`, `committed_by_worker_id`, `context_schema_version='verification-context-v1'`, `result_schema_version='verification-result-v1'`, `verifier_version='deterministic-verifier-v1'`, `verification_hash`, `response_json`, `next_work_item_id`, `created_at`を持つ。`run_id`と`work_item_id`を各Uniqueとし、Candidate、受理済みCritic Review、Verify workが同じRun/Project ScopeであることをTriggerで固定する。Hash/Responseは同時再送、Host再起動、Commit後応答断のExact replay正本である。

`ops_work_items`は`work_type='run.verify.v1'`と`work_type='run.judge.v1'`のそれぞれに対し`(run_id, work_type)` Partial unique indexを持ち、各RunのVerify/Judge workをDB境界でも1件に固定する。

Verifier ContextはCandidate source Attemptと受理済みCritic Reviewの正本から都度構成し、本文をBatchへ複製しない。Verification commitはBatch、Claim、Verification、Run=`judging`、current `run.verify.v1` work完了、`run.judge.v1` work、`verification.completed.v1`と後続Phase Event/Outboxを同一Transactionで保存する。

### 9.6 `app.checkpoints`

| Column | Type | Description |
|---|---|---|
| `id` | varchar(40) | Checkpoint ID |
| `run_id` | varchar(40) | Run |
| `state_name` | varchar(50) | Workflow state |
| `state_version` | integer | Serialization version |
| `state_json` | text | Versioned canonical JSON resumable state |
| `created_at` | text | UTC created timestamp |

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
| `usage` | text | Versioned JSON tokens/context/throughput |
| `started_at`, `finished_at` | text | UTC timing |
| `error_code` | varchar(100) null | Error |

## 10. Model management tables

### 10.1 `app.model_catalog_sources`

| Column | Type | Description |
|---|---|---|
| `id` | varchar(40) | Source ID |
| `provider` | varchar(50) | Adapter type |
| `display_name` | varchar(200) | Name |
| `config` | text | Versioned canonical JSON non-secret config |
| `secret_ref` | varchar(300) null | Secret Store reference |
| `is_active` | boolean | Enabled |
| `last_synced_at` | text null | UTC sync time |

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
| `declared_capabilities` | text | Versioned JSON unverified capabilities |
| `license_metadata` | text | Versioned JSON ID, URL, acceptance |
| `source_uri` | text | Provenance |
| `gated_status` | varchar(20) | `public`, `gated`, `private`, `unknown` |
| `metadata` | text | Versioned canonical JSON provider metadata |
| `fetched_at` | text | UTC freshness timestamp |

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
| `requirements` | text | Versioned JSON CPU/RAM/VRAM/Disk estimate |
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
| `error` | text null | Versioned canonical JSON standard error |
| `created_at`, `updated_at`, `completed_at` | text | UTC lifecycle timestamps |
| `version` | bigint | Concurrency |

### 10.5 `app.model_license_acceptances`

| Column | Type | Description |
|---|---|---|
| `id` | varchar(40) | Acceptance ID |
| `model_package_id` | varchar(40) | Package |
| `license_id`, `license_url` | text | License identity |
| `license_content_hash` | varchar(100) null | Presented content hash |
| `accepted_by` | varchar(100) | Local user identity reference |
| `accepted_at` | text | UTC timestamp |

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
| `installed_at`, `last_used_at`, `removed_at` | text null | UTC lifecycle timestamps |
| `runtime_binding` | text | Versioned canonical JSON runtime-specific non-secret config |
| `version` | bigint | Concurrency |

### 10.7 `app.model_capability_results`

| Column | Type | Description |
|---|---|---|
| `id` | varchar(40) | Probe result ID |
| `model_installation_id` | varchar(40) | Installation |
| `probe_version` | varchar(100) | Probe suite |
| `capability` | varchar(100) | `structured_output`, `tool_calling`, `image_input`, `reasoning_control`, etc. |
| `status` | varchar(20) | verified/failed/unknown/not_run |
| `observed` | text | Versioned JSON Context、Latency、画像上限/形式、Reasoning mode、Error |
| `tested_at` | text | UTC timestamp |

### 10.8 `app.model_role_assignments`

| Column | Type | Description |
|---|---|---|
| `id` | varchar(40) | Assignment ID |
| `scope_type` | varchar(20) | application/project/run |
| `scope_id` | varchar(40) | Scope owner |
| `role` | varchar(30) | planner/worker/critic/judge |
| `mode` | varchar(20) | fixed/auto/disabled |
| `model_installation_id` | varchar(40) null | Fixed model |
| `selection_policy` | text | Versioned JSON auto capability/weights |
| `created_at`, `updated_at` | text | UTC audit timestamps |
| `version` | bigint | Concurrency |

`fixed`ではInstallation ID必須、`auto/disabled`ではnullをCHECKで保証する。

FR-AGT-032 の generation_model はタスク失敗時に app_task_attempts.completion_response、計画・批評・最終判定の失敗時に run.failed.v1 の既存JSON（イベント・Outbox）へ確定処理と同じトランザクションで記録する。既存行は変更せず、旧記録の参照には app_run_model_usage の run_id と role を使用。DDL変更なし。

FR-AGT-031 は既存の app_task_attempts.completion_response JSONに任意の failed_role を追加する。Hostがリース・版・Run設定を検証し、エラーコード、完了ハッシュ、タスク状態と同じトランザクションで保存する。DDL変更なし。失敗したRunの読取時のみ app_runs.completion_reason、失敗確定タスクの最終試行、固定版の app_role_model_settings を参照し、改名・削除前の担当名を復元する。旧行の書き換えは行わない。

FR-AGT-030 では app_role_model_settings.models_json に userAgents を格納する。有効な担当があれば has_overrides=1。設定変更はHostによる既存の版照合と追記を使う。移行020で app_run_model_usage のrole制約を自作IDにも拡張し、既存の行と一意性を維持する。Hostは実行リース・状態・固定版の有効なIDを照合して実績を記録する。指示・助言は実績に複製しない。

FR-AGT-024 では移行019で app_role_model_settings に chat_id（NULLは共通、既存行も共通）と inherit_global を追加する。版は全体で一意の追記式。Hostが有効なチャットと設定の版を同一書込トランザクションで照合し、設定または継承に戻した記録を追加する。Run作成時は対象チャットの最新行が個別ならその行、継承または未登録なら最新の共通行を選ぶ。選択した行に上書きがない場合は role_model_version をNULLとし、他の設定に戻らない。以前の版と履歴は保持する。旧版へ戻す場合は更新前のバックアップを使用する。

FR-AGT-023 では app_role_model_settings.models_json に usePlanner、useCritic、useJudge を追加する。従来の has_overrides は有効な割当または役割の省略があれば1。割当がオフでも省略設定はRunに紐づく。旧JSONは全役割有効。SQLite移行018で app_verification_batches の source_critic_review_id と next_work_item_id をNULL許可にする。既存の参照は維持し、スコープ検査は対応する役割を省略した場合にだけNULLを許す。Critic省略時も候補の処理待ち区分はreview_pendingで、次の仕事は直接検証。Judge省略時は検証とRun終端・必要なメッセージ・Chat版・Event・Outboxを同一トランザクションで保存する。旧版に戻す場合は移行前のバックアップを使う。

FR-AGT-021 のSQLite移行017で app_run_model_usage を追加する。run_id は app_runs への外部キー。run_id、role、file_name、repository、revision の組を一意とし、配布元のない場合は後二者を空文字とする。HostがリースとRun状態の確認、重複を無視した挿入を一つの書込みトランザクションで実行する。独立した実績記録で、Runの版・イベント列・Outboxは変更しない。既存Runへの補完なし。検証の実績は app_verification_batches を参照。

FR-AGT-019のアプリ共通設定はSQLite移行016で `app_role_model_settings` に版ごとの4役のJSON、指定有無、UTC日時を追記する。初期版0は全て既定。Local Hostのみが書込み、最新の版番号を条件に次版を挿入する。FR-AGT-022では既存のmodels_jsonにenabledを保存し、旧JSONの省略時はtrueとする。FR-AGT-025のsingleModelも同じJSONに保存する。旧行はdefaultとして読み、has_overridesは選択中の方式に既定以外の指定があるか、役割を省略するときに1とする。スキーマ変更・旧行の更新は不要。Run作成時に有効な指定があれば `app_runs.role_model_version` でその版を参照する（削除制限）。移行016より前のRunおよび指定も省略もないRunはNULL。インストール先のパス、秘密情報、プロンプトは格納しない。旧版への切戻しには移行前バックアップを使う。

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
| `started_at`, `finished_at` | text null | UTC timing |
| `error_code` | varchar(100) null | Error |

### 11.4 `app.approvals`

`id`, `project_id`, `run_id`, `tool_call_id`, `status`, `risk`, `requested_scope`, `approved_scope`, `request_summary`, `requested_at`, `expires_at`, `decided_at`, `decided_by`, `decision_reason`, `version`。

Statusは`pending`, `approved`, `rejected`, `expired`, `cancelled`。Destructive approvalのScope再利用を禁止する。

### 11.5 `app.claims`

`id`, `project_id`, `run_id`, `task_id`, `answer_candidate_id`, `verification_batch_id`, `claim_key`, `text`, `claim_type`, `confidence`, `created_at`。最初のVerifier Sliceは1 Batch 1 Claim、`claim_key='candidate'`、Candidate本文と完全一致する`text`を使用し、`unique(verification_batch_id, claim_key)`とする。本文は保護対象であり公開Event/Outboxへ複製しない。

### 11.6 `app.evidence`

`id`, `project_id`, `source_type`, `source_uri`, `source_version`, `locator`, `content_hash`, `excerpt_artifact_id`, `classification`, `fetched_at`, `created_at`。

### 11.7 `app.claim_evidence`

Composite key `(claim_id, evidence_id)`、`relation`は`supports`, `contradicts`, `context_only`。

### 11.8 `app.verifications`

`id`, `verification_batch_id`, `claim_id`, `method`, `status`, `observed`, `artifact_id`, `verified_at`, `verifier_version`。`claim_id`をUniqueとし、Batch/Claim Scopeを一致させる。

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
| `embedding` | blob | Little-endian float vector encoded by the versioned Embedding codec |
| `embedding_hash` | text | Codec/dimension/value integrity hash |
| `created_at` | text | UTC created time |

SQLiteはVector型を正本Contractに含めない。MVPはProject、分類、Active document、Embedding profileでSQL事前Filterした候補に対し、RAG Adapterが上限付き完全Cosine検索を行う。Dimension/Profile混在Queryを禁止し、候補上限超過は黙って切り捨てず`rag_index_required`として明示する。

大規模Corpus向けVector Indexは交換可能な派生Adapterとし、`rag_embeddings`のID、Profile、Dimension、Hashから再構築する。同梱Native extensionを採用する場合はVersion/Hash/SBOMをRelease manifestへ固定し、Extension loadingをApplication同梱Pathだけへ制限する。Index欠損/不整合時はRAGをDegradedにし、SQLite正本を変更せず再構築する。

### 12.5 `rag.embedding_profiles`

`id`, `model_installation_id`, `runtime_provider`, `dimension`, `distance_metric`, `normalization`, `created_at`, `retired_at`。

Embedding Model変更時は既存値を上書きせず、新Profileで再Indexする。

### 12.6 Hybrid search

- `rag_chunks.content`へSQLite FTS5 virtual tableを用意し、Source rowとの同期をMigration/transactionで検証する。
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
| `config` | text | Versioned canonical JSON weights/rules等の非Secret設定 |
| `artifact_id` | varchar(40) null | Learned artifact。MVP deterministicではnull可 |
| `content_hash` | varchar(150) | Config/artifact hash |
| `status` | varchar(20) | `draft`, `approved`, `active`, `shadow`, `retired` |
| `created_at`, `approved_at`, `retired_at` | text null | UTC lifecycle timestamps |

Unique `(policy_key, version)`。`active`/`shadow`切替はVersion Rowを変更せず、後述のDeployment recordで管理する。

### 14.3 `routing.policy_deployments`

`id`, `scope_type`, `scope_id`, `slot`, `policy_version_id`, `activated_at`, `deactivated_at`, `approved_by_ref`, `reason`, `metrics_snapshot_id`。`slot`は`active`または`shadow`。Scope/slotごとにActive期間が重複しないExclude/Transaction検証を行う。

MVP Schema v6はBuilt-in `complexity-routing-v1` Feature Schema、`deterministic-routing-v1` Policy Version、Global `active` DeploymentをidempotentにSeedする。`scope_type='global'`, `scope_id='global'`, `slot='active'`, `deactivated_at is null`はUnique partial indexで1件だけにする。Decision開始時にLocal HostがこのDeployment、Policy status/type、Feature Schema statusを再検査し、0件、複数、非決定論的、非Active/非Approved互換状態では書き込みを行わない。

### 14.4 `routing.decisions`

| Column | Type | Description |
|---|---|---|
| `id` | varchar(40) | Routing Decision ID |
| `run_id` | varchar(40) | Target Run |
| `policy_version_id` | varchar(40) | Actual Policy Version |
| `feature_schema_id` | varchar(40) | Feature Schema Version |
| `feature_snapshot` | text | Redacted/versioned canonical JSON feature values |
| `selected_candidate_id` | varchar(40) null | 選択Candidate。全除外時null |
| `decision_reasons` | text | Versioned canonical JSON reason code/list |
| `decision_kind` | varchar(20) | `active`, `shadow`, `replay` |
| `created_at` | text | UTC decision time |

Active DecisionはRun/Decision stageごとに1つとする。Feature SnapshotにPrompt/画像本文、Secret、内部Reasoningを保存しない。

MVPでは`decision_kind='active'`の`run_id`をUnique partial indexで1件にする。`app_runs.routing_decision_id`と`routing_decisions.run_id`の一致、選択Candidateが同じDecisionに属すること、Run routeとCandidate routeが一致することをLocal Host transactionとConstraint/triggerで検査する。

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

`id`, `aggregate_type`, `aggregate_id`, `event_type`, `event_version`, `payload`, `created_at`, `available_at`, `processed_at`, `failed_at`, `attempt_count`, `last_error`。

`processed_at is null and failed_at is null`のPartial indexを作成する。`processed_at`と`failed_at`は同時に設定しない。ConsumerはMessage ID単位で冪等に処理する。Outbox追加とAggregate更新はLocal Hostの同一Write transactionで確定する。

Local Hostの単一Dispatcherは`available_at`, `created_at`, `id`の昇順でDue Messageを取得する。成功では`attempt_count + 1`, `processed_at=now`, `last_error=null`を短いTransactionで確定する。一時失敗では`attempt_count + 1`, 安全な`last_error`, 1秒または5秒の次回`available_at`を確定する。3回目またはRetry不能の失敗では`attempt_count + 1`, `failed_at=now`, 安全な`last_error`を確定し、`processed_at`はnullのまま残す。配信中にTransactionを保持せず、通知後Commit前のCrashでは同じIDの再配送を許容する。

### 16.2 `ops.work_items`

`id`, `work_type`, `run_id`, `task_id`, `priority`, `state`, `payload`, `available_at`, `lease_owner`, `lease_expires_at`, `attempt_count`, `max_attempts`, timestamps。

Local Host single writerによる取得例:

```sql
update ops_work_items
set state = 'running',
    lease_owner = @lease_owner,
    lease_expires_at = @lease_expires_at,
    updated_at = @now
where id = (
    select id
    from ops_work_items
    where state = 'queued'
      and available_at <= @now
    order by priority desc, available_at, id
    limit 1
)
and state = 'queued'
returning id;
```

`BEGIN IMMEDIATE`の短い取得Transaction内で`running`とLeaseを設定してCommitする。Local Host以外はこのQueryを実行せず、長時間処理中にTransactionを保持しない。Busy timeout超過は競合として記録し、無制限Retryしない。

実際の取得候補は`queued`だけでなく`lease_expires_at <= now`の`running`も含め、`available_at <= now`、`attempt_count < max_attempts`、関連Runが`accepted`, `routing`, `simple_execution`, `planning`, `executing`のいずれかであることを同一Transaction内で検査する。`simple_execution/planning`はDecision commit後、`executing`はPlan commit後のResponse断または後続未実装境界から同じ内容をReplayするために再取得可能とする。取得ごとに`attempt_count`を1増やす。未失効Leaseは同じOwnerを含めて再取得せず、更新Portだけを使用する。更新は`state='running'`, Owner一致, `lease_expires_at > now`を条件とし、新期限で現在期限を短縮しない。条件不一致は0 row updateを成功扱いせず`WORK_LEASE_LOST`へ変換する。

Task outcome成功Commitでは現在の`run.execute.v1`を`completed`かつLeaseなしにし、同じTransactionで一意な`run.review.v1`を`queued`として追加する。Task outcome失敗Commitでは現在workを`failed`かつLeaseなしにし、後続workを作らない。Terminal workは通常取得対象に戻さず、`app_run_task_outcomes`の保存済みResponseだけがOutcome API再送を処理する。

Workerの`accepted -> routing`要求は有効Leaseを再検査した同じ短いWrite transaction内で、`app_runs`のVersion付き更新、`app_run_events`への次Sequence追記、`ops_outbox_messages`追記をCommitする。取得TransactionとRun遷移Transactionの間でProcessが停止した場合、Runは`accepted`のまま残り、Lease失効後に同じwork itemを再取得できる。Run遷移Commit後の同一要求再送または失効後再取得では、既存`routing`を認識してEvent/Outboxを重複作成しない。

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
| `details` | text | Redacted/versioned canonical JSON details |
| `created_at` | text | UTC timestamp |

通常Application portにUpdate/Delete操作を公開しない。SQLite fileへの直接AccessはCurrent-user ACLで制限し、Audit改変検出用のSequence/Hash chainを保存する。Retentionによる削除はMaintenance modeの専用処理でBackup/対象範囲/結果を記録して行う。

### 16.5 `ops.idempotency_records`

| Column | Type | Description |
|---|---|---|
| `endpoint`, `project_scope`, `idempotency_key` | text | Current-user DB内の一意Request scope。Composite primary key |
| `request_hash` | text | Body、Path scope、Concurrency headerを含むCanonical request hash |
| `state` | text | `in_progress`, `completed` |
| `response_status_code`, `response_json` | integer/text null | Completed時に再生するVersion付きResponse |
| `correlation_id` | text | 初回Requestから再生まで保持する相関ID |
| `created_at`, `updated_at`, `expires_at` | text | UTC lifecycle/Retention |

- Local Hostの同一SQLite Writer instanceだけがReservation、Business write、Completionを順序付ける。
- 同一Key/同一Hashの`completed`は保存済みResponseを返し、異なるHashはConflictとする。
- Process中断等で`in_progress`が残った場合は自動再実行せず、`IDEMPOTENCY_IN_PROGRESS`としてReconciliationを要求する。これにより確定状態不明のWriteを重複させない。
- Domain/Validation/Precondition failureでBusiness writeがRollback済みと確認できる場合だけReservationを解放する。
- 期限切れRowの削除はMaintenance処理で行い、実行中またはReconciliation対象を削除しない。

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
- Worker Lease配下のRouting Decisionでは、純粋なFeature/Policy計算をTransaction外で行い、Commit時にLease ownership/expiry、work item/Run、`routing`、expected version、Global active Deploymentを再検査する。Decisionと全Candidateを追加し、Runを`simple_execution`または`planning`へversion incrementして、`routing.decision.recorded.v1`、`run.route.selected.v1`と対応OutboxをSequence順に同一Transactionで確定する。
- Worker Lease配下のPlan commitでは、Schema/DAG/上限/Capability/Safety検証とCanonical hash計算をTransaction外で行い、Commit時にLease ownership/expiry、work item/Run、`planning`、expected version、既存Plan不在を再検査する。Plan、全Task/Dependency、Run `executing` version、Canonical Topological orderの`task.created.v1`、最後の`run.phase.changed.v1`と全対応Outboxを同一Transactionで確定する。
- Commit済みPlan replayはRunが`executing`、expected versionが現在または直前、Canonical hashと永続Plan内容が一致する場合だけ許可する。異なるHash、取消、Lease喪失、競合は既存Planを変更せず、部分Task/Eventを残さない。
- Decision commit済みの同一再送はRun/Decision参照とversionを照合してSnapshot replayし、Decision/Candidate/Event/Outboxを重複追加しない。Lease喪失、取消、Policy不在/重複、候補なし、Constraint失敗は部分Commitまたは偽成功にしない。
- Model/Tool実行後のOutcomeは別Transactionで冪等Upsertし、DecisionがないOutcomeを作らない。
- Policy Promotion/Rollbackは新Deployment Rowの追加と旧Deploymentの終了を1 Transactionで行い、同一ScopeのActive slotを二重化しない。

### 17.5 Local API idempotency

1. Hostは認証、Host/Origin、Schema、`Idempotency-Key`、`If-Match`を検査する。
2. Key ScopeとRequest hashを`ops_idempotency_records`へ`in_progress`として短いWrite transactionでReservationする。
3. Existing `completed`/same hashは保存済みResponseを再生し、different hashは409、`in_progress`はretryable 409としてBusiness writeを開始しない。
4. New ReservationだけがApplication Use Caseを実行し、AggregateのVersion検査とWrite transactionを完了する。
5. Success Responseを`completed`として保存する。Completion前にProcessが失われた場合は`in_progress`を保持し、自動重複実行せずRecovery/Reconciliationへ送る。
6. Side effect前またはTransaction rollback済みと分類できるValidation/Not Found/Precondition/Concurrency/DB failureだけはReservationを解放して修正済みRequestの再試行を許可する。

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

### 19.1 File and writer boundary

| Boundary | Permission |
|---|---|
| Local Host persistence service | Application CRUD、Queue lease、Audit append |
| Migration service | Startup/Maintenance mode中のSchema Migrationのみ |
| Diagnostics service | AllowlistされたRead modelと`quick_check`のみ |
| Backup service | SQLite Online Backup APIによるSnapshot作成のみ |

- DB/WAL/SHM/Backup fileはCurrent-user ACLで保護し、Package install directoryや同期Folderへ置かない。
- DB connection string/pathをDesktop、CLI、Worker、Tool、Log、public errorへ渡さない。
- 任意Extension loadingを無効にし、採用時も署名/Hash検証済みApplication同梱Pathだけを明示的にLoadする。
- Tool SQLをApplication SQLite fileへ接続させない。
- SQLiteにRLSはないため、全RepositoryでProject scopeを必須Parameterとし、Cross-project IDをIntegration Testで拒否する。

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

- SQLite Online Backup APIで作成した一貫Snapshot file
- Artifact manifestと対象Artifact
- Application/Schema version manifest
- Config（Secret本体を除く）
- Model installation manifest（Model file自体は既定で除外し再Download可能）
- RAG source manifest
- Routing Policy/Feature Schema/Deployment manifest

### 21.2 Consistency

DB backup開始時点のArtifact manifestを作成し、manifest参照ArtifactをBackupする。Model/Artifact Download中のTemporary fileは除外する。

### 21.3 Restore validation

- SQLite library/Data Provider/Schema/Vector Adapter互換性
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
- Embedding profile追加は正本Backfillと派生Index作成/検証完了まで検索対象にしない。
- Migration失敗時はApplicationをSafe modeで起動し、書き込みを禁止する。
- Down migrationだけに依存せず、Backup restoreを正式Rollback手段とする。

## 23. Performance and maintenance indexes

最低限、次を監視する。

- Nonterminal run/task/work itemのQuery plan
- `run_events`と`audit.events`の増加量
- SQLite DB/WAL size、page count、freelist、lock/busy発生、checkpoint時間
- Vector Index size、検索Latency、Recall evaluation、SQLite正本とのHash不整合
- DB/Artifact/Model DirectoryのDisk使用量
- Outbox backlog、Lease expiration数
- Routing Decision/Outcome未結合数、Policy別件数、Training Event増加量
- Image Artifact容量とValidation failure率

Indexは実Queryと`EXPLAIN QUERY PLAN`結果に基づいて変更する。全JSON text columnへ無差別Indexを作成せず、頻出Fieldは正規化Columnまたは生成Columnとして定義する。

## 24. Data access implementation rules

- SQLite connection/transactionはUnit of Work単位で短命にし、WriteはLocal Host single-writer queueで直列化する。
- UI/Worker/Tool processからSQLite connectionを使用しない。
- CancellationTokenをDB操作へ伝播する。
- N+1 Queryを避け、Run detailはRead model/projectionを使用する。
- Raw SQLはRepository内に閉じ、Parameter bindingを必須とする。
- JSON payloadはC# type、Schema version、canonical serializationを持ち、`json_valid`を検査する。
- Routing JSONはFeature/Metric Schema VersionとC# typeを必須とし、任意Keyを学習入力へ直接流さない。
- DateTimeはUTC `DateTimeOffset`を基本とする。
- DB EntityをそのままAPI DTOとして返さない。

## 25. Validation checklist

- Primary/Foreign/Unique/Check constraintsがMigrationに存在する
- Project Scopeを外したRepository methodがない
- Nonterminal Run recovery queryにIndexが使用される
- 通常Application portからAudit update/deleteを実行できず、Hash chain改変が検出される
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
- SQLiteを別途InstallせずFirst runでDB/Schemaを作成できる
- Write競合、Busy timeout、Disk full、Migration失敗、Process中断で部分Commitや偽成功がない
- Online Backup SnapshotとArtifact manifestをRestoreし、`integrity_check`、Schema、Queue、Event sequenceが一致する

## 26. Related documents

- [Requirements specification](requirements-specification.md)
- [Basic design](basic-design.md)
- [Detailed design](detailed-design.md)
- [API and external integration](api-and-external-integration-specification.md)
- [Operations and maintenance](operations-and-maintenance-guide.md)

Judge 判定は `app_judge_results` に Run ごとに1件保存する。採用時は元の依頼を親とする assistant メッセージ、Chat 版、判定、Run と work の終端、Event と Outbox を同一トランザクションで保存する。

FR-CHT-019では公開回答と同じチャット、ブランチ、親発言、公開時刻に対応する完了Runから、`app_answer_candidates.source_attempt_id` で生成試行の使用量・開始終了時刻・停止理由を読む。Judge使用時は公開メッセージIDも照合する。移行022で `app_message_generation_sources` を追加する。複製した回答の message_id（主キー）と元の公開回答の source_message_id はいずれも app_messages への外部キー。分岐・1件除外はHostの書込トランザクション内で元Chatの版、所有先、有効状態、非終端Run不在を再確認し、新しい会話または分岐・発言と同時に対応を保存する。元の発言と実行記録は更新しない。参照は同じProjectの同一本文・分類のAI回答に限り、編集した回答には付けない。

移行時は旧版の削除元ブランチまたは完了した分岐操作の記録からたどれる範囲に限り、作成時刻・本文・分類が完全一致する元回答を一意に確認できた場合だけ対応を補う。記録が失われた場合や候補が複数ある場合は補わない。


### 保存済みモデルとチャット管理（AO-LIBRARY-CHAT-009）

チャットの名称変更は既存のapp_chats.titleを更新する。削除は同一トランザクションでstatusをarchivedへ変更し、chat_folder_idを解除する。両操作でversionを照合・更新し、既存のRunや証跡を保持する。

### チャットフォルダーの整理

マイグレーション014で app_chat_folders に同一プロジェクトの親を指す nullable な parent_folder_id を追加する。既存行は最上位になる。名称の一意性はプロジェクトと親単位。子フォルダーまたはチャットを含むフォルダーは削除できない。チャットの所属と版の一括更新は一つの書き込みトランザクションで確定する。

### 通常チャットの保存先

015 で app_standalone_scope の唯一の行が通常チャットの内部 app_projects 行を参照する。初期化と同じトランザクションで作成し、既存行は再分類しない。app_chats.project_id と Run の外部キーは維持し、未分類は chat_folder_id が null。Desktop のプロジェクト機能削除に伴うデータ移行や削除は行わない。旧行の ID、所属、版、フォルダー階層を維持する。

## ローカル RAG（ao-rag-036）

Migration 021。rag_sources は所属、自己専用の範囲、internal 分類、相対名、版、削除状態を管理する。rag_documents は版と SHA-256、rag_chunks は原文、位置、見出し、ハッシュ、rag_embeddings はプロファイル別の正規化済み float32 LE とハッシュを保持する。rag_embedding_profiles は変更不可。rag_fts は再構築可能。検索候補 ID と取得時刻は Run 設定、実際の引用は rag_citations に公開と同一トランザクションで記録。初版の制約は [ADR-006](adr/adr-006-local-rag.md) を参照。

## PDF・Office 文書の登録（ao-rag-documents-037）

Migration 021 の項目を引き続き使う。PDF と Office では rag_documents.content_hash に入力バイト列の SHA-256、rag_chunks.content_hash に抽出区間の UTF-8 本文の SHA-256 を保持する。rag_chunks.locator と rag_citations.locator は形式別の位置を含む。バイナリ原本の列や新規テーブルは追加しない。

## 画像 PDF の文字認識（ao-rag-ocr-038）

Migration 021 を維持する。OCR の結果は既存の区間本文として保存し、検索・引用の locator に OCR を明記する。PDF 原本と区間の SHA-256 は従来どおり別々に計算する。ページ画像、追加の一時ファイル、OCR 専用テーブルは作らない。

## 画像ファイルの文字認識（ao-rag-images-039）

画像は既存の資料として Migration 021 に保存する。原本の SHA-256、認識本文とその区間ハッシュ、画像の OCR と分かる位置を保持する。画像データや EXIF の保存、添付用 Artifact の生成、スキーマ変更は行わない。

## 写真・図の AI 解析（ao-rag-vision-040）

Migration 021 を維持。現在版の rag_sources.source_type は通常 file、画像説明付きは file:vision: に続けて検証済みモデルのインストール ID を記録する。原本ハッシュ・埋め込みプロファイル・画像解析モデルの組で重複判定し、モデル変更または OCR のみに戻す再登録も版更新する。説明区間の locator は「画像（AI解析・未確認）」で始まり、登録モデルを識別する。原本画像は保存しない。説明の引用は context_only / unknown とする。

## 文書内の写真・図の AI 解析（ao-rag-document-vision-041）

Migration 021 と 040 の file:vision: 記録を文書でも使用する。本文・OCR の位置は維持する。説明の locator は「画像（AI解析・未確認）」から始まり、モデル ID の先頭、ページ・段落・シート（行があれば開始行）・スライド、文書内の図番号を記録する。選択モデルは解析対象がなかった文書でも登録条件として保持する。画像バイトや中間描画を DB に保存しない。

## 日本語検索と文の区切り（048）
スキーマ変更はない。新しい境界で分割した本文・位置・ハッシュは rag_chunks に、ローカルで正規化したベクトルは rag_embeddings に従来と同じ単位で保存する。Qwen3-Embedding-0.6B は last と導入IDに対応したプロファイルに1024次元で登録する。旧版の資料や別モデルの索引を一括変換しない。

## 大容量の資料登録と検索（058）
移行 023 で rag_pending_vectors を追加する。Project、相対名、プロファイル、本文 SHA-256 ごとに次元、正規化済み f32le、照合ハッシュ、作成時刻を保持する。原本、絶対パス、抽出本文はここに保存しない。検索・公開経路から分離し、確定または登録解除で当該資料の一時記録を削除する。中断分は7日経過後の登録時に整理する。確定時に現行版の検査と本文・FTS・ベクトルの切替を同一取引で行う。既存の資料と検索プロファイルはそのまま使用する。

## 検索時の読み込みと待ち時間（062）

64ビット環境の検索では専用の接続で SQLite の mmap_size を最大1 GiB に設定し、読取後に接続を閉じる。仮想アドレス空間の上限で、全容量の物理メモリを予約しない。SQLite がマッピングを使用できない場合や上限外のページは通常の読み込みを使う。WAL、同期、外部キー、整合性検査はそのまま保つ。書込接続と永続設定、スキーマ、保存値は変更しない。

## ローカルモデル作成（063）

Migration 024（user_version 24）で model_training_jobs を追加。単一ユーザーのモデルライブラリ単位。状態遷移は旧状態を条件に短いトランザクションで更新し、途中状態は次回起動時に照合する。大きな教師データや重みはDB外に保存する。
詳細と受入条件は[モデル作成仕様](fine-tuning.md)に従う。

## Web検索の記録（FR-WEB-001）

Host が app_role_model_settings.models_json の webSearch を既存の版管理下で保存する。単独ではモデル割り当てを変えない。検索成功時のみ app_config_snapshots.config_json の任意の web に、検索方式、質問のハッシュ、経過時間、UTC取得時刻、出典URL・タイトル・本文抜粋とそのハッシュを Run 作成と同一トランザクションで保存する。検索方式には実際に採用した web.duckduckgo.v1、web.firecrawl.fallback.v1 または web.exa.fallback.v1 を保存する。切替前の失敗で別の Run を作らない。旧方式の出典と保存済みの検索設定を維持する。会話読込時は FR-CHT-019 と同じ生成元の照合を通った回答について、該当する Run の config_snapshot_id から web.provider を参照する。分岐や削除で残った未編集の回答も同様。資格情報や生の応答は含めない。公開本文に参照元を残し、ローカル資料の rag_citations とは分離する。既存行の変換・DDL変更は不要。
