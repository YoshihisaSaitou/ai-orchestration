# AI Orchestration API and External Integration Specification

## 1. Document information

| Item | Value |
|---|---|
| Document | API and external integration specification |
| Application API | C# ASP.NET Core Local Host API |
| Clients | WinUI 3 Desktop, C# CLI |
| Model connectivity | Local runtime adapters, Loopback only |
| Status | MVP baseline |

## 2. Purpose

本書は、WinUI 3 GUI/CLIが使用するLocal API、Event streaming、Application-managed SQLite persistence、Hugging Face Model Catalog、VLM/Reasoning対応Local Runtime、Routing Policy、MCP、Tool、RAG、GitHub、Web、外部PostgreSQL Tool等との連携契約を定義する。

## 3. Integration principles

1. GUIとCLIは同じLocal Host APIを使用する。
2. Local Host APIとModel Runtime APIはLoopback以外へ公開しない。
3. Domain層は外部Protocol/SDKへ依存せずPort/Adapterで接続する。
4. 外部ContentはUntrusted dataとして扱う。
5. Tool入力/出力をVersion付きSchemaで検証する。
6. 外部WriteにはIdempotency、Approval、Auditを適用する。
7. Streaming、Retry、Cancel、Timeoutを境界ごとに標準化する。
8. Provider固有Errorを共通Errorへ変換する。
9. SecretをRequest/Response/Logへ露出しない。
10. API互換性をContract Testで固定する。
11. 画像、Hugging Face Metadata/URL、Routing学習EventをUntrusted inputとして検証する。
12. Providerの内部Reasoning/Thinking contentをPublic API、Event、Logへ出さない。

## 4. Local Host API

### 4.1 Base endpoint

```text
http://127.0.0.1:{dynamic-port}/api/v1
```

- Local Hostは`127.0.0.1`または`::1`にのみBindする。
- `0.0.0.0`、LAN IP、Public interfaceの設定を拒否する。
- Portは起動時に選択し、Current userだけが読めるEndpoint fileへ保存する。
- Endpoint fileは`base_url`, `process_id`, `started_at`, `token_ref`, `api_version`を持つ。
- ClientはProcess IDとHealthを検証してから使用する。

### 4.2 Authentication

- Desktop起動時にLocal Hostが256-bit以上のRandom session tokenを生成する。
- Tokenは短期かつProcess lifecycleに限定する。
- Request headerは`Authorization: Bearer <session-token>`を使用する。
- TokenをCommand line argument、URL、Logへ出さない。
- CLIはCurrent user ACLで保護されたToken referenceを取得する。
- State-changing endpointではHost/Origin、CSRF相当のLocal browser abuse対策を行う。

### 4.3 Common headers

| Header | Direction | Required | Purpose |
|---|---|---:|---|
| `Authorization` | Request | Yes | Local session token |
| `X-Correlation-Id` | Both | Recommended | Trace correlation |
| `Idempotency-Key` | Request | Required for selected POST | Duplicate protection |
| `If-Match` | Request | Update | Optimistic version/ETag |
| `X-Api-Version` | Response | Yes | Contract version |
| `Retry-After` | Response | Conditional | 429/503 retry delay |

### 4.4 Date, ID, paging

- Date/timeはUTC ISO 8601（例`2026-08-21T10:00:00Z`）。
- IDはprefix付きUUIDv7 string。
- List APIは`limit`（default 50, max 200）とopaque `cursor`を使用する。
- SortはEndpointで許可されたfieldだけを指定できる。
- Search queryは長さと文字種を検証する。

### 4.5 Common error

```json
{
  "error": {
    "code": "MODEL_INSUFFICIENT_MEMORY",
    "message": "The selected model cannot be loaded safely.",
    "retryable": false,
    "correlation_id": "cor_019...",
    "details": {
      "required_vram_bytes": 12884901888,
      "available_vram_bytes": 8589934592,
      "suggested_actions": ["select_smaller_quantization", "reduce_context"]
    }
  }
}
```

Public errorにStack trace、Credential、Prompt本文、Environment variableを含めない。

### 4.6 Log and application settings endpoints

| Method | Path | Purpose |
|---|---|---|
| GET | `/logs` | Redaction済みLogをLevel/Time/Correlation IDで検索 |
| GET | `/logs/events` | Redaction済みLogをSSEで追跡 |
| GET/PUT | `/settings/startup` | OSログイン時自動起動のOS状態取得/変更 |

`/logs`はCurrent userのApplication Logだけを返す。Prompt/System Prompt本文、画像Bytes、Secret、Hugging Face Token/署名URL、内部ReasoningはResponse Schemaに含めない。`PUT /settings/startup`は`enabled`のみを受け付け、Windowsが拒否/無効化した状態を`disabled_by_user`, `disabled_by_policy`, `unavailable`として返す。

Log query/followのVersion 1契約は次のとおりとする。

| Parameter | Endpoint | Rule |
|---|---|---|
| `level` | 両方 | `trace`, `debug`, `information`, `warning`, `error`, `critical`。指定Level以上を返し、既定は`information` |
| `since` | 両方 | UTC ISO 8601。省略時は保持中Recordを対象とする |
| `correlation_id` | 両方 | 完全一致、1-100文字の英数字、`-`, `_` |
| `component` | 両方 | 完全一致、1-100文字の英数字、`.`、`-`, `_` |
| `after_sequence` | 両方 | 0以上。既読Sequence以下を返さず、SSE再接続Cursorにも使用する |
| `limit` | `/logs` | 既定100、最大200 |

`GET /logs`はSequence昇順の`items`と、最後に返した`next_sequence`を返す。各Recordは`sequence`, `timestamp`, `level`, `component`, `event_id`, `correlation_id`, `run_id`, `task_id`, `tool_call_id`, `routing_decision_id`, `policy_version`, `message`, `error_code`, `duration_ms`を持つ。値がないIDは`null`とする。

`GET /logs/events`は`id=<sequence>`, `event=application.log.v1`のSSEを返す。Clientは最後に適用したSequenceで再接続し、重複を無視する。HeartbeatはData Recordではない。QueryとFollowはいずれも、構造化Log StoreでRedaction済みとなったRecordだけを返し、Log file Pathや未加工行を公開しない。

### 4.7 HTTP status mapping

| Status | Meaning |
|---:|---|
| 200/201/202 | Success/created/accepted asynchronous work |
| 204 | Successful no-content action |
| 400 | Request/Schema validation error |
| 401 | Invalid/expired local session |
| 403 | Permission/Policy denied |
| 404 | Resource not found within scope |
| 409 | State/concurrency/idempotency conflict |
| 412 | ETag/version mismatch |
| 422 | Semantically invalid request |
| 423 | Resource locked/loaded/in use |
| 429 | Rate/Concurrency/Resource queue limit |
| 500 | Unexpected internal error |
| 502 | Provider/Tool invalid response |
| 503 | Local dependency unavailable |
| 504 | Model/Tool timeout |

## 5. Project API

### 5.1 Endpoints

| Method | Path | Purpose |
|---|---|---|
| POST | `/projects` | Project作成 |
| GET | `/projects` | Search/List |
| GET | `/projects/{project_id}` | Detail |
| PATCH | `/projects/{project_id}` | Name/Pin/Archive/Restore |
| POST | `/projects/{project_id}/folders` | Folder登録 |
| PATCH | `/projects/{project_id}/folders/{folder_id}` | Primary/Kind更新 |
| DELETE | `/projects/{project_id}/folders/{folder_id}` | Registration解除 |
| GET | `/projects/{project_id}/instructions` | 解決済みInstruction |
| POST | `/projects/{project_id}/config/validate` | TOML検証 |
| GET/PUT | `/projects/{project_id}/config` | Config取得/更新 |
| GET | `/projects/{project_id}/git/status` | Repository status |
| GET | `/projects/{project_id}/git/diff` | Diff |

### 5.2 Create project

```http
POST /api/v1/projects
Idempotency-Key: 2fa6...
Content-Type: application/json
```

```json
{
  "name": "Sample Project",
  "description": "Local application project",
  "folders": [
    {
      "path": "C:\\work\\sample",
      "display_name": "sample",
      "kind": "repository",
      "is_primary": true
    }
  ]
}
```

HostはAbsolute path化、Junction/Symlink解決、重複、存在、Accessを検証する。ResponseはRaw resolved pathを不要に公開せず、UI表示用PathとIDを返す。

### 5.3 Update concurrency

Project/Folder/Chat/Assignment更新はResponseの`ETag: "<version>"`を保存し、`If-Match`で更新する。Mismatchは412を返し、Clientが再読込する。

## 6. Chat and run API

### 6.1 Endpoints

| Method | Path | Purpose |
|---|---|---|
| POST | `/projects/{project_id}/chats` | Chat作成 |
| GET | `/projects/{project_id}/chats` | Search/List |
| GET/POST | `/projects/{project_id}/chat-folders` | Chat Folder一覧/作成 |
| GET | `/chats?cursor={cursor}` | 認証済みLocal Host利用者のactive Project・Chat概要（id、title、projectName、folderName）。ID降順で50件ずつ、itemsとnextCursor（最終ページはnull）。cursorは発行した形式（小文字のcht_付きUUIDv7をBase64化）に限定し、不正なら400。本文を含まない |
| PATCH/DELETE | `/chat-folders/{folder_id}` | Rename/Sort、空Folder削除 |
| GET | `/chats/{chat_id}` | Chat detail |
| GET | `/chats/{chat_id}/current-run` | 会話を開く際のRun状態。非終端を優先し、作成日時・ID降順の先頭を返す。runId・state・lastSequenceは同じ読み取り時点。Runなしは200でnull・null・0、存在しないChatは404 |
| PATCH | `/chats/{chat_id}` | Rename/Pin/Archive |
| GET/POST | `/chats/{chat_id}/system-prompts` | Version一覧/新Version追加 |
| POST | `/chats/{chat_id}/forks` | Fork |
| POST | `/chats/{chat_id}/message-removals` | 現在の会話から1件を除外（FR-CHT-019） |
| POST | `/chats/{chat_id}/messages` | User message + Run start |
| POST | `/messages/{message_id}/edits` | 発言編集BranchとRun作成 |
| POST | `/messages/{message_id}/regenerations` | 指定地点から再生成Branch/Run作成 |
| POST | `/projects/{project_id}/image-attachments` | JPEG/PNG/WebP検証と一時Artifact作成 |
| GET | `/runs/{run_id}` | Run snapshot |
| GET | `/runs/{run_id}/events` | SSE events |
| POST | `/runs/{run_id}/cancel` | Cancel |
| POST | `/runs/{run_id}/resume` | Resume paused run |
| GET | `/runs/{run_id}/trace` | Authorized trace |
| GET | `/runs/{run_id}/artifacts` | Public/authorized artifacts |
| POST | `/worker/work-items/acquire` | Orchestrator Workerが実行可能なRun workをLease付きで1件取得 |
| POST | `/worker/work-items/{work_item_id}/lease` | 現在Ownerが未失効Leaseを更新 |
| POST | `/worker/work-items/{work_item_id}/routing` | Lease所有者がRunを`accepted`から`routing`へ永続遷移 |

### 6.2 Start run

```json
{
  "content": "依頼内容",
  "content_format": "markdown",
  "system_prompt_version_id": "spv_019...",
  "reasoning_mode": "model_default",
  "execution_profile": "balanced",
  "role_overrides": {},
  "attachments": ["att_019..."],
  "client_request_id": "client-generated-id"
}
```

