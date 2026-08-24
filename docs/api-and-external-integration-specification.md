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
| PATCH/DELETE | `/chat-folders/{folder_id}` | Rename/Sort、空Folder削除 |
| GET | `/chats/{chat_id}` | Chat detail |
| PATCH | `/chats/{chat_id}` | Rename/Pin/Archive |
| GET/POST | `/chats/{chat_id}/system-prompts` | Version一覧/新Version追加 |
| POST | `/chats/{chat_id}/forks` | Fork |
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

Edit/Regeneration requestは`target_branch_id`, `expected_message_id`, `system_prompt_version_id`, `reasoning_mode`, `execution_profile`を受ける。Editだけ`replacement_content`を必須とする。Responseは`branch_id`, `message_id`, `run_id`を返し、元Message/Runを更新しない。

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
public interface ILocalModelRuntimePort
{
    Task<RuntimeCapabilities> GetCapabilitiesAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<RuntimeModel>> ListAsync(CancellationToken cancellationToken);
    Task<ModelLoadResult> LoadAsync(ModelLoadRequest request, CancellationToken cancellationToken);
    Task UnloadAsync(RuntimeModelId modelId, CancellationToken cancellationToken);
    IAsyncEnumerable<ModelResponseEvent> GenerateAsync(
        ModelRequest request,
        CancellationToken cancellationToken);
}
```

ImplementationはEndpointがLoopbackであることを毎接続時に確認する。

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