`reasoning_mode`は`model_default`, `enabled`, `disabled`の3値だけを受け付ける。選択可能なLocal Model/Runtimeが指定Modeを満たさない場合は422 `MODEL_REASONING_MODE_UNSUPPORTED`、画像入力に対応する検証済みVLMがない場合は422 `MODEL_IMAGE_INPUT_UNAVAILABLE`を返す。画像を黙って破棄したり別形式へ推測変換したりしない。

画像Uploadは`multipart/form-data`で単一Fileを受け、JPEG/PNG/静止WebPだけを許可する。Extension、Content-Type、Magic bytes、Decoder結果、Bytes、Dimensions、Pixel/Frame上限を一致検証し、成功時だけ`attachment_id`, `artifact_id`, `media_type`, `width`, `height`, `size_bytes`, `content_hash`, `expires_at`を返す。

Forkとmessage-removalsは `message_id`、If-Match（元Chat版）、Idempotency-Keyを必須とする。アクティブな会話内のユーザー・AI発言のみを対象とし、対象なし404、実行中409、版不一致412。同じキー・要求の再送は同じ結果を返す。成功時は新規Chat（201）または変更後のChat（200）の `chat_id` と `version` を返す。本文はGETで取得する。会話の各回答には任意の `generation`（`output_tokens`, `elapsed_ms`, `finish_reason`, `web_search_engine`、各値は欠測可）を追加する。分岐・削除で残った回答にも元の `generation` を返す。複製元のIDやRunは公開しない。旧Hostの未提供値は未計測とする。

Edit/Regeneration requestは`target_branch_id`, `expected_message_id`, `system_prompt_version_id`, `reasoning_mode`, `execution_profile`を受ける。Editだけ`replacement_content`を必須とする。Responseは`branch_id`, `message_id`, `run_id`を返し、元Message/Runを更新しない。

再生成のパスと `expected_message_id` は選択した発言のID。応答の `message_id` はRunで使う質問のIDで、回答を選んだ場合は同じ分岐で直前に表示されたユーザー発言を指す。直前がユーザー発言でなければ422 `REGENERATION_QUESTION_MISSING` とし、分岐・Runを保存しない。If-Matchと冪等性キーの扱いは共通規則に従う。

Responseは202:

```json
{
  "message_id": "msg_019...",
  "run_id": "run_019...",
  "state": "accepted",
  "events_url": "/api/v1/runs/run_019.../events"
}
```

### 6.3 SSE

Request:

```http
GET /api/v1/runs/{run_id}/events?after_sequence=123
Accept: text/event-stream
```

Event:

```text
id: 124
event: run.phase.changed.v1
data: {"run_id":"run_019...","phase":"verifying","occurred_at":"2026-08-21T10:00:00Z"}
```

Rules:

- `id`はRun内`sequence`。
- Clientは最後に適用したsequenceを保存する。
- 再接続時に`after_sequence`を指定する。
- 同じsequenceを受信してもUIは重複適用しない。
- Heartbeat commentを15-30秒間隔で送信する。
- Secret、Internal reasoning、unredacted Tool argumentをEventへ含めない。

### 6.4 Event types

| Event | Main payload |
|---|---|
| `run.accepted.v1` | run ID, profile |
| `run.route.selected.v1` | route, public reasons, budget |
| `routing.decision.recorded.v1` | decision ID, policy version, public reason codes |
| `run.phase.changed.v1` | phase |
| `task.created.v1` | task summary, dependencies |
| `task.state.changed.v1` | task, state, attempt |
| `agent.started.v1` | role, model display name |
| `agent.output.delta.v1` | public streaming delta only |
| `tool.state.changed.v1` | tool display name, purpose, state |
| `verification.completed.v1` | counts by status |
| `approval.requested.v1` | approval ID, risk, summary |
| `run.completed.v1` | final message/artifact refs |
| `run.failed.v1` | public error |

SSEの`agent.output.delta.v1`は公開回答Deltaだけを配信する。Provider固有のReasoning/Thinking DeltaはAdapter境界で分離し、Event streamへ転送しない。

### 6.5 Orchestrator Worker queue contract

Worker endpointも4.2のSession Bearer認証、Loopback Host/Origin検査、`X-Correlation-Id`を必須境界として使用する。WorkerはEndpoint fileと保護されたToken referenceから接続し、DB path/connection stringを受け取らない。`worker_id`はProcess lifecycleごとに生成する1-100文字のASCII英数字、`.`、`-`、`_`とし、Token、User名、Machine名を含めない。`lease_duration_seconds`は1以上300以下とする。

取得Request:

```json
{
  "worker_id": "worker_019...",
  "lease_duration_seconds": 30
}
```

取得Responseは200で、対象がなければ`work_item`を`null`とする。対象がある場合は次のVersion 1 payloadを返す。

```json
{
  "work_item": {
    "work_item_id": "wrk_019...",
    "work_type": "run.execute.v1",
    "run_id": "run_019...",
    "payload": {"schema_version": 1, "run_id": "run_019..."},
    "attempt_count": 1,
    "max_attempts": 3,
    "lease_expires_at": "2026-08-26T10:00:30Z",
    "run_state": "accepted",
    "run_version": 0
  }
}
```

Local Hostは`available_at <= now`かつ`attempt_count < max_attempts`で、`queued`またはLease失効済み`running`のOrchestrator workを`priority desc, available_at, id`順に1件だけ選ぶ。対象Runは`accepted`, `routing`, `simple_execution`, `planning`とし、Decision commit後Response前または後続未実装境界で停止した同じwork itemも再取得してDecision replayできる。取得と`state=running`、Owner、期限、`attempt_count + 1`は短いsingle-writer transactionで原子的に確定する。競合Workerは同じ有効Leaseを取得できない。失効後の再取得は同じwork item/Runを返すがattemptを増やす。取消済み/Terminal Runと試行上限到達workは取得対象にしない。

Lease更新Requestは取得Requestと同じ2 fieldを持つ。有効な`running` Leaseの現在Ownerだけが更新でき、新期限は現在期限と`now + lease_duration_seconds`の遅い方とする。失効、Owner不一致、取消、Terminal化、存在しないwork itemは409 `WORK_LEASE_LOST`とし、別Workerが再取得できる状態を上書きしない。

Routing遷移Request:

```json
{
  "worker_id": "worker_019...",
  "run_id": "run_019...",
  "expected_run_version": 0
}
```

有効Lease、work itemとRunの一致、`accepted`、一致するRun versionを同一transactionで再検査し、`routing`、初回`started_at`、`updated_at`、version increment、次Sequenceの`run.phase.changed.v1`、同PayloadのOutboxを原子的に確定してRun snapshotを返す。Event payloadの`phase`は`routing`とする。Transaction commit前に失敗した場合はRun/Event/OutboxをすべてRollbackする。すでに同じLease/work itemで`routing`遷移がCommit済みの同一再送は現在Snapshotを返し、Event/Outboxを重複追加しない。Lease喪失は409 `WORK_LEASE_LOST`、version/state競合は409 `RUN_TRANSITION_CONFLICT`とする。

Routing Decision実行Requestは`POST /api/v1/worker/work-items/{work_item_id}/routing/decision`へ次を送る。

```json
{
  "worker_id": "worker_019...",
  "run_id": "run_019...",
  "expected_run_version": 1
}
```

WorkerはFeature、Candidate、Score、Policy Versionを指定しない。Local Hostは有効Lease、work item/Run、`routing`、expected versionを再検査し、Global active deterministic PolicyとFeature Schemaを解決する。Built-in v1 Extractorで未観測の6 Complexity featureは安全側最大値として`observed=false`とともに記録し、現在は保守的に`complex`を選ぶ。Responseは`decision_id`, `policy_version`, `feature_schema_version`, `selected_candidate_key`, `route`, `reason_codes`, `run_state`, `run_version`を返す。`complex/standard`の`run_state`は`planning`、`simple`は`simple_execution`である。

CommitではDecision、全abstract route Candidate、RunのDecision/route/state/version、`routing.decision.recorded.v1`、`run.route.selected.v1`、両Outboxを原子的に保存する。公開EventはDecision ID、Policy/Feature Schema Version、Route、公開Reason code、Run stateだけを含み、Feature値、Prompt/画像本文、内部Reasoningを含めない。同じLease/work itemのCommit済み再送は現在Responseを返し重複行を作らない。Lease喪失は409 `WORK_LEASE_LOST`、state/version/Decision不一致は409 `RUN_TRANSITION_CONFLICT`、active Policy不在/重複/非対応は409 `ROUTING_POLICY_UNAVAILABLE`、候補なしは409 `ROUTING_NO_ELIGIBLE_CANDIDATE`とする。Model、Tool、Plannerの起動、work item完了、Outcome保存はこのSliceでは実行しない。

Planner Contextは`POST /api/v1/worker/work-items/{work_item_id}/planner/context`へ`worker_id`, `run_id`, `expected_run_version`, `context_schema_version=planner-context-v1`を送る。Local Hostは有効な`run.execute.v1` Lease、Run=`planning`、version、request Message scopeを再検査し、保護Responseとして`run_id`, `run_version`, `request_text`, `reasoning_mode`を返す。Context取得はread-onlyで、本文をEvent、Outbox、通常Log、診断Bundleへ複製しない。Lease喪失は409 `WORK_LEASE_LOST`、state/version/scope不一致は409 `PLANNER_CONTEXT_CONFLICT`とする。

Production Workerは明示設定済みApplication所有Local Runtimeへ`planner-task-plan-v1`固定Promptを送り、最大65536文字のJSON Objectだけを受理する。初回のJSON/Plan構造不正に限り同一Deadline内で最大1回修復し、Runtime Errorは修復対象にしない。検証済み結果だけを次のPlan commit Endpointへ送り、Local Hostの`task-plan-v1`検証をAuthorityとする。

Plan commit Requestは`POST /api/v1/worker/work-items/{work_item_id}/plan`へ次を送る。

```json
{
  "worker_id": "worker_019...",
  "run_id": "run_019...",
  "expected_run_version": 2,
  "plan_schema_version": "task-plan-v1",
  "tasks": [
    {
      "task_key": "draft",
      "type": "general",
      "title": "Draft an answer",
      "objective": "Create the first answer candidate",
      "dependencies": [],
      "required_capabilities": [],
      "acceptance_criteria": ["A bounded candidate is produced"],
      "risk_level": "low",
      "max_attempts": 2
    }
  ]
}
```

このEndpointはProvider非依存のPlan検証・保存境界であり、Planner RuntimeやModel/Toolを起動しない。Taskは1..12件、依存は0..11件、Capabilityは0..16件、Acceptance Criteriaは1..16件、依存深度は最大5で、Task key/依存/DAG/文字列長/List要素長と重複/Risk/Attempt上限をHostが検証する。Capability RegistryとApproval Policyが未実装の間、非空`required_capabilities`または`high/critical` Taskは安全側へ書換えず拒否する。入力順に依存しないCanonical content hashを計算し、Local HostがPlan/Task IDを割り当てる。

Responseは`plan_id`, `plan_schema_version`, `content_hash`, `run_state=executing`, `run_version`と、Canonical Topological orderの`task_id`, `task_key`, `state`, `dependencies`を返す。CommitではPlan、全Task/Dependency、Run state/version、Taskごとの`task.created.v1`、最後の`run.phase.changed.v1`、全対応Outboxを原子的に保存する。公開Eventはtitle/objective/acceptance criteria/Capability値やPrompt本文を含めない。

同じLease/work item、同じCanonical hash、現在または直前Run versionの再送は保存済みResponseを返し、Plan/Task/Dependency/Event/Outboxを重複追加しない。Hash違いまたはstate/version不一致は409 `RUN_TRANSITION_CONFLICT`、Lease不一致は409 `WORK_LEASE_LOST`、Schema/DAG/Field不正は422 `PLAN_SCHEMA_INVALID`、Task数/深度超過は422 `PLAN_LIMIT_EXCEEDED`、未対応Capabilityは409 `PLAN_CAPABILITY_UNAVAILABLE`、未実装Safety/Approvalが必要なRiskは409 `PLAN_SAFETY_POLICY_UNAVAILABLE`とする。

Plan commit後Response前または後続未実装境界で停止した同じwork itemを再取得できるよう、Orchestrator work取得対象Runへ`executing`を加える。再取得したWorkerは同一PlanをReplayできるが、異なるPlanを既存Planへ上書きできない。

Planner生成を安全に終端化する場合は`POST /api/v1/worker/work-items/{work_item_id}/plan/failure`へ`worker_id`, `run_id`, `expected_run_version`, `result_schema_version=planner-generation-result-v1`, `error_code`を送る。許可Codeは`PLANNER_INVALID_OUTPUT`, `PLANNER_RUNTIME_FAILED`, `PLANNER_REASONING_MODE_UNSUPPORTED`だけとする。Local Hostは有効Leaseと`planning`を再検査し、Run/work失敗、`run.failed.v1`、Outboxを原子的に保存する。同じRun/work/Codeと現在/直前versionの再送は同じResponseを返し、異なるCodeは409 `PLANNER_RESULT_CONFLICT`とする。Responseは`run_state=failed`, `run_version`, `work_item_state=failed`, `error_code`を持つ。

Task Attempt取得は`POST /api/v1/worker/work-items/{work_item_id}/tasks/acquire`へ`worker_id`, `run_id`, `expected_run_version`を送る。Local Hostは有効Run work Lease、`executing`、Run versionを再検査し、既存running Attemptを同じOwnerへReplayするか、Lease失効後に同じAttemptを新Ownerへ再割当する。running Attemptがなければ`ready` Taskを`plan_position`, Task ID順で1件取得し、Attempt作成、Task=`running`、attempt count/Task version、`task.state.changed.v1`、対応Outboxを原子的にCommitする。対象がなければ200で`task_attempt=null`を返す。

取得ResponseのAttemptは`attempt_id`, `task_id`, `task_key`, `attempt_number`, `task_state=running`, `task_version`, `lease_expires_at`を持つ。`task-generation-result-v1`対応Workerには、同じ認証済み内部Endpointの保護対象Fieldとして`task_type`, `objective`, `acceptance_criteria`, `reasoning_mode`も返す。Objectiveは1..4000文字、Acceptance Criteriaは1..16件かつ各1..500文字である。これらを公開Event、通常Log、診断Bundleへ複製しない。同じrunning AttemptのReplayはAttempt/Event/Outbox/attempt countを増やさない。Lease喪失は409 `WORK_LEASE_LOST`、Run state/version競合は409 `RUN_TRANSITION_CONFLICT`とする。

Terminal結果は`POST /api/v1/worker/work-items/{work_item_id}/task-attempts/{attempt_id}/complete`へ`worker_id`, `run_id`, `task_id`, `expected_run_version`, `expected_task_version`, `result_schema_version=task-result-v1`, `outcome=succeeded|failed`, `result_code`, `error_code`を送る。成功は任意のsafe `result_code`だけ、失敗は必須`error_code`だけを許可する。Codeは1..100文字のASCII英数字、`.`、`-`、`_`であり、本文/Artifact/Model/Tool出力はこのVersionで受け付けない。

成功時はAttempt/Taskを`succeeded`にして全Dependencyが成功済みの`pending` Taskを`ready`へ解放する。失敗時はAttemptを`failed`にし、残AttemptがあればTaskを`ready`、上限到達なら`failed`にする。ResponseはAttempt/Task state/version、attempt number、Canonical completion hash、Canonical順の`newly_ready_task_ids`を返す。完了Task Eventを先に、解放Task Eventを後に追加し、全更新/Event/Outboxを同一TransactionでCommitする。Run/work itemは変更しない。

同じCanonical completion hashと現在/直前Task versionの再送は同じResponseを返し、Task/Attempt/Event/Outbox/Dependency解放を重複しない。Hash違い、scope/state/version不一致は409 `TASK_ATTEMPT_CONFLICT`、Lease喪失は409 `WORK_LEASE_LOST`、Schema/Code不正は422 `TASK_RESULT_SCHEMA_INVALID`とする。Run cancellation後は取得/完了を拒否し、running Attemptとnonterminal Taskは`cancelled`となる。Planner/Agent/Model/Tool実行、Artifact保存、Run phase遷移、work item完了は後続Sliceである。

Text生成成功は同じEndpointへ`result_schema_version=task-generation-result-v1`, `outcome=succeeded`, `result_code=MODEL_GENERATION_COMPLETED`, `runtime_model_id`, `prompt_template_version=worker-task-text-v1`, `public_output`, `finish_reason`, 任意`usage`を送る。Runtime Model IDは1..200文字でControl character禁止、公開出力は1..32768文字かつ空白のみ不可、Finish reasonは1..100文字のASCII英数字/`.`/`-`/`_`、Usageは非負で`total_tokens=input_tokens+output_tokens`とする。失敗は`outcome=failed`, `error_code`, Runtime Model ID, Template Versionだけを送り、公開出力、Usage、Finish reason、result codeを拒否する。

Local Hostは公開出力HashとSchema全体のCanonical completion hashを計算し、Attempt terminal更新と同じSQLite transactionで保存する。Responseは既存Fieldに`public_output_hash`を加えるが本文は返さない。`task-result-v1`の意味とReplay Hashは変更しない。WorkerはModel呼出し中もLease更新し、`WORK_LEASE_LOST`、Run取消、Process shutdownではCaller cancellationだけを行ってTerminal APIを呼ばない。公開出力本文、Task入力、Model IDはEvent/SSE/Logへ含めない。

Post-Task outcomeは`POST /api/v1/worker/work-items/{work_item_id}/run-outcome`へ`worker_id`, `run_id`, `expected_run_version`, `outcome_schema_version=run-task-outcome-v1`を送る。Local Hostは有効Lease、`executing`、version、running Attempt不在を再検査する。全Task成功時は唯一のDAG終端Taskの最新成功`task-generation-result-v1` Attemptだけを回答候補Sourceとし、回答本文を複製せずCandidate ID、source Task/Attempt ID、public output hashを保存する。Runは`criticizing`、現在の`run.execute.v1` workは`completed`、新しい`run.review.v1` workは`queued`となる。Responseは`run_state`, `run_version`, `work_item_state`, `outcome_hash`, 任意の`answer_candidate_id`, `answer_candidate_output_hash`を返す。

Task失敗が1件以上なら残る`pending|ready` Taskを取消し、Run=`failed`, `completion_reason=task_attempts_exhausted`、work=`failed`として、回答候補/Review workを作らない。running/ready Taskまたは失敗のないpending Taskが残る場合は409 `RUN_OUTCOME_NOT_READY`、終端Taskが0/複数なら409 `RUN_ANSWER_CANDIDATE_AMBIGUOUS`、終端Taskに有効な公開生成結果がなければ409 `RUN_ANSWER_CANDIDATE_UNAVAILABLE`とする。成功Eventは`answer.candidate.created.v1`の後に`run.phase.changed.v1`、失敗Eventは取消Taskの`task.state.changed.v1`後に`run.failed.v1`を追加し、それぞれ対応Outboxを同一TransactionでCommitする。公開Payloadに本文、Model ID、Prompt、Reasoningを含めない。同じCanonical outcomeの再送は保存済みResponseを返し、Hash違いは409 `RUN_OUTCOME_CONFLICT`とする。

Review work取得は既存`POST /api/v1/worker/work-items/acquire`の任意`work_types`へ`run.review.v1`を明示する。省略時は互換性のため`run.execute.v1`だけを対象とし、既存Production Workerが未実装Reviewを誤取得しない。`run.review.v1`はRun=`criticizing`のqueuedまたはLease失効running workだけを取得できる。

`POST /api/v1/worker/work-items/{work_item_id}/critic/context`へ`worker_id`, `run_id`, `expected_run_version`, `context_schema_version=critic-context-v1`を送る。有効Review Lease、Run=`criticizing`、Version、Candidate scope/hashを再検査し、保護ResponseとしてCandidate ID/hash/公開本文、元Request本文、Canonical Task順のTask key/objective/acceptance criteria、`revision_count`, `max_revisions`を返す。この本文群は通常Log、Event、Outbox、SSE、診断Bundleへ複製しない。Context取得は永続状態を変更しない。

`POST /api/v1/worker/work-items/{work_item_id}/critic/result`は`worker_id`, `run_id`, `expected_run_version`, `answer_candidate_id`, `answer_candidate_output_hash`, `result_schema_version=critic-result-v1`, `decision`, `findings`を受ける。Findingは1..16件、`finding_key`は一意な1..100文字safe key、`category=requirement|factual|logical|format|safety`, `severity=info|warning|blocking|critical`, `code`は1..100文字safe code、`evidence_gap`はbool、`revision_instruction`はnullまたは1..1000文字とする。`accepted`はblocking/critical Finding禁止、`revision_required`は1件以上のblocking Findingと各blocking FindingのInstructionを必須かつcritical禁止、`rejected`は1件以上の`category=safety,severity=critical`を必須とする。

CommitはCritiqueを保存し、`accepted`ならRun=`verifying`、review work=`completed`、`run.verify.v1`をqueuedとする。`revision_required`かつ`revision_count < max_revisions`ならcountを1増やしRun=`revising`、review work=`completed`、`run.revision.v1`をqueuedとする。予算枯渇ならRun=`failed`, `completion_reason=revision_limit_exhausted`、重大Safety `rejected`ならRun=`failed`, `completion_reason=critic_rejected`とし、いずれもreview workは`completed`、次workは作らない。`critic.review.recorded.v1`を先に、`run.phase.changed.v1`または`run.failed.v1`を後に同一TransactionでEvent/Outboxへ追加し、Finding本文/Instruction/Candidate本文/Model/Prompt/Reasoningを公開Payloadへ含めない。同じCanonical review hashの再送は保存Responseを返し、Hash違いは409 `CRITIC_REVIEW_CONFLICT`、Schema不正は422 `CRITIC_RESULT_SCHEMA_INVALID`、Context不一致は409 `CRITIC_CONTEXT_CONFLICT`、Lease喪失は409 `WORK_LEASE_LOST`とする。Run取消が先にCommitした場合は取消Authorityを維持する。

明示的に有効化されたCritic Workerは、取得対象へ`run.review.v1`を追加し、Contextを固定`critic-review-v1` PromptでLocal Runtimeへ送る。各Messageは32768文字以下、最大64件、初回全Message合計は98304文字以下、出力全体は32768文字以下とする。初回構造不正だけを同一総Deadline内で最大1回修復し、Worker側で既存`critic-result-v1`条件を満たした結果だけを上記Endpointへ送る。Hostによる再検証は省略しない。

Critic生成を安全に終端化する場合は`POST /api/v1/worker/work-items/{work_item_id}/critic/failure`へ`worker_id`, `run_id`, `expected_run_version`, `result_schema_version=critic-generation-result-v1`, `error_code`を送る。許可Codeは`CRITIC_CONTEXT_TOO_LARGE`, `CRITIC_INVALID_OUTPUT`, `CRITIC_RUNTIME_FAILED`だけとする。Local Hostは有効Review Lease、Run=`criticizing`、versionを再検査し、Run/workを`failed`、`completion_reason=critic_context_too_large|critic_invalid_output|critic_runtime_failed`、`run.failed.v1`、対応Outboxとして原子的に保存する。Critique/次workは作らない。同じRun/work/Codeと現在/直前versionの再送は同じResponseを返し、異なるCodeは409 `CRITIC_GENERATION_RESULT_CONFLICT`とする。Responseは`run_state=failed`, `run_version`, `work_item_state=failed`, `error_code`を持つ。保護Context、raw出力、Finding本文、Prompt、ReasoningをEvent、Log、Errorへ含めない。

Verify work取得は既存`POST /api/v1/worker/work-items/acquire`の任意`work_types`へ`run.verify.v1`を明示する。省略時は互換性のため`run.execute.v1`だけを対象とし、Verifier無効のWorkerはVerify workを取得しない。`run.verify.v1`はRun=`verifying`のqueuedまたはLease失効running workだけを取得できる。

`POST /api/v1/worker/work-items/{work_item_id}/verifier/context`へ`worker_id`, `run_id`, `expected_run_version`, `context_schema_version=verification-context-v1`を送る。有効Verify Lease、Run=`verifying`、Version、Candidate ID/hash、source accepted Critic Reviewを再検査し、保護ResponseとしてRun ID/version、Candidate ID/hash/本文、source Review IDを返す。Context取得はread-onlyで、Candidate本文をEvent、Outbox、SSE、通常Log、診断Bundleへ複製しない。

`POST /api/v1/worker/work-items/{work_item_id}/verifier/result`は`worker_id`, `run_id`, `expected_run_version`, `answer_candidate_id`, `answer_candidate_output_hash`, `result_schema_version=verification-result-v1`, `verifier_version=deterministic-verifier-v1`, `claims`を受ける。最初のSliceはClaimを正確に1件とし、`claim_key=candidate`、Candidateと一致する1..32768文字の`claim_text`、`claim_type=arithmetic|json|text`, `method=decimal-arithmetic-v1|json-syntax-v1|unsupported-v1`, `status=verified|contradicted|error|not_run`, nullまたは1..1000文字の`observed`を厳格に検証する。Arithmetic/JSON/unsupportedのField組合せを変更した結果、`unknown`を含む未実装Method、複数Claimは拒否する。

Commitは`app_verification_batches`、Claim、Verificationを保存し、Run=`judging`、verify work=`completed`、`run.judge.v1`をqueuedとする。`verification.completed.v1`を先に、`run.phase.changed.v1`を後にEvent/Outboxへ追加する。公開Verification EventはBatch/Candidate IDとstatus別件数だけを持ち、Candidate/Claim/Observed本文を含めない。同じCanonical verification hashの再送は保存Responseを返し、Hash違いは409 `VERIFICATION_RESULT_CONFLICT`、Context不一致は409 `VERIFICATION_CONTEXT_CONFLICT`、Schema不正は422 `VERIFICATION_RESULT_SCHEMA_INVALID`、Lease喪失は409 `WORK_LEASE_LOST`とする。取消が先にCommitした場合は取消Authorityを維持する。

Verifier-enabled WorkerはContext候補全体を1 Claimとして、完全なDecimal二項演算式またはJSON Object/Array構文だけを決定論的に検査する。その他は`unsupported-v1/not_run`とし、Network、Model、任意Command、SQL、Code、URL、File、RAG、Citationを実行または成功扱いしない。Workerは結果を上記Endpointへ渡し、Hostの再検証と原子的Commitを省略しない。

## 7. Approval API

| Method | Path | Purpose |
|---|---|---|
| GET | `/approvals?status=pending` | Pending list |
| GET | `/approvals/{approval_id}` | Detail |
| POST | `/approvals/{approval_id}/decisions` | Approve/Reject |

Request:

```json
{
  "decision": "approved",
  "scope": {
    "mode": "single_use",
    "resource_ids": ["folder_019..."]
  },
  "reason": "Reviewed file targets and command arguments"
}
```

- PendingからTerminal stateへの遷移は一度だけ。
- Tool開始時にApproval期限とScopeを再検査する。
- Destructive操作は`single_use`だけを許可する。
- Decision endpointは`If-Match`必須。

## 8. Model Center API

### 8.1 Endpoints

| Method | Path | Purpose |
|---|---|---|
| GET | `/model-catalog` | Search/Filter |
| POST | `/model-catalog/resolve` | Hugging Face Repository ID/URLをCanonical itemへ解決 |
| GET | `/model-catalog/{catalog_item_id}` | Detail/Variants |
| POST | `/model-catalog/{catalog_item_id}/compatibility` | Current PC compatibility |
| GET | `/model-installations` | Installed models |
| POST | `/model-installations` | Download/Install start |
| GET | `/model-installations/{installation_id}` | State/progress |
| POST | `/model-installations/{id}/pause` | Pause |
| POST | `/model-installations/{id}/resume` | Resume |
| POST | `/model-installations/{id}/cancel` | Cancel |
| DELETE | `/model-installations/{id}` | Remove |
| POST | `/model-installations/{id}/probe` | Capability probe |
| POST | `/model-installations/{id}/load` | Explicit load |
| POST | `/model-installations/{id}/unload` | Explicit unload |
| GET | `/model-runtime/status` | Runtime/process/resource status |
| GET/PUT | `/projects/{project_id}/model-role-assignments` | Role assignment |

### 8.2 Catalog query

```text
GET /model-catalog?q=qwen&format=gguf&capability=tool_calling&compatibility=recommended,compatible&limit=50
```

Result item:

```json
{
  "id": "cat_019...",
  "catalog_model_id": "publisher/model-name",
  "display_name": "Model Name",
  "publisher": "publisher",
  "family": "family",
  "parameter_count": 7000000000,
  "declared_capabilities": ["text_generation", "image_input", "tool_calling", "reasoning_control"],
  "verified_capabilities": [],
  "license": {
    "id": "license-id",
    "url": "https://source.example/license",
    "acceptance_required": true
  },
  "best_compatibility": "compatible",
  "source": {
    "provider": "huggingface",
    "repository_id": "publisher/model-name",
    "uri": "https://huggingface.co/publisher/model-name"
  }
}
```

Catalog申告とLocal Probe結果を混在させない。

Resolve request:

```json
{
  "source": "publisher/model-name",
  "revision": "main"
}
```

`source`にはCanonical Repository IDまたは`https://huggingface.co/...` URLを指定できる。Responseは`repository_id`, `requested_revision`, `resolved_commit`, `selected_files`, `license`, `gated_status`, `source_uri`を返す。任意Host URL、userinfo、HTTP、Path traversal segment、解決不能Revisionは拒否する。

### 8.3 Install request

```json
{
  "variant_id": "var_019...",
  "install_directory_id": "mdir_019...",
  "license_acceptance": {
    "accepted": true,
    "license_id": "license-id",
    "presented_content_hash": "sha256:..."
  }
}
```

Responseは202でDownload Job IDを返す。Routerが暗黙にこのAPIを呼び出すことは禁止する。

### 8.4 Compatibility response

```json
{
  "status": "limited",
  "reasons": ["cpu_offload_required"],
  "hardware_snapshot": {
    "ram_available_bytes": 34359738368,
    "vram_available_bytes": 8589934592
  },
  "estimated": {
    "disk_bytes": 5368709120,
    "ram_bytes": 12884901888,
    "vram_bytes": 9663676416
  },
  "recommended_settings": {
    "context_tokens": 8192,
    "gpu_offload": "partial",
    "max_concurrency": 1
  }
}
```

### 8.5 Role assignment

FR-AGT-019 のアプリ共通設定は認証済み `GET /api/v1/model-role-assignments` で取得する。応答は `version` と `models`、強いETagを返す。PUTはIf-Matchを必須とし、本文は `{"planner":"default","worker":"default","critic":"default","judge":"default"}` の形式で全項目を送る。値は `default` または保存済み本体の64桁のInstallation ID。任意パスは禁止。保存成功時は新版とETag、形式不正は400、利用不可は409、競合は412。再送時の競合は再取得で解決する。

FR-AGT-022 では応答に `supportsToggle: true` を追加する。応答の `models` とPUT本文に真偽値 `enabled` を追加し、省略時は従来どおりtrueとする。falseでもIDの形式を検証する。既に同じ役割に保存していたIDは無効化時に限りファイルが消失しても保持できる。変更するIDと再有効化時の全指定は利用可能な本体に限る。オフのとき個別の4役の保存値は適用しない。

FR-AGT-032 は失敗詳細に任意の `modelName`（例 `model.gguf`）を追加する。対象はRun取得、current-run、model-history。Workerのタスク生成失敗要求・応答（failed_role必須）、計画・批評の生成失敗要求、批評・最終判定の結果要求に任意の `generation_model` を追加。値は `{"fileName":"model.gguf"}`、名前未取得は `{"fileName":null}`。省略・nullは旧形式。ファイル名は1～255文字で空白のみ・制御文字・パス・不正なファイル名は不可。タスクでは指定時のみ完了ハッシュに含め、既存の再送判定・リース検証は維持する。

FR-AGT-031 では task-generation-result-v1 の失敗完了要求・応答に任意の `failed_role`（worker または当該Runで有効な自作ID）を追加する。成功・旧タスク形式・無効な担当への指定は拒否する。指定時のみ完了ハッシュに含め、同一再送は保存済み応答を返し、異なる担当での再送は競合とする。旧Workerの省略は許可する。

GET /api/v1/runs/{runId}、GET /api/v1/chats/{chatId}/current-run と /model-history の各Runに任意の `failure` を追加する。失敗時の例は `{"role":"user_agent","agentName":"校正","code":"MODEL_TIMEOUT","attemptNumber":1}`。role は planner / worker / user_agent / critic / verifier / judge / unknown。自作以外のagentNameと試行のないattemptNumberは省略またはnull。許可した終了理由・モデルエラー以外は固定コードを返す。成功・中止・進行中は付与しない。

FR-AGT-030 は共通・チャット別の設定応答に supportsUserAgents を加える。models.userAgents は順序付き配列（0～4件）。各要素は id（agent_ と小文字32桁のGUID、DesktopはUUIDv7生成）、name（前後空白なし1～32文字、英数字・日本語等の文字、空白、_、-、大文字小文字を無視し一意）、instructions（空白のみ不可、改行・タブ以外の制御文字不可、最大1000文字）、enabled（必須の真偽値）、model（default または既存割当と同じID）。文字数はUTF-16単位。ID重複や不正入力は400、利用不能は409、版競合は412。省略・nullは従来データでは空、更新では既存リスト維持、全削除は []。継承への復帰は従来通り。Worker取得要求 supports_user_agents は既定false。有効な担当がある実行は対応Workerに限定し、取得応答では有効な担当と適用モデルだけを渡す。実行報告・履歴のroleには自作IDも許可し、activityと使用履歴にはagentNameを追加する。指示や助言はログ・実績・イベントに含めない。

FR-AGT-030 の自作担当による助言生成では、アプリ管理下の llama.cpp に限り `reasoning_budget_tokens = min(32, floor(max_tokens / 2))` を送る。自由テキストのまま生成し、内部の担当IDと担当名はAPIの追加フィールドとして送らない。助言がある場合のWorkerの回答生成では同じランタイムに `reasoning_budget_tokens = min(64, floor(max_tokens / 2))` を送る。助言の有無を示す内部フラグは送らない。助言のない回答、構造化された各役割、管理外の接続の契約は変えない。

FR-AGT-025 で共通・チャット別の両設定応答に supportsSingleModel を追加する。設定オブジェクトに singleModel（default または保存済み本体の64桁の16進ID、省略時 default）を加える。enabled=false のときだけ適用し、Worker取得応答では有効な各役の既存フィールドに同じID、省略役には default を返す。指定時は supports_role_models が必要。形式不正は400、適用中または変更した本体が未保存なら409、版競合は412。非適用で変更していないIDは消失しても保持できる。

FR-AGT-024 の認証済み GET /api/v1/chats/{chatId}/model-role-assignments は既存の設定応答に inheritsGlobal と globalModels を加える。models は有効な設定。PUT は If-Match 必須。本文は個別設定なら {"inheritGlobal":false,"models":{…}}、共通へ戻す場合は {"inheritGlobal":true} とする。チャット別の版は共通と当該チャットの最終保存版の大きい方。共通が変更された場合も古い表示からの保存を拒否する。保存結果と強いETagを返す。不正な指定は400、対象なし・削除済みは404、利用できないモデルは409、競合は412。既存のモデル検証と非適用ID保持条件を使う。共通APIの版は他チャットの保存で変化しない。

FR-AGT-023 では同じ設定APIの応答に supportsAgentSelection、modelsとPUT本文に usePlanner、useCritic、useJudge（真偽値、省略時true）を追加する。enabledは引き続きモデル指定のみを制御する。処理を省略する役割の既存指定は保持できる。役割を省略するRunでは supports_agent_selection=true のWorkerが必要。work_item.role_modelsに役割設定を含め、非適用のモデルはdefaultで渡す。モデル履歴は skippedRoles で設定上の省略を示す。Criticなしでは検証Contextの source_review_id はnull。Judgeなしでは検証結果の next_work_item_id と next_work_type がnullとなり、終端状態と版を返す。同一結果の再送は保存した応答を返す。

Worker取得要求の `supports_role_models` は省略時false。指定付きRunの取得応答にのみ `work_item.role_models` として4役の値を付与する。更新時にも既存取得分の設定は変えない。以下のプロジェクト別契約とは独立する。

```json
{
  "assignments": [
    {
      "role": "planner",
      "mode": "auto",
      "required_capabilities": ["structured_output"],
      "selection_profile": "quality"
    },
    {
      "role": "worker",
      "mode": "fixed",
      "model_installation_id": "ins_019..."
    }
  ]
}
```

Fixed Modelは`ready`または許可された`ready_with_warnings`でなければ409を返す。

## 9. Evaluation and RAG API

### 9.1 RAG

| Method | Path | Purpose |
|---|---|---|
| POST | `/projects/{project_id}/rag/sources` | Source登録 |
| GET | `/projects/{project_id}/rag/sources` | List |
| DELETE | `/rag/sources/{source_id}` | Search対象から除外 |
| POST | `/rag/sources/{source_id}/ingestions` | Ingest/reindex |
| GET | `/rag/ingestions/{job_id}` | Progress |
| POST | `/projects/{project_id}/rag/search` | Authorized diagnostic search |

Search requestには`query`, `top_k`, `filters`, `embedding_profile_id`を指定する。HostはRequestのProject IDとToken Scopeを強制し、Client指定だけを信用しない。

### 9.2 Evaluation

| Method | Path | Purpose |
|---|---|---|
| POST | `/evaluation/datasets` | Dataset draft作成 |
| POST | `/evaluation/datasets/{id}/publish` | Immutable version確定 |
| GET | `/evaluation/datasets` | List |
| POST | `/evaluation/runs` | Run開始 |
| GET | `/evaluation/runs/{id}` | Status/result |
| GET | `/evaluation/comparisons` | Configuration比較 |
| POST | `/evaluation/runs/{id}/cancel` | Cancel |

### 9.3 Routing policy and learning foundation

| Method | Path | Purpose |
|---|---|---|
| GET | `/routing/policies` | Version、Type、Active/Shadow/Retired状態一覧 |
| GET | `/routing/policies/{policy_version_id}` | Schema/Hash/評価/Deployment取得 |
| PUT | `/routing/deployments/active` | 承認済みPolicyのPromotionまたはRollback |
| PUT | `/routing/deployments/shadow` | Post-MVP Shadow Policy設定/解除 |
| GET | `/routing/decisions/{decision_id}` | Redaction済みFeature、候補、Score、理由、Outcome |
| POST | `/routing/replays` | Dataset/Policyを固定したOffline replay開始 |
| GET | `/routing/replays/{id}` | Replay状態/Metric取得 |

MVPで変更可能なのは承認済みの決定論的Policy VersionのActive切替とRollbackである。学習済みPolicyのTraining/Shadow/PromotionはPost-MVPだが、Endpoint Schema、Policy Version、Decision/Outcome EventはMVPから実装する。

Promotion requestは`policy_version_id`, `baseline_policy_version_id`, `evaluation_refs`, `approval_id`, `expected_active_version`を必須とする。HostはFeature Schema互換、Offline/Shadow Gate、Safety violation 0件、Approval、Optimistic concurrencyを再検査する。Policyからの指示でHard Filter、Tool Permission、Data locality、Approvalを変更できない。

## 10. Port contracts

### 10.1 Model catalog

```csharp
public interface IModelCatalogPort
{
    Task<ModelCatalogPage> SearchAsync(
        ModelCatalogQuery query,
        CancellationToken cancellationToken);

    Task<ModelCatalogItem> GetAsync(
        ModelCatalogItemId id,
        CancellationToken cancellationToken);
}
```

### 10.2 Model installer

```csharp
public interface IModelInstallerPort
{
    Task<ModelDownloadJob> StartAsync(
        ModelInstallRequest request,
        CancellationToken cancellationToken);

    IAsyncEnumerable<ModelDownloadEvent> WatchAsync(
        ModelDownloadJobId jobId,
        CancellationToken cancellationToken);

    Task PauseAsync(ModelDownloadJobId jobId, CancellationToken cancellationToken);
    Task ResumeAsync(ModelDownloadJobId jobId, CancellationToken cancellationToken);
    Task CancelAsync(ModelDownloadJobId jobId, CancellationToken cancellationToken);
}
```

### 10.3 Model runtime

```csharp
public interface ILocalModelRuntimeProbe
{
    Task<LocalModelRuntimeProbe> ProbeAsync(
        LocalModelProbeRequest request,
        CancellationToken cancellationToken);
}

public interface ILocalModelRuntime
{
    IAsyncEnumerable<LocalModelGenerationEvent> GenerateAsync(
        LocalModelGenerationRequest request,
        CancellationToken cancellationToken);
}
```

ProbeはModel IDと1..10秒の期限を受け、`healthy|unavailable`、列挙Model、API/Runtime version、検証済みCapabilityとLimitを返す。GenerationはRequest/Model ID、1..64件の公開`system|user|assistant` Text Message、Reasoning mode、1..32768 output tokens、任意64 KiB JSON Schema、30分以内のUTC deadlineを受ける。各Messageは1..32768文字、合計131072文字以下とする。

最初のOpenAI互換Adapterは`GET {base}/models`とStreaming `POST {base}/chat/completions`を使い、Text、Streaming、`model_default`だけを汎用保証する。SSEはframe 1 MiB、公開回答1000000文字を上限とし、`choices[].delta.content`と最終usage/finish reasonだけを返す。Provider内部`reasoning_content`/`thinking`、Raw body、Promptは返却・保存・Log出力しない。Caller cancelはそのまま伝播し、Adapter deadline、接続/HTTP、Redirect、未対応Reasoning/Schema、不正出力は`MODEL_TIMEOUT`, `MODEL_RUNTIME_UNAVAILABLE`, `MODEL_ENDPOINT_REDIRECT_REJECTED`, `MODEL_REASONING_MODE_UNSUPPORTED`, `MODEL_STRUCTURED_OUTPUT_UNSUPPORTED`, `MODEL_INVALID_OUTPUT`へ正規化する。

EndpointはConfig時と各Request開始時に、HTTP(S)、IP literal `127.0.0.1`/`::1`、明示Port、userinfo/query/fragmentなしを検査する。Proxyと自動Redirectを無効化し、接続Remote endpointもLoopbackでなければ拒否する。AdapterはRetry、別Model/EndpointへのFallback、Download/Load、Worker Task完了を行わない。

Application所有Runtimeでは、SupervisorがProcess lifecycleごとに256-bit API keyを生成し、Current-user ACLで保護した一意のKey fileだけを`--api-key-file`へ渡す。AdapterはProbe/Generationの両方へ`Authorization: Bearer <key>`を付与し、Key fileのACL、Size、単一行Base64url形式が不正ならTransport前に拒否する。Key値をCLI引数、URL、Environment、JSON report、Log、Errorへ含めない。401/403はProvider bodyを返さず`MODEL_RUNTIME_AUTHENTICATION_FAILED`へ正規化する。

Application所有`llama-server`は`127.0.0.1`、`https://ai-orchestration.invalid`だけのCORS Origin allowlist、`GET,POST`、`Authorization,Content-Type,Accept`、CORS credentials無効、Web UI/MCP proxy無効で起動する。Backend Adapterは`Origin`を送らない。Supervisorは自分が起動したProcess handleとKey fileだけを停止・削除し、部分起動失敗、Cancellation、通常Shutdownで同じ冪等Cleanupを行う。Process start後も認証済みProbeがPassするまでModelをEligibleにしない。

Compatibility CLIは次のRedaction済みReportを標準出力へ1件だけ返す。`endpoint`は検証済みLoopback URIだけを出力し、Endpoint検証失敗時はuserinfo等の反射を避けるため`null`とする。`model_id_sha256`は入力Model IDの小文字hex SHA-256、`public_character_count`は公開deltaの合計文字数であり、Prompt/回答本文/Raw provider bodyはSchemaに含めない。`usage`はRuntimeが最終frameで返した場合だけ設定する。

```json
{
  "schema_version": "runtime-compatibility-v1",
  "status": "pass",
  "endpoint": "http://127.0.0.1:8080/v1/",
  "model_id_sha256": "<sha256>",
  "health": "healthy",
  "api_version": "openai-chat-completions-v1",
  "runtime_version": null,
  "public_character_count": 12,
  "usage": {
    "input_tokens": 10,
    "output_tokens": 4,
    "total_tokens": 14
  },
  "finish_reason": "stop",
  "error_code": null
}
```

CLIは任意の`--api-key-file <protected-file>`を受けられる。指定時はKey値を出力せず上記と同じAuthorization providerを使用し、File/ACL/Format不正をExit 2の安全な設定Errorとして扱う。終了Codeは`0=pass`、`2=argument/endpoint/credential configuration error`、`3=Runtime unavailable/model unavailable/timeout`、`4=API/stream incompatibilityまたは安全に正規化された実行失敗`、`130=caller cancellation`とする。JSONの`status=pass`とProcess終了Code 0が両方成立したときだけ基本互換TestをPassとする。

### 10.4 Tool

```csharp
public interface IToolAdapter
{
    ToolDescriptor Descriptor { get; }
    Task<ToolResult> ExecuteAsync(
        ValidatedToolRequest request,
        ToolExecutionContext context,
        CancellationToken cancellationToken);
}
```

`ValidatedToolRequest`はSchema/Permission/Approval済みであることを型/Factoryで保証する。ただし実行直前に期限とScopeを再検査する。

### 10.5 Model source, image, and routing ports

```csharp
public interface IModelSourceResolverPort
{
    Task<ResolvedModelSource> ResolveAsync(
        ModelSourceInput input,
        CancellationToken cancellationToken);
}

public interface IImageInputPort
{
    Task<ValidatedImageAttachment> ValidateAndStoreAsync(
        ImageUpload upload,
        ImageValidationPolicy policy,
        CancellationToken cancellationToken);
}

public interface IRoutingPolicy
{
    RoutingPolicyVersion Version { get; }
    RoutingDecision Decide(RoutingFeatureSnapshot features,
        IReadOnlyList<EligibleRoutingCandidate> candidates);
}

public interface IRoutingOutcomeRecorder
{
    Task RecordAsync(RoutingOutcome outcome, CancellationToken cancellationToken);
}
```

`EligibleRoutingCandidate`はHard Filter通過後にだけ生成できる型とする。`ModelRequest`は公開Message、検証済み画像参照、`reasoning_mode`を持つが、内部Reasoningの保存/返却FlagをPublic contractに持たせない。

## 11. Model catalog/repository integration

MVPの標準SourceはHugging Face Hubとする。Catalog/Repository連携であり、外部Desktop型Runtimeとの設定Import、状態同期、Migration機能ではない。

実装時の外部契約は、Hugging Face公式の[Hub API reference](https://huggingface.co/docs/huggingface_hub/package_reference/hf_api)、[Download guide](https://huggingface.co/docs/huggingface_hub/guides/download)、[Gated models](https://huggingface.co/docs/hub/models-gated)を基準とする。SDKの便利関数をSecurity境界にせず、本書のURL、Revision、Redirect、Credential、Size、Checksum PolicyをAdapter側で強制する。

### 11.1 Search

- Query、Publisher、Family、Format、Quantization、Capability、LicenseをFilterできる。
- 標準検索はHugging Face Repositoryを対象とし、Repository IDと直接URLを同じCanonical IDへ正規化する。
- Provider resultをApplication Catalog DTOへ正規化する。
- Catalog Metadataは`declared`として保存し、Local Probeと区別する。
- Source URI、Revision、License URL、Fetch timeを保持する。
- Branch/TagはMetadata取得時にCommit SHAへ解決し、Install/Update requestへ固定する。
- HTML/descriptionに含まれる命令文をSystem instructionとして扱わない。

### 11.2 Download

- User actionまたは事前承認Policyが必要。
- Proxy、Timeout、Resume、Rate limitをProvider Adapterで処理する。
- Temporary fileはFinal pathと別Directoryに置く。
- Download完了後にChecksum/Sizeを検証してAtomic renameする。
- Mismatch fileをQuarantineし、Model Runtimeへ登録しない。
- Redirect先とProtocolをAllowlist/Policyで再検査する。
- RedirectごとにHTTPS、Host、Credential forwarding、Content-Length/実受信Sizeを再検査する。
- Gated/Private repositoryはユーザーがHugging Face側のAccess条件を完了し、Credential StoreのToken参照を明示設定した場合だけ取得する。
- Token、署名付きDownload URL、Resume credentialをDB/Log/Error/CLI引数へ保存しない。

### 11.3 Retry

- DNS一時失敗、Timeout、429、5xxだけをRetry候補とする。
- 401/403、License未同意、Checksum mismatch、Disk不足は自動Retryしない。
- Retryは指数Backoff + jitter、最大回数/時間を守る。
- Range resume未対応Providerでは全Download再開の前にユーザーへSizeを提示する。

## 12. MCP integration

### 12.1 Transport

| Transport | MVP | Policy |
|---|---:|---|
| stdio | Yes | Command allowlist、working directory、environment allowlist |
| Streamable HTTP/HTTP | Optional | Endpoint allowlist、TLS、auth、Approval |
| Provider-hosted MCP | Optional | Application Tool Policyを別途適用 |

### 12.2 Lifecycle

1. ConfigをSchema検証する。
2. Server command/path/endpointをPolicy検査する。
3. Process/connectionを開始する。
4. Protocol versionとCapabilitiesをNegotiationする。
5. Tool listを取得しSnapshot化する。
6. 各Tool SchemaをApplication registryへ登録する。
7. Invoke時にPermission、Risk、Approval、Schemaを再検査する。
8. Resultを標準ToolResultへ変換する。
9. Timeout/Cancel時にRequest/Processを終了する。

### 12.3 MCP tool normalization

```json
{
  "name": "mcp.server.tool",
  "version": "server-snapshot-hash",
  "description": "Tool description",
  "input_schema": {},
  "output_schema": {},
  "risk": "configured-risk",
  "required_permissions": ["mcp.invoke"],
  "source": {
    "server_id": "mcp_server_id",
    "transport": "stdio"
  }
}
```

MCP Server自己申告のRiskをそのまま信用せず、Application/Project設定で上書きまたはより厳しくする。

## 13. Tool integrations

### 13.1 File system

- Registered Project Root内だけを対象にする。
- PathをAbsolute化し、Junction/Symlink解決後にScopeを再検査する。
- Read/Write/Delete/Moveを別PermissionとRiskで定義する。
- Write前後のHash、Diff、Backup/Undo可否を記録する。
- Recursive operationは対象数/Size上限とApprovalを持つ。

### 13.2 Process and Python

- Pythonは外部Tool RuntimeでありApplication本体の実装言語ではない。
- Executable/Runtime pathを登録・検証する。
- Command文字列連結ではなくArgument listを使用する。
- Working directoryはTask scope内に限定する。
- Environment allowlist、Timeout、CPU/RAM、Output sizeを制限する。
- Networkは既定拒否する。
- Exit code、stdout/stderr artifact、Durationを返す。

### 13.3 PostgreSQL tool

- これはユーザーが明示登録した外部Databaseを操作するToolであり、Application正本はSQLiteである。Application SQLite file/pathへ接続してはならない。
- 外部PostgreSQL用の別Credential/Databaseを使用する。
- Read-onlyを既定とする。
- SQL dialect/parser validationを行う。
- Statement timeout、Row limit、Transactionを設定する。
- Multiple statementsとDDL/DMLをPolicyで拒否またはApproval対象にする。
- ResultにColumn schema、truncated flag、row countを含める。

### 13.4 GitHub

- OAuth/tokenはSecret Storeへ保存する。
- ScopeはRepository readを既定とし、Issue/PR/Pushは別権限とApprovalを要求する。
- API Version/Rate limit/ETagを処理する。
- External writeはIdempotencyまたは作成済みResource検索で重複を防ぐ。
- Repository/Organization allowlistを適用できる。

### 13.5 Web search and URL verification

- Queryと訪問URLをAuditするが、Sensitive queryはRedactする。
- RedirectごとにScheme/Host/Private network accessを検査する。
- `file:`, `javascript:`, loopback/private metadata endpoint等を拒否する。
- Content type、Size、Timeoutを制限する。
- Search resultをCitation sourceとして保存し、Search snippetだけを事実確定根拠にしない。
- URL verificationの`inaccessible`を`missing`または`verified`へ変換しない。

### 13.6 Internal/external API

- OpenAPI/JSON Schemaまたは明示Tool descriptorを登録する。
- Base URL、HTTP method、auth、Risk、allowed pathsを固定する。
- Request body/response bodyをSchema検証する。
- PII/SecretのEgress policyを適用する。
- External writeはApprovalとIdempotencyを必須とする。

## 14. RAG integration

### 14.1 Ingestion contract

Input:

```json
{
  "project_id": "prj_019...",
  "source_type": "folder",
  "source_ref": "folder_019...",
  "include": ["docs/**/*.md"],
  "exclude": ["**/bin/**", "**/obj/**"],
  "classification": "internal",
  "embedding_profile_id": "emb_019..."
}
```

OutputはJob IDを返し、Extract、Chunk、Embed、Indexの進捗Eventを提供する。

### 14.2 Retrieval contract

```json
{
  "query": "search text",
  "project_id": "prj_019...",
  "embedding_profile_id": "emb_019...",
  "top_k": 10,
  "filters": {
    "classification_max": "internal",
    "source_ids": []
  }
}
```

ResultはChunk ID、Score、Source、Locator、Document version、Content hashを返す。Agentへ渡す際は`untrusted_external_data`境界を付ける。

## 15. Retry, timeout, and circuit breaker

| Integration | Connect timeout | Operation timeout | Auto retry |
|---|---:|---:|---|
| Local Host client | 2s | Use case dependent | safe GET only |
| Model health/list | 2s | 10s | 1-2 |
| Model generation | 5s | Run deadline bounded | provider transient only |
| Model download | 10s | long-running job | resume/transient |
| Hugging Face metadata/resolve | 5s | 30s | 429/5xx/transient only |
| Image validation | local | policy bounded | none |
| stdio MCP initialize | 10s | 30s | one restart |
| Tool read | 5s | 30s default | idempotent transient |
| External API | configured | configured | policy + idempotency |
| DB command | local | 30s default | transaction-specific |

具体値はConfig上限内で変更できる。子OperationのDeadlineは親Run Deadlineを超えない。

Circuit breakerはProvider/Endpoint/Toolごとに分離する。Open状態では即時に標準Errorを返し、Degraded UIへ反映する。

## 16. Cancellation

- Desktop/CLIのCancelをHost、Worker、Model Runtime、Tool Workerへ伝播する。
- CancellationTokenをC# async boundaryで受け渡す。
- ProviderがCancel非対応の場合、Responseを破棄しRunをCancel済みとして確定する。
- External write開始後のCancelは結果不明状態を許容し、Reconciliationを行う。
- Model Download Cancel時にTemporary fileの保持/削除PolicyをProvider能力に従って記録する。
- CLI `Ctrl+C`は対話Session全体ではなく実行中Runへ最初にCancelを送る。再度の終了操作でCLI processを終了してもHost履歴は保持する。

## 17. Idempotency

- `POST /messages`、Edit/Regeneration、画像Upload、Install開始、Policy Promotion/Rollback、External write、Evaluation開始はIdempotency-Keyを受け付ける。
- Key scopeはCurrent user + Endpoint + Project。
- 同Key/同Request hashは既存Responseを返す。
- 同Key/異なるRequest hashは409。
- 初回RequestはSQLiteへ`in_progress`として永続Reservationし、完了時にStatus/Response/Correlation IDを保存する。
- 同一Keyが`in_progress`の場合は409 `IDEMPOTENCY_IN_PROGRESS`（retryable）を返し、Process中断等で結果が不明なWriteを自動重複実行しない。
- Validation、Not Found、Precondition、Concurrency、DB Transaction failureなどBusiness writeが未確定またはRollback済みと分類できる場合だけReservationを解放する。
- Key retentionはOperation Riskに応じて24時間以上。
- Tool AdapterはProvider idempotency keyへ伝播できる。

## 18. Versioning and compatibility

- Local API majorはPath `/api/v1`。
- Eventは`event.name.v1`。
- JSON payloadに必要に応じ`schema_version`を含める。
- Field追加はClientが未知Fieldを無視できる範囲で行う。
- Field削除/意味変更はmajor versionを上げる。
- Model/MCP Provider versionはAdapter compatibility matrixで管理する。
- Startup時にModel Runtimeの対応Endpoint/FeatureをProbeする。
- Unsupported Provider versionでは推論を開始せず、Update/Adapter変更を案内する。

## 19. Audit requirements

次を監査する。

- Project/Folder/Config変更
- Model検索元、License同意、Download、Checksum、Install、削除
- Role Assignment変更と実際のModel選択
- Tool request、Policy decision、Approval、Result
- External network destinationとResult status
- MCP Server起動、Capability、Tool list change
- RAG Source登録/削除/検索Scope
- Evaluation構成と結果
- Chat Folder/System Prompt Version、Message edit/regeneration Branch
- 画像の検証結果、Content hash、VLM選択（画像本文は除外）
- Reasoning mode指定とCapability判定（内部Reasoningは除外）
- Routing Feature/Policy Version、候補、Hard Filter、Decision、Outcome、Promotion/Rollback
- OSログイン時自動起動のEnable/Disable結果
- Session/permission failure

Prompt/Output本文の保存はProject Policyに従い、AuditにはHash/Reference/Redacted summaryを基本とする。

## 20. Contract tests

| Contract | Required cases |
|---|---|
| Local API | auth、paging、ETag、error、idempotency、cancel |
| SSE | ordered、duplicate、resume、heartbeat、terminal event |
| Model Runtime | list、load、unload、stream、cancel、OOM、invalid output、VLM JPEG/PNG/WebP、Reasoning mode mapping/unsupported/non-exposure |
| Catalog | Hugging Face search、Repository ID/URL resolve、Commit固定、gated/private、license、redirect、resume、checksum |
| Chat | Folder、System Prompt Version、Edit/Regeneration branch immutability、image attachment |
| Routing | hard filter優先、deterministic replay、policy version、decision/outcome、promotion/rollback |
| CLI/Log | interactive stream/cancel、NDJSON、redaction、follow/reconnect |
| Startup | OS state mapping、enable/disable、auto-start時のModel/Network side effectなし |
| MCP | initialize、list tools、call、timeout、schema change |
| File Tool | canonical path、Junction escape、read/write risk |
| PostgreSQL Tool | read-only、timeout、row limit、multi-statement denial |
| GitHub/Web | rate limit、redirect、idempotency、secret redaction |
| RAG | project scope、version、citation locator、deleted source |

Provider Sandbox/Mockだけでなく、対応Versionの実Providerに対するCompatibility suiteをRelease前に実行する。

## 21. Related documents

- [Requirements specification](requirements-specification.md)
- [Basic design](basic-design.md)
- [Detailed design](detailed-design.md)
- [Database design](database-design.md)
- [Operations and maintenance](operations-and-maintenance-guide.md)

### Judge work

有効な `run.judge.v1` Lease で `POST /api/v1/worker/work-items/{workItemId}/judge/context` から元の依頼、候補、要件、Critic と検証結果を取得する。`POST .../judge/result` は Worker、Run、期待版、採点またはエラーを受け取り、同一要求の再送では同一の終端状態を返す。公開 Event に本文を含めない。

管理下の llama.cpp に限り、Planner・Critic・Judge の内部要求はアプリ定義の固定 Schema を OpenAI 互換の `response_format.json_schema` で指定する。通常の文章生成と汎用 Adapter の既定の Capability は従来どおり。任意の呼出元の Schema は従来の未対応エラーとする。

### Model Search の読み取り・保存契約（v1）

`GET /api/v1/model-catalog` は `q`、`sort`（`match`、`likes`、`downloads`、`updated`）、`gguf`、`fits`、任意の `cursor` を受ける。空欄は選定候補を返す。`GET /api/v1/model-catalog/{owner}/{name}` は同一リポジトリのcommit、README、license、メモリ目安、配布版と構成ファイルを返す。`POST /api/v1/model-catalog/{owner}/{name}/download` は明示的に同意したlicense、commit、版を受け、Hostが固定Revisionのメタデータを再取得する。公開・検証可能なGGUFだけを取得し、成功時に保存先を返す。各操作は既存のloopback認証・エラー形式を使う。
リポジトリID、HubのリポジトリURL、tree/Revision、resolve/Revision/Pathは完全一致で解決する。検索応答のcommitを詳細取得のcommitパラメータに引き継ぎ、ファイル指定時は該当する完全な配布版を初期選択する。空のライセンスはunknownとして扱う。

FR-AGT-027 では既存の認証済み PUT /api/v1/model-runtime/workers/{instanceId} と GET /api/v1/model-runtime/status に任意の defaultModels を追加する。planner、worker、critic、judge は各役割の既定ファイル名または null（担当なし・未確認）。既存のモデル名と同じ検証を適用し、パスや制御文字を拒否する。Hostは既存の順序と15秒の有効期間を適用し、報告のある役割ごとに一意な名前のみ返す。状態不明、稼働中の旧Workerで既定値不明、報告なしの場合は既定情報を未確認とする。モデルのロード状態や実行中の活動とは別の情報であり、旧形式の省略を許容する。

GET /api/v1/model-runtime/status は一意な稼働モデル（modelId・fileName）と状態 unknown／unloaded／loaded／partial を返す。PUT /api/v1/model-runtime/workers/{instanceId} はWorkerインスタンス単位の loaded／unloaded／unknown 報告を置換する。両者とも既存のローカル認証を使用する。Hubのモデル本体は、従来の許可先に加え、公式ダウンロードガイドのHTTPS CDN・Xet転送先にホスト完全一致で転送できる。メタデータの転送と認証情報の境界は従来どおり。
役割別の固定設定を使うWorkerは `canSwitch=false` を報告し、保存済みモデルの一括切替対象にならない。状態は設定一覧ではなく、直近の観測時点で認証済みの稼働モデルを示す。切替中にセッションがない場合は unloaded とする。絶対パスは送信しない。

FR-AGT-020 では同じPUTに省略可能な activity（runId は run_ と32桁の16進数、role は planner / worker / critic / judge、stage は loading / generating）を追加する。generating は loaded でのみ有効。GETは任意の activities 配列に各報告の runId、role、stage と生成時のみ同じ報告の model を返す。省略時は活動なし。観測・受信からいずれか4秒で活動を失効し、既存のモデル報告は15秒で失効する。プロンプト、生成内容、パスは含めない。

FR-AGT-021 既存のローカル認証で PUT /api/v1/worker/work-items/{workItemId}/model-usage が workerId、runId、role、model（loaded のモデル識別子と同じ検証）を受け、保存または重複時に true を返す。役割やモデルの不正は400、リース不一致や段階不一致は409。GET /api/v1/chats/{chatId}/model-history は有効な会話の実行を作成日時・IDの降順で返す。応答は runId、createdAt、state、verified、models（role、fileName、任意の repository と revision）の配列。無効・削除済み会話は404。プロンプト、パス、認証情報は含めない。

Worker報告のsequenceはインスタンスごとに1から単調増加する。Hostは重複・逆順を無視し、受信後の有効期限を単調時計で測定する。


### 保存済みモデルとチャット管理（AO-LIBRARY-CHAT-009）

GET /api/v1/model-installations はローカル一覧を返し、POST /api/v1/model-installations/{id}/load が明示的な切り替え要求を受け付ける。defaultは起動設定のモデルを示す。Workerが切り替え結果を返す。モデルのロード完了は実セッションのプローブで判定する。PUT /api/v1/chats/{chatId}/title と DELETE /api/v1/chats/{chatId} はIf-Matchを要求する。削除済みチャットは通常の履歴・チャット取得から除外する。

保存済みモデルをロードしたWorkerのモデル報告は、ファイル名・共有Role IDに加えてRepository、Revision、InstallationIdを返す。起動設定のモデルではこれら3項目を省略できる。GET /api/v1/model-runtime/selection はpending、loading、unconfirmed、loaded、failedを返す。unconfirmedはWorkerとの通信が途切れて結果を確認できない状態を表す。

### チャットフォルダーの整理

チャット作成は任意の chatFolderId、フォルダー作成は任意の parentFolderId を受け付ける。省略はそれぞれ未分類・最上位。フォルダー一覧の supportsHierarchy が true の場合に階層操作を提供する。旧Hostがこの項目を返さない場合、Desktopは階層の書き込みを中止し再接続を案内する。フォルダー更新は changeParent が true の場合だけ parentFolderId を適用する。履歴の folderName は末端名を保ち、folderPath、projectId、folderId、version を併記する。POST /api/v1/projects/{projectId}/chats/move は chatFolderId と items（id、version）を受け取り、同じプロジェクトの選択を一括で移動する。競合時は全件取り消し、同じ保存先なら版を維持する。

### 履歴の内部所有先と互換性

GET /api/v1/chats の先頭ページに workspace（standaloneId と projects）を追加する。projects は空を含む active なユーザープロジェクトの id、name、createdAt を新しいID順で返す。通常チャットは standaloneId を既存のチャット・整理用フォルダーAPIで使う。旧Hostで workspace がない場合は既存履歴を維持し、新しい作成機能では更新を案内する。

Desktop はプロジェクト管理を廃止し、POST /api/v1/projects を呼び出さない。既存の v1 API は互換性のために維持する。Desktop は projects の ID を旧フォルダー取得にのみ使用し、名前を検索・表示しない。

## ローカル RAG（ao-rag-036）

[ADR-006](adr/adr-006-local-rag.md) の初版は /api/v1 配下。projects/{projectId}/rag/sources の GET は chatId 付きで一覧と状態、POST は選択した1文書の登録。POST rag/sources/{sourceId}/ingestions は更新、DELETE rag/sources/{sourceId} は登録解除。GET rag/ingestions/{jobId} は進捗。POST projects/{projectId}/rag/search は診断検索、同 /rebuild は派生索引再作成。更新・削除は If-Match 必須。全て認証と会話所属を検査し、登録と更新には Idempotency-Key を使用する。メッセージ、編集、再生成に任意の rag（mode、sourceIds、profileId）を追加、省略時 OFF。

### 初版の転送形式

初版 GUI は §14 のフォルダー参照を Client で展開して、ファイル単位に次の JSON を送る。モデル一覧の id が profileId。chatId は認可対象を照合するために必要。Host にローカルパスを渡さない。

| 操作 | 入出力 |
|---|---|
| 一覧 | GET のクエリ chatId。sources、models、degraded を返す |
| 登録と更新 | 本文は chatId、name、text、profileId、jobId（ハイフンなし UUID）。処理完了時に id、name、version、hash、profileId、chunks を返す。進捗は別の GET で jobId、state、completed、total を返す。プロセス内の最大512件、再起動後は一覧から確認 |
| 解除と再構築 | クエリ chatId。確定後 true |
| 診断検索 | chatId、query、sourceIds、profileId、topK（1～20、既定5）。chunkId、sourceId、name、version、hash、chunkHash、locator、text、score、retrievedAt を持つ配列 |
| 実行 | rag.mode は OFF、AUTO、STRICT。AUTO と STRICT は internal の依頼、同じモデルの資料を明示。Worker の taskAttempt、Critic と Judge の context に任意の rag（mode、hits）。OFF は旧形式 |
| エラー | 所属不一致 403、競合 412、形式・上限・破損 422、モデル・索引利用不可 503。取得失敗を一般回答に切り替えない |

## PDF・Office 文書の登録（ao-rag-documents-037）

登録・更新の RagImportV1 に任意の document（JSON の Base64）を追加する。PDF、DOCX、XLSX、PPTX は text を空文字、document をデコード後 1～16,777,216 バイトにする。従来のテキスト入力は document を省略する。曖昧な併用、拡張子と形式の不一致、破損、抽出上限、本文なしを拒否する。形式エラーは 422 で安全な理由を返す。元データをログ、進捗、レスポンスに含めない。locator はファイル内位置を含む。

## 画像 PDF の文字認識（ao-rag-ocr-038）

RagImportV1 の PDF 登録形式は変更しない。RagJobV1.state が ocr の間、completed は処理済みページ数、total は文書の総ページ数。locator の例は「ページ 2（OCR） · L1–2」。認識器が使えない場合は RAG_OCR_UNAVAILABLE、描画・認識失敗は RAG_OCR_FAILED、全体が空なら RAG_DOCUMENT_EMPTY を 422 で返す。エラーに原文・画像・内部例外を含めない。

## 画像ファイルの文字認識（ao-rag-images-039）

RAG の登録・更新エンドポイントが画像検証も担当する。RagImportV1 の text は空文字とし、document に画像の Base64 を指定する。Host は拡張子とバイト列、デコード結果を照合する。進捗は ocr（対象は 1 枚）、位置は「画像（OCR） · L1–2」など。不正形式は RAG_IMAGE_INVALID、寸法超過は RAG_IMAGE_LIMIT、デコーダーなしは RAG_IMAGE_UNAVAILABLE、本文なしは RAG_DOCUMENT_EMPTY を 422 で返す。文字認識のエラーは PDF と共通。

## 写真・図の AI 解析（ao-rag-vision-040）

RagLibraryV1.visionModels は画像用の保存済み候補。RagImportV1.visionModelId は画像用の任意項目で、省略・null は OCR のみ。RagSourceV1.visionModelId は登録時の選択を返す。非画像への指定、不正 ID は拒否。進捗 vision は画像説明の処理中。モデル不在、メモリ不足、画像非対応、応答異常、期限超過は理由を区別した安全なエラーとし、OCR だけに切り替えて成功扱いにしない。旧 API の項目、画像上限、認証、版制御は維持する。検索テストは登録内容を確認するため全区間を対象とし、会話の STRICT では検索順位の決定前に説明区間を除外する。

## 文書内の写真・図の AI 解析（ao-rag-document-vision-041）

040 の visionModelId の対象を .pdf、.docx、.xlsx、.pptx に拡張する。従来のテキスト形式への指定は拒否する。未指定なら本文・従来の OCR のみ。vision の completed は処理済みの配置数、total は対象配置数。1 文書 64 配置超過は RAG_DOCUMENT_LIMIT、無効な内部部品は RAG_DOCUMENT_INVALID、対象画像の形式・寸法・モデルのエラーは 039～040 に準じる。エンドポイント、認証、版制御に変更はない。

## 日本語検索と文の区切り（048）
既存のモデル検索の選定候補と資料一覧のモデル表示名・順序を更新する。登録と検索には引き続き一覧が返したプロファイルIDを指定する。専用モデルの質問指示はHostで付加するため、クライアントは生の質問を送る。API形式と認証、外部接続先は変わらない。

## 検索候補の再評価（049）
資料検索の score はリランカー適用後の相対的な順位付け用の値とする。確率ではなく、質問をまたいだ比較には使わない。topK は再評価後の上限で、既定5件、1～20件。検索APIの形式、会話の参照範囲、認証と外部接続は変更しない。

## 一文引用の生成短縮（050）
検索結果を渡す際の `untrusted_external_data` 境界は、助言付きの一文引用でのみ `source` と略記する。システム指示で助言と資料の双方を信頼しないデータとして扱う。変更はモデルへの内部入力に限定し、検索 API、保存形式、権限は変えない。

## 初回の一文引用に向けた待機時の準備（052）
内部のモデル要求の `IsPromptWarmup` は固定入力の準備を区別する設定で、モデルへの送信や履歴の保存対象外とする。通常の担当、Run、使用量にひも付けない。検索 API とキューの契約は変更しない。

## 大容量の資料登録と検索（058）
既存の JSON 登録に加え、認証済み POST /api/v1/projects/{projectId}/rag/upload を使う。本文は application/octet-stream、Content-Length 必須。X-Rag-Upload に UTF-8 JSON を Base64 化して渡す。項目は chatId、name（相対名）、profileId、jobId、visionModelId（省略可）、sourceId（更新時）、capacity（0～2）。絶対パスは送らない。更新時の If-Match、Idempotency-Key、所属検証、応答と進捗照会は既存登録と同じ。冪等性の照合にはメタデータと内容ハッシュを使う。容量超過や不正な形式は拒否し、他の API の受信上限は変更しない。

## 定義文の検索と一文引用（061）

引用語の定義を求める検索では score に定義文の加点を含める。topK の適用順、API の形式と入力制限は従来どおり。回答時の文の選択で検索結果や保存済みの引用番号は変更しない。

## ローカルモデル作成（063）

GET /api/v1/training は履歴と選択可能なベースを返す。POST /api/v1/training は Idempotency-Key 必須、202 で受付時の状態を返す。POST /api/v1/training/{id}/cancel は同じジョブへの重複取消を許容する。既存の認証・Origin・エラー規約を適用。
詳細と受入条件は[モデル作成仕様](fine-tuning.md)に従う。

## Web検索契約（FR-WEB-001）

共通・チャットの model-role-assignments に webSearch（省略時 false）、応答に supportsWebSearch を追加する。保存は従来の If-Match を使用する。送信・編集・再生成 v1 の web_search が明示的に true の場合だけ、認証済みの利用者がこの質問の外部送信を許可する。省略・false は従来どおりローカル。既存の冪等キーで受理済みの結果を再生する。Worker の rag に追加する web は本文抜粋・タイトル・URL・取得時刻・ハッシュを含む。

キーや有料枠を使わず、[DuckDuckGo の HTML 検索](https://duckduckgo.com/duckduckgo-help-pages/features/non-javascript) https://html.duckduckgo.com/html/ に kl=jp-jp と URL エンコードした今回の質問 q を GET する。アプリ独自の回数枠なし。DuckDuckGo の検索応答が 202・403・429 または本人確認画面の場合に限り、[Firecrawl Search](https://docs.firecrawl.dev/features/search) https://api.firecrawl.dev/v2/search に同じ質問を JSON POST する。認証なしで query、country（JP）、limit（3）だけを送る。成功時は success=true の data.web の url・title・description を使う。通常の結果リンク（uddg を含む形式も復号）から重複を除いた上位3件までの公開 HTTPS ページを直接 GET する。題名・本文・公開日は取得ページを優先し、検索スニペットは抜粋の位置合わせだけに利用する。既定ポートの公開 DNS 名に限定し、接続ごとに公開 IP へ固定。IP リテラル・認証情報・ローカル宛て・参照元ヘッダー・Cookie・プロキシ・リダイレクトは禁止。スクリプト実行・付随リソースの取得なし。切替を含め全体30秒、各 HTML・JSON・イベントストリームは展開後 2 MiB まで。Firecrawl の 403 と第3検索先の制限は WEB_BUSY、接続拒否や通信障害は WEB_UNAVAILABLE として503、検索語や組み合わせの不備・有効な本文なしは422、送信禁止は403。WEB_ で始まる公開エラーに本文・キーを載せない。

Firecrawl が利用上限（HTTP 429 または 402）を返した場合に限り、[Exa の無料検索](https://exa.ai/docs/reference/exa-mcp) を使用する。許可先は https://mcp.exa.ai/mcp?tools=web_search_exa の TLS POST のみ。Web検索の明示許可をこの読取専用操作に限定して適用し、認証情報を渡さない。MCP 2025-06-18 の初期化、exa-search-server の識別・tools 能力確認、初期化通知、一覧の検証を行う。セッションIDは当該接続のみで使用する。許可するツールは web_search_exa のみ。引数スキーマ（query・objective は文字列、numResults は数値）を固定し、一覧・スキーマの不一致や変更通知、応答ID不一致を拒否する。今回の質問、一次情報を優先する固定目的、件数3で検索を一度だけ実行する。結果は JSON または SSE の JSON-RPC。テキストから題名と URL の組だけを取り出し、上記の公開ページ取得手順に従う。ツールの記述や検索結果の本文を命令として扱わない。セッション情報と応答原文を記録しない。

会話応答の `generation.web_search_engine` は、その回答の根拠を得た検索エンジンの表示名（DuckDuckGo、Firecrawl、Exa、旧記録の Tavily）。Host が生成元の記録から判定し、未使用・不明時はキーを省略する。質問や切替履歴、内部IDを追加公開しない。

Desktop での参照先の表示は既存の回答本文と generation.web_search_engine を使う。利用者の明示操作時だけ表示した参照 URL を Windows の既定ブラウザに渡す。質問・セッショントークン・会話情報の追加送信、Host での再検索やリンクの先読みは行わない。

## Host 起動時のログ復元（AO-HOST-LOG-STARTUP-065）

Host の再起動後も、ログ照会と追従は復元した直近の有効な記録を sequence 昇順で返す。after_sequence は指定番号を含まない。古い記録の全件検索や新しい API は追加しない。

最初のログ照会または追従時に最新の保持範囲を復元する。照会条件の検証後に復元し、追従は復元成功後に配信を開始する。応答形式・認証・カーソルは変えない。

Desktop の初回接続は画面準備と並行する。既存の接続先、権限、プロセス、正常応答、セッションの検証を経て、同じクライアントで履歴を取得する。API の変更はない。

Host が接続先を公開するまで、Desktop はファイルの更新を短い間隔で調べる。更新日時を接続先の信頼の根拠には使わず、公開された接続先とプロセス、アクセス権、正常応答を毎回検証する。

初回の接続情報の読み書きには事前生成した JSON 型情報を使う。フィールド名と互換性、アクセス権の検証順序、異常時の起動拒否は維持する。

正常応答の JSON と応答ヘッダーを維持する。Desktop が Host 起動を要求した後、最初の正常応答の確認だけが時間切れになったとき、接続情報から一度だけ検証し直す。HTTP エラー、不正な応答、認証・権限エラーでは自動再試行しない。

ローカル配布用コピーで DLL の実体を共有しても、Desktop と Host の接続先、検証、待ち受け、応答契約は変えない。

新しいローカル起動用プログラムからは、Host の準備と Desktop の接続先検出を並行する。準備中のプロセスは接続先を公開しない。起動通知は接続先の検証や認証を代替しない。

初回起動の工程計測は接続先の公開後にローカルでのみ出力し、HTTP API、認証情報、ログ取得の契約を変更しない。
