# AI Orchestration Application Detailed Design

## 1. Document information

| Item | Value |
|---|---|
| Document | Detailed design specification |
| Target | C#/.NET + WinUI 3 Windows local AI orchestration application |
| Status | Revised MVP implementation design |
| Language | Japanese (identifiers and file name are English) |
| Source requirement | User-provided AI orchestration and Project feature requirements |

## 2. Purpose

本書は、複数のOSSまたはオープンウェイトAIモデル、外部Tool、RAGを組み合わせ、単一モデルより高い完遂率と検証可能性を目指すWindows向けAIエージェントアプリの詳細設計を定義する。

対象は次の2つの機能領域である。

1. Planner、Worker、Critic、Verifier、JudgeによるAIオーケストレーション
2. ソースコード、複数リポジトリ、チャット、Agent、Skill、実行設定を束ねるProject管理

設計上の中心は、モデルやAgent Frameworkを交換可能にしつつ、実行状態、根拠、Tool結果、評価結果を追跡可能にすることである。

### 2.1 Document role and authority

- Product requirementと受入条件は[要件定義書](requirements-specification.md)を正本とする。
- System/Process/UI/配布方式は[基本設計書](basic-design.md)を正本とする。
- Physical schema、Index、Migration、Retentionは[DB設計書](database-design.md)を正本とする。
- Local API、Event、Model/MCP/Tool境界は[API・外部連携仕様書](api-and-external-integration-specification.md)を正本とする。
- Install、監視、Backup、障害復旧は[運用・保守手順書](operations-and-maintenance-guide.md)を正本とする。
- 本書はDomain behavior、Workflow、Component内部契約、実装規則を詳細化する。

## 3. Scope

### 3.1 MVP scope

- Windows GUIとCLI
- C#/.NET、WinUI 3、Windows App SDKによるNative Desktop UI
- C# Local Host、Orchestrator Worker、Tool Worker、CLI
- ローカルフォルダを使用するProjectの作成、更新、検索、Pin、Archive
- Projectへの複数フォルダ登録とPrimary Folder指定
- Project内の複数Chat、Chat Folder、再開、Fork、Pin、名称変更、Archive
- System Prompt編集、Conversation/Run詳細のSplit View、発言編集、指定発言からの再生成
- VLM対応モデルへのJPEG/PNG/WebP画像入力
- Reasoning/Thinkingの`model_default/enabled/disabled`指定
- `AGENTS.md`および`.localai/config.toml`の読み込み
- Planner、Worker、Critic、Verifier、Judgeの逐次Workflow
- Complexity Routerによる単一モデル経路と複数Agent経路の切り替え
- `Proposal -> Critic -> Revision -> Judge`の上限付き反復
- OpenAI互換APIを介したモデル接続
- モデル別Endpoint、役割、能力、上限の設定
- 同一ローカルPC上でのAIモデル実行（Cloud AI APIへのFallbackなし）
- ローカルGPU/RAM/CPUに応じたモデル常駐、待ち行列、Load/Unload制御
- Hugging Face Hubを標準Sourceとする検索、Repository URL直接入力、互換性確認、Download、Install、Update、削除
- インストール済みモデルに対するRoleの手動割り当てと、Capabilityに基づく自動割り当て
- ファイル検索、Python、Web検索、GitHub、PostgreSQL、RAG、MCP Toolの共通実行契約
- Tool引数検証、権限制御、リトライ、タイムアウト、監査
- Application-managed SQLiteによる永続化、再構築可能なRAG Vector Index、任意のRedis-compatible一時状態Adapter
- 実行履歴、モデル、Prompt、Tool Call、根拠、評価指標の記録
- Unit Test、JSON Schema検証、SQL検証、URL存在確認のVerifier
- 危険操作に対するHuman-in-the-loopの承認待ち
- OSログイン時のユーザー単位自動起動（既定OFF、Model自動Loadなし）
- Redaction済みLog表示と対話式CLI Chat
- 交換可能なRouting Policy、Policy Version、Feature/Decision/Outcome Event、Routing評価指標、Replay基盤

### 3.2 Post-MVP scope

- 複数Workerの並列推論と候補比較
- 専門Agent、Agent間ディベート、自己改善Workflow
- Git WorktreeによるAgent別の独立作業環境
- Scheduled Tasks
- ユーザー別長期Memory
- 評価データを用いた学習済みRouting PolicyのTraining、Offline評価、Shadow実行、承認付き昇格/自動最適化
- ユーザーが明示的に要件変更した場合の複数ノード実行

### 3.3 Out of scope for MVP

- 基盤モデルの事前学習、全パラメーター学習（LoRA系は追加機能 FR-FT-01～05）
- OS管理者権限を前提とする無制限なPC操作
- Chain of Thoughtなど非公開の内部推論をユーザーへ表示する機能
- Judgeの判定だけで本番変更や危険操作を自動承認する機能
- 単一の評価指標による品質保証
- 特定の外部デスクトップ型Model Runtime製品に固有の管理API連携、およびその製品が管理するモデル・設定・状態のImport、Reconcile、Migration

## 4. Design principles

1. **Domain independence**: Domain層はLLM SDK、Workflow Framework、DB、WinUIへ依存しない。
2. **Evidence first**: 回答候補には主張、根拠、検証結果を関連付ける。
3. **Bounded execution**: Agent反復、Tool再試行、並列数、Token、時間、GPU使用量に上限を設ける。
4. **Least privilege**: AgentとToolごとにProject、ファイル、ネットワーク、DB操作の権限を制限する。
5. **Resumability**: Workflow状態をチェックポイント化し、プロセス終了後も再開できるようにする。
6. **Replaceability**: Model Provider、Agent Workflow Engine、Vector Store、Tool TransportをPort/Adapterで交換可能にする。
7. **Deterministic verification**: 数値、Schema、SQL、Testなど機械検証可能な事項はAIの自己評価に依存しない。
8. **User-visible provenance**: 最終回答には公開可能な引用元と検証状態を含め、内部Agent出力とは分離する。

## 5. Assumptions and constraints

- 対象OSはWindows 11を基本とする。
- GUIはC#、XAML、WinUI 3、Windows App SDKで実装する。
- Local Host API、Application Service、Orchestrator Worker、Tool Worker、CLIはC#/.NETで実装する。
- 実装基準はVisual Studio 2026、.NET 10 SDK以降のサポート対象LTS、Windows App SDK Stableとし、Repository内でVersionを固定する。
- AIモデル、Model Server、Local Host、GUI、CLIは同一の物理的なローカルPC上で実行する。WSL2を利用する場合も同一PC内に限定する。
- Applicationはsigned self-contained MSIX x64として配布する。
- モデルはローカルのOpenAI互換Chat Completions APIまたはResponses相当のAdapterを介して呼び出す。
- Model EndpointはLoopback interfaceに限定し、Cloud AI APIや別PCのEndpointへ自動Fallbackしない。
- gpt-oss、Gemmaを含む特定モデルを必須または固定にしない。MVPでも、ユーザーがローカルModel Catalogからモデルを選択してインストールできるようにする。
- Planner、Worker、Critic、Judgeの割り当ては、ユーザーによる固定指定またはCapability/Resource/評価値に基づく`auto`指定とする。Verifierは決定論的Tool + MCP + RAGを中心とする。
- モデル固有のコンテキスト長、構造化出力、Tool Calling対応状況は起動時のCapability Probeまたは管理者設定で管理する。
- 起動時にCPU、RAM、GPU、VRAM、空きDiskを検出し、選択モデルを安全に実行できない場合は推論開始前に理由と必要量を表示する。
- Project外へのアクセスは既定で拒否し、ユーザーが明示登録したRootだけをSandbox対象とする。
- 評価値は比較指標であり、正確性を単独で保証するものではない。
- MVPの本番RouterはVersion付きの決定論的Policyとし、学習済みPolicyを必須にしない。ただしFeature、Candidate、Decision、Outcome、Policy Versionを初回Releaseから記録する。
- Routing PolicyはCapability、Data locality、安全性、Resource上限、Human ApprovalなどのHard Filterを迂回できない。

## 6. System context

```mermaid
flowchart LR
    U["User"] --> GUI["WinUI 3 Desktop"]
    U --> CLI["C# CLI"]
    GUI --> API["C# Local Host API"]
    CLI --> API
    API --> APP["C# Application Services"]
    APP --> ORCH["Agent Orchestrator"]
    ORCH --> MR["Model Registry / Router"]
    MR --> MC["Local Model Catalog / Installer"]
    MC -. HTTPS on demand .-> HF["Hugging Face Hub"]
    MR --> MS1["Selected Local Model A"]
    MR --> MS2["Selected Local Model B"]
    MR --> MSN["Other Installed Local Models"]
    ORCH --> TG["Tool Gateway / MCP Client"]
    TG --> EXT["Web / Python / GitHub / DB / APIs"]
    ORCH --> RAG["RAG Service"]
    RAG --> VDB["Rebuildable local vector index"]
    RAG --> DB["Application-managed SQLite"]
    APP --> DB
    APP -. optional .-> REDIS["Redis-compatible Adapter"]
    APP --> FS["Project File System / Git"]
    APP --> EVAL["Evaluation Service"]
    ORCH --> RP["Versioned Routing Policy"]
    ORCH --> IMG["Image Intake / VLM Adapter"]
```

## 7. Logical component design

| Component | Responsibility | Must not do |
|---|---|---|
| WinUI 3 Desktop | Window lifecycle、Navigation、Notification、Local Host起動、Project/Chat/Run表示 | Agent判断やDB accessを実装しない |
| ViewModel | UI state、Command、Validation、Cancellation | Infrastructureへ直接依存しない |
| CLI | GUIと同じApplication APIの操作、スクリプト向けJSON出力 | GUI専用ロジックを複製しない |
| C# Local Host API | Local session認証、入力検証、Use Case呼び出し、SSE配信 | Model SDKへ直接依存しない |
| Orchestrator Worker | HostのQueue portからWorkflow処理を取得しCheckpoint可能に実行 | DB fileやWinUI型へ直接依存しない |
| Tool Worker | Sandbox内でTool/Child processを上限付き実行 | 任意の権限拡張をしない |
| Project Service | Project、Folder、Chat Folder、Chat Branch、System Prompt Version、設定、Worktreeの管理 | Agent Workflowを実行しない |
| Orchestrator | Workflow状態遷移、再試行、並列制御、Checkpoint | Provider固有APIを直接呼ばない |
| Complexity Router | 難易度、リスク、必要能力から実行経路を選択 | 最終回答を生成しない |
| Routing Policy Port | Hard Filter通過候補の採点、経路/Model/Role割当、Policy Version記録 | Safety/Capability filterを緩和しない |
| Routing Telemetry | Feature、Candidate、Decision、Outcome、評価Metricを学習可能な形で記録 | 非公開ReasoningやSecretを学習Eventへ保存しない |
| Model Registry/Router | モデル能力、状態、コスト、負荷に基づく選択 | Domainの合否判定をしない |
| Model Catalog/Installer | Hugging Face検索/URL解決、互換性表示、Download、Install、Update、削除 | Roleや最終回答を決定しない |
| Image Intake | JPEG/PNG/WebP検証、Metadata抽出、Artifact化、VLM request正規化 | 未検証形式やImage instructionでPolicyを変更しない |
| Local Model Supervisor | ローカルModel Serverの起動、停止、Health、Load/Unload、資源監視 | 外部Model Endpointへ転送しない |
| Agent Runtime | Role Prompt、Task Context、Model Requestの組み立て | 生の秘密情報をPromptへ渡さない |
| Tool Gateway | Tool探索、Schema検証、権限、実行、監査、Retry | 未登録Toolを実行しない |
| RAG Service | Ingest、Chunk、Embedding、検索、引用情報生成 | 取得文書をSystem命令として扱わない |
| Verifier Service | Claim、計算、Schema、SQL、Test、URLの検証 | 不明をPassに変換しない |
| Judge Service | 候補、Critique、Verification、要件充足度を統合 | 単純多数決だけで採用しない |
| Evaluation Service | Dataset、Run、Metrics、比較、Regression Gate | 本番回答生成をブロックする同期処理にしない |
| Audit Service | 追記専用Event、秘密情報のマスキング、相関ID | 非公開内部推論を保存必須にしない |

## 8. Clean Architecture package design

```text
src/
├── AiOrchestration.Domain/
│   ├── Projects/
│   ├── Conversations/
│   ├── Orchestration/
│   ├── Agents/
│   ├── Models/
│   ├── Tools/
│   ├── Evidence/
│   ├── Rag/
│   ├── Memory/
│   └── Evaluation/
├── AiOrchestration.Application/
│   ├── Commands/
│   ├── Queries/
│   ├── Ports/
│   ├── Dtos/
│   └── Policies/
├── AiOrchestration.Contracts/
├── AiOrchestration.Client/
├── AiOrchestration.Presentation/
├── AiOrchestration.Infrastructure.Persistence/
├── AiOrchestration.Infrastructure.Models/
├── AiOrchestration.Infrastructure.Tools/
├── AiOrchestration.Infrastructure.Rag/
├── AiOrchestration.Infrastructure.Telemetry/
├── AiOrchestration.Host/
├── AiOrchestration.Orchestrator.Worker/
├── AiOrchestration.Tool.Worker/
├── AiOrchestration.Desktop/
└── AiOrchestration.Cli/
```

依存方向はDesktopから`Presentation -> Client -> Contracts`、Host/Workerから`Application -> Domain`とする。Infrastructureは`Application/Ports`を実装し、Domain Entityから直接参照されない。Workflow実装はC#の`IWorkflowEngine` Portに閉じ、特定Agent FrameworkへDomainを依存させない。

WinUI 3側はMVVMを使用し、ViewはXAML/UI interaction、UI framework非依存の`AiOrchestration.Presentation`はViewModelのUI state/Command/dispatch abstraction、ClientはUse Case/Local API呼び出しを担当する。ViewModelからMicrosoft.Data.Sqlite等のPersistence ProviderやModel Runtime SDKを直接呼び出さない。

### 8.1 C# project reference rules

| Project | May reference |
|---|---|
| Domain | .NET BCL and approved domain-only packages |
| Application | Domain, Contracts |
| Contracts | .NET serialization/schema packages; no Infrastructure |
| Client | Contracts; no Application, Domain, or Infrastructure |
| Infrastructure.* | Application, Domain, Contracts |
| Host/Workers | Application, Contracts, selected Infrastructure composition |
| Desktop | Contracts and Local API client; no Persistence/Model SDK |
| CLI | Contracts and Local API client; no Persistence/Model SDK |

Solution-level testで禁止Referenceを検出する。`InternalsVisibleTo`は対象Test assemblyだけに限定する。

### 8.2 Dependency injection lifetimes

| Lifetime | Examples |
|---|---|
| Singleton | Clock、ID generator、Policy catalog、Runtime supervisor、Telemetry provider、Local Host SQLite persistence/writer/idempotency coordinator |
| Scoped | Command/Query handler、Unit of Work、EF Core DbContext、Run operation context |
| Transient | Validator、Mapper、small stateless adapter |

- `DbContext`やProject/Run ContextをSingletonへ注入しない。
- HTTP clientは`IHttpClientFactory`でProvider単位に構成する。
- Long-running Workerは各Work itemごとにDI Scopeを作成する。
- WinUI ViewModelのLifetimeはNavigation cache policyと一致させ、破棄時にsubscriptionを解除する。

### 8.3 C# implementation conventions

- Nullable reference typesを有効にする。
- I/O APIは`Task`/`IAsyncEnumerable<T>`と`CancellationToken`を使用する。
- Resultが通常のDomain outcomeである場合は標準Result型を使い、ExceptionをFlow controlにしない。
- Boundary DTOはVersion付きで、Domain Entity/EF Entityを直接serializeしない。
- `DateTimeOffset` UTC、application-generated UUIDv7-based IDを使用する。
- Command/SQL/Pathを文字列連結で組み立てず、typed argument/parameterを使用する。
- Analyzer、Formatter、Central Package Management、NuGet lock fileをCI Gateに含める。

### 8.4 Local Host composition

`AiOrchestration.Host`はASP.NET Core Generic Host上でLocal API、Health、SSE、Authentication middlewareを構成する。起動時にLoopback bind、Current-user endpoint file、Session tokenを確定する。WinUI Desktopは初回表示時と手動再接続時に保護されたendpointを検証する。未作成または終了済みなら同梱のHostをバックグラウンドで起動し、期限付きで公開を待って再検証する。権限・形式・認証の異常はエラーとして表示する。同時起動でもユーザーごとにHostの書き込み主体は1つとし、ウィンドウを閉じると接続待機を取り消す。Hostが停止してもUIはDiagnostics/Safe mode pageを表示できる。

`AiOrchestration.Host`内のPersistence serviceはSQLite fileの唯一のWriterとなる。`AiOrchestration.Orchestrator.Worker`は認証済みLocal Queue portからLease付きWork itemを取得し、DB fileを直接開かない。`AiOrchestration.Tool.Worker`はTool requestごとに限定Capabilityを受け取り、Child processへEnvironment allowlist、Working directory、Timeout、Output上限を適用する。

## 9. Domain model

### 9.1 Aggregate overview

| Aggregate | Main entities/value objects | Invariant |
|---|---|---|
| Project | Project, ProjectFolder, ProjectSetting | ActiveなPrimary Folderは最大1つ。登録Root外は参照不可 |
| Conversation | ChatFolder, Chat, Message, MessageBranch, SystemPromptVersion, Attachment | 編集/再生成は既存Messageを更新せず、同一Project内のBranchとして追加する |
| AgentDefinition | Agent, Role, Capability, ToolGrant | Roleと許可Toolの組合せが有効である |
| WorkflowDefinition | Workflow, Node, Edge, RetryPolicy | Start/terminal nodeが存在し、無制限ループがない |
| Run | Run, Task, Attempt, Checkpoint | 状態遷移は定義済み遷移のみ。Attempt上限を超えない |
| ModelCatalog | ModelPackage, ModelVariant, Quantization, License | 同一Source/Revision/Variantを重複登録しない |
| ModelInstallation | InstalledModel, DownloadJob, RuntimeBinding | `ready`でないモデルをRoleへ割り当てない |
| ModelProfile | Model, Endpoint, Capability, RuntimeLimit, RoleAssignment | Secretを設定値本文へ保存しない |
| ToolDefinition | Tool, InputSchema, PermissionPolicy | 入力Schemaと実行Policyが必須 |
| EvidenceBundle | Claim, Evidence, Citation, Verification | Citationは取得元と取得時刻を持つ |
| Memory | MemoryItem, Scope, RetentionPolicy | Project/User境界を越えて検索しない |
| EvaluationSuite | Dataset, Case, EvaluationRun, Metric | Dataset versionと実行構成を固定する |
| RoutingPolicy | PolicyVersion, FeatureSchema, Decision, Candidate, Outcome, Promotion | Policy Versionは不変。昇格/差戻しを監査可能にする |

### 9.2 Key identifiers

識別子はUUIDv7を使用し、時系列ソートを可能にする。外部へ公開するIDとDB内部IDを共用してよいが、推測可能な連番は使用しない。

| Identifier | Example prefix |
|---|---|
| Project | `prj_` |
| Chat | `cht_` |
| Message | `msg_` |
| Run | `run_` |
| Task | `tsk_` |
| Attempt | `atm_` |
| Tool call | `tcl_` |
| Evidence | `evd_` |
| Evaluation run | `evr_` |
| Routing decision | `rtd_` |
| Routing policy version | `rtp_` |

## 10. Workflow detailed design

### 10.1 Run state machine

```mermaid
stateDiagram-v2
    [*] --> accepted
    accepted --> routing
    routing --> simple_execution: simple
    routing --> planning: standard/complex
    simple_execution --> verifying
    planning --> executing
    executing --> criticizing
    criticizing --> verifying: no blocking issue
    criticizing --> revising: fix required
    revising --> criticizing
    verifying --> judging
    judging --> revising: retryable quality gap
    judging --> awaiting_approval: risky action
    awaiting_approval --> executing: approved
    awaiting_approval --> cancelled: rejected
    judging --> completed: accepted
    revising --> failed: retry limit
    executing --> paused: recoverable interruption
    paused --> executing: resume
    accepted --> cancelled
    routing --> failed
    executing --> failed
    verifying --> failed
    completed --> [*]
    failed --> [*]
    cancelled --> [*]
```

### 10.2 State transition rules

| Current | Event | Next | Required action |
|---|---|---|---|
| accepted | `RUN_STARTED` | routing | 構成Snapshotと実行予算を保存 |
| routing | `ROUTE_SIMPLE` | simple_execution | 選択理由とScoreを保存 |
| routing | `ROUTE_MULTI_AGENT` | planning | Plannerを割り当てる |
| planning | `PLAN_ACCEPTED` | executing | Task DAGを検証して保存 |
| executing | `TASKS_COMPLETED` | criticizing | Candidate Answerを固定 |
| criticizing | `REVISION_REQUIRED` | revising | 指摘を要件/事実/論理/形式に分類 |
| criticizing | `CRITIQUE_ACCEPTED` | verifying | Claim一覧を確定 |
| verifying | `VERIFICATION_COMPLETED` | judging | Evidence Bundleを保存 |
| judging | `ANSWER_ACCEPTED` | completed | 公開用回答を生成 |
| judging | `RETRY_REQUIRED` | revising | Retry予算を1消費 |
| any nonterminal | `CANCEL_REQUESTED` | cancelled | 実行中ToolへCancel伝播 |
| recoverable state | `PROCESS_INTERRUPTED` | paused | Checkpointを保存 |

状態更新とOutbox Event追加は同一DB Transactionで行う。Workerは`run_id + expected_version`による楽観ロックを使用し、二重遷移を防止する。

`RUN_STARTED`はOrchestrator Workerが有効Leaseを取得した後、認証済みQueue portへ`work_item_id`, `worker_id`, `run_id`, `expected_run_version`を送ったときだけ適用する。Local HostはLease ownership/expiry、work itemとRunの一致、`accepted`とVersionを短いsingle-writer transaction内で再検査し、Run更新、次Sequenceの`run.phase.changed.v1`、同PayloadのOutboxを同時Commitする。同じLeaseによるCommit済み`routing`要求の再送はSnapshot replayとし、Event/Outboxを増やさない。Lease喪失後のWorkerは遷移または更新を継続できない。この境界の後にだけRouting/Model/Tool等の長時間処理をTransaction外で開始する。

### 10.3 Task DAG

PlannerはTask一覧を有向非巡回グラフとして返す。Taskは以下を持つ。

```json
{
  "id": "tsk_example",
  "title": "調査対象の一次情報を収集する",
  "objective": "回答に必要な検証可能な情報を収集する",
  "type": "research",
  "dependencies": [],
  "required_capabilities": ["web_search", "citation"],
  "suggested_role": "worker",
  "acceptance_criteria": ["各主張にURLと取得時刻がある"],
  "risk_level": "low",
  "max_attempts": 2
}
```

Planner出力はJSON Schemaで検証し、存在しないTaskへの依存、循環、上限超過、未許可能力を拒否する。MVPのTask数は既定最大12、依存深度は最大5とする。

#### 10.3.1 MVP Provider-independent Plan commit contract

Provider非依存Plan commit境界はLocal Hostが構造化Planを検証・保存する唯一のAuthorityである。Production Orchestrator WorkerのPlanner Runtime連携はこの境界を置換せず、保護Context取得、DB transaction外のLocal Model生成、厳格なJSON解析、最大1回の構造修復を行ってから同じEndpointを呼び出す。Test用Fake Plannerの成功を実Model品質Evidenceとして扱わない。

認証済みWorkerは有効なRun work Leaseを保持するときだけ`plan_schema_version=task-plan-v1`、`run_id`、`expected_run_version`と1..12件のTaskを提出できる。各Taskは`task_key`, `type`, `title`, `objective`, `dependencies`, `required_capabilities`, `acceptance_criteria`, `risk_level`, `max_attempts`を持つ。`task_key`はPlan内で一意な1..100文字のASCII英数字、`.`、`-`、`_`、`type`は同じ文字集合の1..40文字、`title`は1..300文字、`objective`は1..4000文字とする。Dependencyは0..11件かつTask key制約、Capabilityは0..16件かつ各1..100文字の同じASCII key制約、Acceptance Criteriaは1..16件かつ各1..500文字とする。List要素は空白不可かつ重複不可、`risk_level`は`low/medium/high/critical`、`max_attempts`は1..2とする。

Local HostはTask keyの重複、自己依存、存在しない依存、循環、Task数12超過、依存深度5超過を拒否する。依存深度は依存なしTaskを1として最長経路のTask数で数える。Capability RegistryとApproval Policyが未実装のこのSliceでは、`required_capabilities`が空でないPlanを`PLAN_CAPABILITY_UNAVAILABLE`、`high/critical` Taskを含むPlanを`PLAN_SAFETY_POLICY_UNAVAILABLE`として拒否し、低権限化やRiskの書換えをしない。

受理PlanはTask key昇順でTie-breakする決定論的Topological orderへCanonicalizeする。Dependency、Capability、Acceptance CriteriaはOrdinal昇順へCanonicalizeし、Version付きCanonical JSONのSHA-256をPlan content hashとする。入力Task順だけが異なる同じPlanは同一Hashとなる。Local Hostが`pln_` Plan IDと`tsk_` Task IDを生成し、依存なしTaskは`ready`、それ以外は`pending`として保存する。

Plan commitは有効Lease、work item/Run一致、`planning`、expected Run version、既存Plan不在を短いsingle-writer transaction内で再検査する。`app_run_plans`、全Task、全Dependencyを追加し、Runを`executing`へversion incrementする。Canonical Topological orderで各Taskの`task.created.v1`と同PayloadのOutboxを追加し、最後に`run.phase.changed.v1`（`phase=executing`, `plan_id`）と対応Outboxを追加して一括Commitする。公開EventはPlan/Task ID、Task key、type、risk、state、Dependency Task IDだけを含み、title、objective、acceptance criteria、Capability値、Prompt/画像本文、Path、Secret、内部Reasoningを含めない。

同じwork item/LeaseによるCommit済み要求の再送は、Runが`executing`、expected versionが現在versionまたは直前version、Canonical content hashと永続Plan/Task/Dependencyが一致する場合だけSnapshot replayとし、行/Event/Outboxを増やさない。異なるPlan、Lease喪失、Run取消、version/state競合、Process停止前の未Commit変更は既存Planで上書きせず全変更をRollbackする。Commit後Response前の停止は、失効Lease再取得後に同じPlanをReplayできる。

#### 10.3.1.1 MVP Local Planner generation contract

Workerは`planning`かつ有効な`run.execute.v1` Leaseを保持するとき、`planner-context-v1`でRun request本文、Reasoning mode、Run versionをLocal Hostから取得する。ContextはRun/Message正本から都度構成し、work payload、公開Event、Outbox、通常Log、診断Bundleへ本文を複製しない。Context取得は永続状態を変更しない。現在のPlannerは`model_default`だけを受理し、他modeは`PLANNER_REASONING_MODE_UNSUPPORTED`で安全に失敗する。

Plannerは明示的に`Enabled=true`としたApplication所有Runtime/Modelだけを使用し、`planner-task-plan-v1`固定System Promptと依頼本文からJSON Objectを生成する。JSON Schema Runtime機能には依存せず、出力全体を最大65536文字に制限し、未知Field、Markdown fence、末尾非空白、欠落Field、型不一致を不正とする。各Runtime Messageは32768文字以下とし、初回依頼をこの上限内で表現できない場合はRuntimeを呼ばず`PLANNER_INVALID_OUTPUT`で安全に終端化する。初回出力がJSONまたは`task-plan-v1`として不正な場合だけ、同じDeadlineとLease内で不正出力を上限まで切り詰めて含めた修復Promptを1回実行する。Runtime/transport Errorは構造修復せず、修復2回目は禁止する。

検証済み出力は既存Plan commit Endpointへ渡し、Local HostがDAG、Task数/深度、Capability、Risk、Canonical hash、Lease/state/versionを再検証する。Workerは検証を省略したり、Capability/Riskを安全側と称して書き換えたりしない。Plan commit成功後は同じLeaseのままTask取得へ進める。生成中のRun取消、Lease更新失敗、Worker停止はCancellationをRuntimeへ伝播し、Plan/Task/Event/OutboxをCommitしない。生成の成功、失敗、Cancellation、予期しない例外の全経路でLease更新Taskを`finally`から取消・待機し、孤立更新を残さない。

初回と1回の修復後も不正なら`PLANNER_INVALID_OUTPUT`、Runtimeの正規化Errorなら`PLANNER_RUNTIME_FAILED`、非対応Reasoningなら`PLANNER_REASONING_MODE_UNSUPPORTED`で`POST .../plan/failure`を呼ぶ。Local Hostは有効Lease、`planning`、expected versionを再検査し、Run=`failed`、work=`failed`、`completion_reason`、`run.failed.v1`、同Payload Outboxを1 transactionでCommitする。同じRun/work/codeの再送は現在/直前versionで同じResponseを返してEvent/Outboxを増やさず、異なるCode、取消、Lease/state/version競合を拒否する。Prompt、依頼本文、モデル出力、内部Reasoningを失敗Event/Logへ含めない。

#### 10.3.2 MVP Provider-independent Task Attempt contract

[ADR-002](adr/adr-002-durable-workflow-engine.md)に従い、認証済みWorkerは有効なRun work Leaseを保持し、Runが`executing`かつexpected Run versionが一致するときだけ次のReady Taskを取得できる。Local Hostは同じRunでrunning Attemptがあれば新規Taskを開始せず、そのAttemptが同じOwnerかLease失効済みの場合に限り同じAttemptを返す。新規選択は`state=ready`を`plan_position`, Task ID順で1件選び、`atm_` Attemptを作成し、Taskを`running`、`attempt_count + 1`、Task version incrementとする。Attempt Leaseは現在のRun work Lease期限を超えない。

Task取得はTask/Attempt更新、次Sequenceの`task.state.changed.v1(state=running)`、同PayloadのOutboxを短いsingle-writer transactionでCommitする。同じ有効/再取得Leaseによるrunning Attempt replayはAttempt/Event/Outbox/attempt_countを増やさない。別Run/Task、未失効の別Owner、Run取消/Terminal、version不一致は拒否する。Ready/running Taskがない場合は`task_attempt=null`を返す。

WorkerはAttempt外で将来のAgent/Model/Tool処理を行い、terminal結果だけをLocal Hostへ提出する。`task-result-v1`は`outcome=succeeded|failed`、成功時の任意`result_code`、失敗時の必須`error_code`からCanonical JSON/SHA-256 completion hashを作る。このSliceは本文、Prompt、画像、Tool引数、内部Reasoning、Artifactを受け付けない。`result_code`/`error_code`は1..100文字のASCII英数字、`.`、`-`、`_`だけを許可し、成功時`error_code`、失敗時`result_code`を拒否する。

Terminal commitは有効Run work Lease、Attempt Owner/未失効Lease、Run/Task/Attempt scope、`executing`、expected Run/Task version、Task/Attempt=`running`を再検査する。成功はAttempt/Taskを`succeeded`にし、すべてのDependencyが`succeeded`になった`pending` TaskをCanonical順で`ready`へ解放する。失敗はAttemptを`failed`にし、`attempt_count < max_attempts`ならTaskを`ready`、上限到達なら`failed`にする。完了Task Eventを先に、解放Task Eventを後に`plan_position`, Task ID順で追加し、各Eventと同PayloadのOutboxを同一TransactionでCommitする。Run state/versionとwork itemはこのSliceでは変更しない。

Terminal再送はexpected Task versionが現在または直前、永続completion hashが一致するときだけ同じResponseを返し、Event/OutboxやDependency解放を重複しない。Hash違いは競合とする。Run cancellationはrunning Attemptとすべてのnonterminal Taskを`cancelled`にし、以後の取得/完了を拒否する。Host/Worker停止後は、Run work LeaseとAttempt Leaseの失効後に別Workerが同じrunning Attemptを再取得できる。このSliceはPlanner生成、Agent/Model/Tool呼出し、Artifact保存、Task失敗からのRun失敗、全Task成功からのCritic/Verifier/Judge遷移、work item完了を開始しない。

#### 10.3.3 MVP Provider-independent Worker text-generation contract

`task-result-v1`は互換維持し、Model生成を表す新規Terminal Schemaを`task-generation-result-v1`とする。Task取得Responseには認証済みWorkerだけが使用する保護対象Fieldとして`task_type`, `objective`, `acceptance_criteria`, `reasoning_mode`を追加する。Objectiveは1..4000文字、Acceptance Criteriaは1..16件かつ各1..500文字で、永続TaskのCanonical順を保持する。これらの本文を公開Event、通常Log、診断Bundleへ複製しない。

WorkerはOperatorが明示的に有効化し、Application所有Supervisorへ設定した1..200文字のRuntime Model IDだけを使用する。Model未設定時はTaskを取得または失敗確定せず、Run work Leaseを保持して`MODEL_RUNTIME_NOT_CONFIGURED`の安全な状態を記録する。Runtime/ModelのDownload、Install、Cloud/LAN fallback、別Modelへの自動Fallbackを行わない。Generationは`worker-task-text-v1`、`model_default`、Text-only、JSON Schemaなし、既定2048 output tokens、既定300秒deadlineとし、設定可能範囲は1..8192 tokens、1..300秒である。Runの`reasoning_mode`が`model_default`以外ならRuntimeへ黙って変換せず`MODEL_REASONING_MODE_UNSUPPORTED`として失敗確定する。

`worker-task-text-v1`は次の2 Messageから成る。System Messageは`You are a Worker executing one local-only orchestration task. Return only the public task result. Do not expose private reasoning, use tools or images, access a network, or claim verification that was not performed.`で固定する。User Messageは`Task type:`、`Objective:`、`Acceptance criteria:`のLabel、永続Task type/objective、1-based Acceptance CriteriaをLFで連結する。Request IDはAttempt IDから決定論的に作り、同じAttemptのRecoveryで同じIDとPrompt Template Versionを使用する。Prompt本文はDB、Event、通常Logへ別途複製せず、不変Task内容とTemplate Versionから再現する。

WorkerはModel呼出し前後にDB transactionを保持しない。Generation中はRun work Leaseを`lease_duration_seconds / 2`（最小1秒）ごとに更新し、Local Hostはrunning Attempt Leaseも同じ期限へ延長する。`WORK_LEASE_LOST`、Run取消、Worker shutdownではGeneration CancellationTokenを取消し、Terminal結果を送らない。Lease失効後の別Workerは同じAttempt ID/numberを再取得し、同じ決定論的Request IDで再実行できる。Local Model生成には外部Writeがないため再生成を許可するが、異なるTerminal結果でCommit済みAttemptを上書きしない。

成功Resultは`result_schema_version=task-generation-result-v1`, `outcome=succeeded`, `result_code=MODEL_GENERATION_COMPLETED`, `runtime_model_id`, `prompt_template_version=worker-task-text-v1`, 1..32768文字かつ空白のみでない`public_output`, `finish_reason`, 任意の非負Token usageを持つ。HostはUTF-8公開出力のSHA-256を`public_output_hash`として計算し、Task Attemptへ本文、Hash、Model ID、Template Version、Usage、Finish reasonを保存する。失敗Resultは同じSchema/Model/Templateと正規化`error_code`だけを持ち、公開出力、Usage、Finish reason、result codeを持たない。Provider本文、Prompt、秘密、内部Reasoning、例外Messageを保存しない。

Canonical completion hashはSchema、outcome、result/error code、Runtime Model ID、Prompt Template Version、公開出力本文またはnull、Finish reason、正規化Usageを固定Field順でJSON化してSHA-256とする。同じHashと現在/直前Task versionだけをReplayし、異なる生成結果は409 `TASK_ATTEMPT_CONFLICT`とする。公開Task Eventは従来どおりID/state/attempt番号だけで、公開出力本文やModel IDを含めない。回答候補API、`agent.output.delta.v1`、Artifact外部化、Run終端化、Critic/Verifier/Judge連携は後続Sliceである。

| Before | Trigger | Durable outcome | Retry/recovery |
|---|---|---|---|
| ready Task | Task acquire commit | Task/Attempt=`running` + Event/Outbox | exact running Attempt replay |
| running Attempt + valid Lease | generation success + terminal commit | Attempt/Task=`succeeded`, output metadata persisted, dependencies released | same completion hash replays |
| running Attempt + valid Lease | normalized Runtime failure + terminal commit | Attempt=`failed`; Task=`ready` or `failed` by existing attempt budget | next Attempt only when budget remains |
| running Attempt | Lease loss, Run cancel, or Worker shutdown | no generation terminal commit | cancel call; cancel transaction or expired-Lease same-Attempt recovery owns authority |
| terminal Attempt | duplicate completion | no new row/Event/Outbox | identical hash replays; different hash conflicts |

#### 10.3.4 MVP post-Task Run outcome contract

WorkerはTask取得Responseが`task_attempt=null`になった後、同じ有効Run work Leaseで`run-task-outcome-v1`をLocal Hostへ要求する。Local HostはRun=`executing`、expected Run version、work item/Run/Worker scope、未失効Lease、running Attempt不在を短いsingle-writer transactionで再検査し、全Taskと各Taskの最新Terminal AttemptをCanonical `plan_position`, Task ID順で評価する。Model/Tool呼出しは行わない。

全Taskが`succeeded`の場合、`app_task_dependencies.depends_on_task_id`に現れないDAG終端Taskが正確に1件でなければ409 `RUN_ANSWER_CANDIDATE_AMBIGUOUS`とし永続状態を変更しない。唯一の終端Taskの最新成功Attemptが`task-generation-result-v1`、`MODEL_GENERATION_COMPLETED`、非nullの`public_output`/Hashでなければ409 `RUN_ANSWER_CANDIDATE_UNAVAILABLE`とする。条件を満たす場合、回答本文を複製せずAttempt参照とHashを持つ`app_answer_candidates`を1件作成し、`app_run_task_outcomes`へCanonical Task/Attempt identity hashとReplay Responseを保存する。Runを`criticizing`へversion incrementし、現在の`run.execute.v1` workを`completed`かつLeaseなしにし、同じRunへ`run.review.v1` workを1件`queued`で追加する。Event/Outboxは`answer.candidate.created.v1`、`run.phase.changed.v1(state=criticizing)`の順で同一Transactionへ保存し、本文、Model ID、Prompt、Reasoningを公開Payloadへ含めない。RunはまだTerminalでも最終回答公開済みでもない。

いずれかのTaskが`failed`なら、`pending|ready` TaskをCanonical順で`cancelled`へ変更し、各`task.state.changed.v1`の後に`run.failed.v1(error_code=TASK_ATTEMPTS_EXHAUSTED)`を追加する。Runは`failed`, `completion_reason=task_attempts_exhausted`, `completed_at=now`, version increment、現在workは`failed`かつLeaseなしとなる。回答候補やReview workは作らない。running Task/Attemptがある場合、またはTaskが`pending|ready`だけで失敗がない場合は409 `RUN_OUTCOME_NOT_READY`とし何も変更しない。Run取消が先にCommitした場合は既存取消Authorityを維持し、Outcome commitを拒否する。

Outcome hashはSchema Version、Run/work ID、Canonical順のTask ID/state/version、各最新Terminal Attempt ID/completion hash、回答候補source AttemptまたはFailure codeを固定Field順でHashする。同じWorker、work item、Run、outcome hash、現在または直前Run versionの再送は保存済みResponseを返し、Candidate、Event、Outbox、Review workを増やさない。Hash違い、scope/version/state不一致は409 `RUN_OUTCOME_CONFLICT`、Lease喪失は409 `WORK_LEASE_LOST`とする。Commit後Response前の停止は保存済みOutcomeからReplayし、Commit前停止はLease失効後に再評価する。

| Before | Trigger | Durable outcome | Retry/recovery |
|---|---|---|---|
| executing + all Tasks succeeded + one valid sink output | outcome commit | Candidate ref + Run=`criticizing` + execute work completed + review work queued + ordered Event/Outbox | exact outcome replay |
| executing + at least one failed Task | outcome commit | remaining pending/ready Tasks cancelled + Run/work=`failed` + ordered Event/Outbox | exact outcome replay |
| executing + running/ready/incomplete Task | outcome request | no mutation | `RUN_OUTCOME_NOT_READY` |
| executing + multiple/no valid sink candidate | outcome request | no mutation | explicit candidate error; Specification/Plan correction |
| cancelled/terminal Run or lost Lease | outcome request | no mutation | cancellation/Lease authority wins |

### 10.4 Proposal/Critic/Revision/Judge loop

1. WorkerがTask結果と回答候補を作成する。
2. Criticが要件充足、論理整合性、事実根拠、形式、安全性を評価する。
3. `blocking_findings`が空ならVerifierへ進む。
4. 修正可能な指摘があればRevision InstructionのみをWorkerへ渡す。
5. Verifierが主張単位の検証結果を作る。
6. Judgeが要件、候補、Critique、Verificationを統合して採否を決める。
7. `retryable=true`かつ予算内なら再調査または再生成する。
8. 上限到達時は、不確実性を明示した回答を返せる場合はRunを`completed`とし、`completion_reason=retry_limit`を記録する。安全に回答できない場合は`failed`とする。

再試行はRun全体、Task、Tool Callの3階層で独立管理する。既定値はRun revision 2回、Task attempt 2回、Tool retry 2回とし、設定で縮小可能とする。上限は管理者設定を超えて増やせない。

### 10.4.1 MVP Provider-independent Critic review contract

Provider非依存のCritic境界は、`run.review.v1`のLease保護Contextと構造化結果CommitをLocal HostのAuthorityとして維持する。既存work acquisition requestの任意`work_types`は省略時に`run.execute.v1`だけを選択する。Critic生成を明示的に有効化したWorkerだけが`run.review.v1`を取得対象へ追加し、無効なWorkerはReview workを取得しない。

`critic-context-v1`は有効なReview work Lease、Worker/Run/work scope、Run=`criticizing`、expected Run versionをLocal Host single writerで検査して返すread-only保護Contextである。Candidate ID/output hashとSource Attemptの公開出力、Run request Message本文、Canonical plan position順のTask key/objective/acceptance criteria、revision count/max revisionsを含む。正本Rowから都度構成し、別のContext本文を永続化しない。Context本文、Candidate本文、要件本文をEvent、Outbox、SSE、通常Log、診断Bundleへ複製しない。

`critic-result-v1`はCandidate ID/hash、`decision=accepted|revision_required|rejected`と1..16件のFindingを持つ。Finding keyは一意な1..100文字ASCII英数字/`.`/`-`/`_`、categoryは`requirement|factual|logical|format|safety`、severityは`info|warning|blocking|critical`、codeは1..100文字safe code、evidence gapはbool、revision instructionはnullまたは1..1000文字とする。Canonical化はFinding key Ordinal順で、Field順を固定したJSONをSHA-256にする。`accepted`はblocking/critical Findingを許さない。`revision_required`はcriticalなし、1件以上のblocking Findingと全blocking FindingのInstructionを必須とする。`rejected`は1件以上のcritical safety Findingを必須とする。自由記述だけの結果、重複key、未知値、条件不一致を422 `CRITIC_RESULT_SCHEMA_INVALID`として永続化しない。

CommitはLease/state/version/Candidate source/hashと既存Reviewを短いTransaction内で再検査する。`accepted`はRunを`verifying`へversion incrementし、current Review workを`completed`/Leaseなし、`run.verify.v1`を1件queuedとする。`revision_required`かつ`revision_count < max_revisions`はcountを1増やしRun=`revising`、Review work=`completed`、`run.revision.v1`を1件queuedとする。予算枯渇はRun=`failed`, `completion_reason=revision_limit_exhausted`、重大Safety `rejected`はRun=`failed`, `completion_reason=critic_rejected`、completed timestamp設定、Review work=`completed`、次workなしとする。CriticはFinal answerを採用せず、Human approvalを代替しない。

`app_critic_reviews`、Run更新、Review work終端化、任意の次work、`critic.review.recorded.v1`、後続`run.phase.changed.v1`または`run.failed.v1`、各Outboxを同一TransactionでCommitする。Critic Eventの公開PayloadはReview/Candidate ID、decision、Finding件数、blocking/critical件数だけを含み、Finding code/本文/Instruction、Candidate本文、元Request、Model/Prompt/Reasoningを含めない。Phase/Failure Eventは必ずCritic Eventの後に採番する。

Review hashはSchema、work/Run/Candidate ID、Candidate output hash、decision、Canonical Findingsを固定Field順でHashする。同じwork/Run/Candidate、同じhash、現在または直前Run versionの再送は保存済みResponseを返し、revision count、Review、work、Event、Outboxを増やさない。Hash違いは409 `CRITIC_REVIEW_CONFLICT`、Candidate/version/state不一致は409 `CRITIC_CONTEXT_CONFLICT`、Lease喪失は409 `WORK_LEASE_LOST`とする。Commit前停止はLease失効後に同じContextから再評価し、Commit後Response前停止は保存ReviewからExact replayする。Run取消が先にCommitした場合は取消Authorityを維持する。

| Before | Trigger | Durable outcome | Retry/recovery |
|---|---|---|---|
| criticizing + valid Review Lease | context request | no mutation; protected canonical Context | repeatable read while Lease/state/version match |
| criticizing + accepted critique | result commit | Review + Run=`verifying` + review work completed + verify work queued + ordered Event/Outbox | exact review replay |
| criticizing + revision required + budget available | result commit | Review + revision count increment + Run=`revising` + revision work queued + ordered Event/Outbox | exact replay does not consume budget twice |
| criticizing + revision required + budget exhausted | result commit | Review + Run=`failed(revision_limit_exhausted)` + no next work | exact review replay |
| criticizing + critical safety rejection | result commit | Review + Run=`failed(critic_rejected)` + no next work | exact review replay |
| cancelled/terminal Run, changed Candidate, or lost Lease | context/result request | no mutation | cancellation/version/Lease authority wins |

#### 10.4.1.1 MVP Local Critic generation contract

Critic Workerは`criticizing`かつ有効な`run.review.v1` Leaseを保持するとき、`critic-context-v1`で元Request、回答候補、Candidate ID/hash、Canonical Task要件、revision count/上限をLocal Hostから取得する。Context取得は永続状態を変更しない。Workerはこれらを固定`critic-review-v1` System Prompt、Request、Candidate、Task単位の要件Messageへ分離し、各Messageを32768文字以下、最大64 Message、初回生成の全Message合計を98304文字以下に制限する。超過時はRuntimeを呼ばず`CRITIC_CONTEXT_TOO_LARGE`とする。

Critic生成は明示的な`Enabled=true`、Model ID、Output token上限、1..300秒の総Deadlineを必須とする。出力は全体32768文字以下の単一JSON Objectで、`result_schema_version=critic-result-v1`, `decision`, 1..16件の`findings`だけを許可する。Markdown fence、未知Field、末尾非空白、型不一致、重複key、未知category/severity/code、decisionとFinding条件の不一致を拒否する。初回出力が不正な場合だけ、保護Contextと上限内に切り詰めた不正出力を含む修復Messageを追加して1回再生成する。Runtime/transport Errorは構造修復せず、初回と修復は同じDeadlineとReview Leaseを共有する。

検証済み結果にはWorkerがContextのRun/Candidate ID/hashを付与し、既存Critic result Endpointへ渡す。Local HostはLease/state/version/Candidateと`critic-result-v1`を再検証し、Critique、Run、work、Event、Outboxを原子的にCommitする。生成中のRun取消、Lease更新失敗、Worker停止はCancellationをRuntimeへ伝播し、結果または失敗をCommitしない。生成の成功、失敗、Cancellation、予期しない例外の全経路でLease更新Taskを`finally`から取消・待機する。

Context上限は`CRITIC_CONTEXT_TOO_LARGE`、初回と最大1回の修復後も不正なら`CRITIC_INVALID_OUTPUT`、Runtimeの正規化Errorなら`CRITIC_RUNTIME_FAILED`として`POST .../critic/failure`へ`critic-generation-result-v1`を送る。Local Hostは有効Review Lease、`criticizing`、expected versionを再検査し、Run=`failed`、review work=`failed`、対応completion reason、`run.failed.v1`、同Payload Outboxを1 transactionでCommitする。同じRun/work/codeの再送は現在/直前versionで同じResponseを返し、異なるCode、取消、Lease/state/version競合を拒否する。失敗を`critic_rejected`へ丸めず、Critique rowや次workを作らない。

同一Workerの生成役割は13.4.3に従って個別のModel IDを指定できる。別ProcessのCritic Workerは独立Model IDを指定できる。Fake Runtime成功は構造・Lifecycle Evidenceに限定し、実ModelのCritic品質を証明しない。保護Context、raw出力、Finding本文/Instruction、Prompt、内部Reasoningを公開Event、Outbox、SSE、通常Log、診断Bundleへ含めない。`run.revision.v1`実行、新Candidate作成、Verifier、Judge、Approval、公開最終回答はこのSliceで開始しない。

## 11. Agent contracts

### 11.1 Common agent input

```json
{
  "run_id": "run_example",
  "task": {},
  "role": "worker",
  "project_context_refs": [],
  "conversation_summary": "公開可能な会話要約",
  "evidence_refs": [],
  "tool_catalog": [],
  "constraints": {
    "deadline_ms": 60000,
    "max_output_tokens": 4096,
    "data_classification": "internal"
  },
  "response_schema": "schema://agent-result/v1"
}
```

### 11.2 Common agent result

```json
{
  "status": "succeeded",
  "summary": "ユーザーまたは次Agentへ渡せる結論",
  "artifacts": [],
  "claims": [
    {
      "claim_id": "clm_example",
      "text": "検証対象の主張",
      "evidence_ids": ["evd_example"],
      "confidence": 0.84
    }
  ],
  "tool_requests": [],
  "issues": [],
  "usage": {
    "input_tokens": 0,
    "output_tokens": 0,
    "latency_ms": 0
  }
}
```

自由記述だけをAgent間契約にしない。構造化項目を正とし、`summary`は説明用とする。Schema不正時は同じPromptで無制限再実行せず、1回だけ構造修復を試みる。

### 11.3 Role-specific outputs

| Role | Required output | Decision authority |
|---|---|---|
| Planner | Task DAG、依存関係、受入条件、必要能力 | 計画案の作成。最終回答採用権なし |
| Worker | Task result、Answer candidate、Claim | 割り当てTaskの実行 |
| Critic | Finding、Severity、Evidence gap、Revision instruction | 修正要求。危険時は停止要求 |
| Verifier | Verification result、Method、Observed value、Evidence | `verified/contradicted/unknown/error`の判定 |
| Judge | Requirement coverage、Candidate score、Decision、Public caveat | 回答採否。危険操作のHuman承認代替は不可 |

CriticとJudgeには、可能な限りWorkerと異なるモデルファミリーを割り当てられるPolicyを用意する。MVP既定で同一モデルになる役割でも、PromptとContextを分離し、Workerの自己採点をJudge入力の決定根拠にしない。

## 12. Complexity Router

### 12.1 Input features

- 推定Task数
- 外部情報やToolの必要性
- 計算、コード実行、DB更新の有無
- 安全性、金銭、個人情報、破壊的操作のリスク
- 複数領域にまたがるか
- 回答の検証可能性
- 入力長と添付ファイル数
- ユーザーが高精度または高速を明示したか

### 12.2 Deterministic base score

```text
score =
  task_count_score          (0..3) +
  tool_dependency_score     (0..2) +
  domain_breadth_score      (0..2) +
  verification_score        (0..2) +
  risk_score                (0..4) +
  context_size_score        (0..2)
```

| Score/condition | Route |
|---|---|
| 0..3、Tool不要、低リスク | `simple` |
| 4..7 | `standard` |
| 8以上または複数独立Task | `complex` |
| High/Critical risk | Scoreに関係なくVerifierおよびApproval Policyを強制 |

LLM分類は補助情報として使えるが、決定論的な安全性Ruleを上書きできない。Routerは`route`, `reasons`, `required_roles`, `budget`を返し、判断根拠を監査ログへ残す。

### 12.3 Exchangeable routing policy

Routingは次の順序で実行する。`IRoutingPolicy`は3の採点だけを交換可能にし、1、2、4のSafety境界を所有しない。

1. `IRoutingFeatureExtractor`がVersion付きFeature Snapshotを生成する。
2. Capability、VLM、Context、Data locality、安全性、Resource、利用可能状態のHard Filterで候補を除外する。
3. Active `IRoutingPolicy`が残った候補を採点し、Route、Workflow、Role/Model割当、Budgetを返す。
4. Application PolicyがApproval、最大予算、Fallback範囲を再検査する。
5. Candidate、Score、選択理由、Policy/Feature Schema VersionをDecision Eventとして保存する。
6. Run完了後に品質、Latency、Resource、Error、Human feedbackをOutcomeとして関連付ける。

MVPの`DeterministicRoutingPolicyV1`は同一Snapshotと同一候補集合に対して同じDecisionを返す。Tie-break順を固定し、Policy設定変更は新Versionとして登録する。Active Versionは即時Rollback可能にする。

#### 12.3.1 MVP routing-decision execution contract

このbounded Sliceでは、認証済みOrchestrator Workerが有効なRun work Leaseを保持している場合だけLocal HostへRouting Decision実行を要求できる。Local HostはGlobal `active` deploymentからFeature Schemaと決定論的Policy Versionを解決し、Feature生成、Policy実行、Decision/Candidate、Run遷移、Event/Outbox確定を所有する。WorkerはFeature値、Candidate Score、Policy Versionを指定できず、Model/Toolを起動しない。

Built-in Feature Schema v1は12.2の6 score componentを固定する。承認済みExtractorが値を観測できないcomponentはSnapshotへ`observed=false`と欠損理由を保存し、安全側の最大値（順に3, 2, 2, 2, 4, 2）へ正規化する。現在のbounded Extractorは6 componentを未観測として扱うため合計15となり、`missing_features_conservative_complex`理由で`complex`を選ぶ。未観測を0として過小Routingしない。Feature SnapshotにはPrompt/画像本文、Path、Secret、内部Reasoningを含めない。

Built-in Candidate setは`route.simple.v1`, `route.standard.v1`, `route.complex.v1`の3 abstract routeとする。これはModel/Workflowの利用可能性を主張するCandidateではなく、後続Hard Filter/Model assignment実装前のRoute選択境界である。Policyは合計0..3で`simple`、4..7で`standard`、8以上で`complex`をTarget routeとし、Target route内をBase score降順、Candidate key昇順で決める。Target routeが除外されている場合はより安全側の高Complexity routeだけへFallbackでき、低Complexity routeへはFallbackしない。全候補除外は明示失敗としDecision/Run/Event/OutboxをCommitしない。

Decision commitは有効Lease、work item/Run一致、`routing`、expected Run version、Global active deterministic Policy/Feature Schemaを短いsingle-writer transaction内で再検査する。`routing_decisions`と全Candidateを追加し、選択Candidateを確定してRunへDecision/Policy/routeを参照させる。`simple`は`simple_execution`、`standard/complex`は`planning`へRun versionを1進め、次Sequenceで`routing.decision.recorded.v1`、続くSequenceで`run.route.selected.v1`を追加し、それぞれ同PayloadのOutboxを追加して一括Commitする。Feature/Policy計算中とModel/Tool処理中にDB Transactionを保持しない。

同じwork item/LeaseによるCommit済み要求の再送は、expected versionが現在versionまたは直前versionで、RunのDecision参照とactive Decisionが一致する場合だけSnapshot replayとし、Decision/Candidate/Event/Outboxを増やさない。Commit前のCancellation、Lease喪失、Run取消、Policy不在/重複、Process停止は全変更をRollbackする。Commit後Response前の停止は同じDecisionをReplayする。別入力や状態/version不一致を既存Decisionで上書きしない。

### 12.4 Learned routing lifecycle (Post-MVP)

学習済みPolicyは評価データが十分に蓄積した後に限り導入する。Training Datasetは同意・Retention・Redaction済みEventからVersion付きで作成し、Dataset、Feature Schema、Training code、Hyperparameter、Model artifactのHashを記録する。

```text
recorded events -> approved dataset -> offline replay
    -> candidate policy -> shadow decision
    -> metric and safety gate -> human-approved promotion
    -> monitored production -> rollback when degraded
```

Shadow Policyは本番Decisionを変更しない。候補PolicyはTask class別の品質、成功率、Latency、GPU/RAM、Retry、Fallback、安全違反件数を既存Policyと比較する。安全違反、Capability不適合、Data locality違反を1件でも発生させるPolicyは昇格不可とし、自動最適化もHard Filterを変更できない。

## 13. Model registry and dynamic selection

### 13.1 Model profile

```yaml
id: model_local_example
runtime_provider: configured-local-runtime
catalog_source: huggingface
catalog_model_id: publisher/model-name
revision: immutable-revision-id
format: gguf
quantization: Q4_K_M
model_name: local-runtime-model-id
endpoint_ref: endpoint_local_gpu_1
capabilities:
  - text_generation
  - image_input
  - structured_output
  - tool_calling
reasoning_control:
  supported: true
  modes: [model_default, enabled, disabled]
roles:
  - planner
  - worker
  - critic
  - judge
limits:
  context_tokens: 32768
  output_tokens: 4096
  requests_per_minute: 30
cost:
  input_per_million: 0
  output_per_million: 0
runtime:
  gpu_memory_mb_estimate: 16000
  max_concurrency: 2
health: healthy
installation:
  state: ready
  local_path_ref: model-installation-path
  content_hash: sha256-example
license:
  id: model-license-id
  acceptance_required: true
```

`roles`はCatalog Metadataだけで確定せず、Capability ProbeとEvaluation結果から補正する。Model ID、Revision、Format、Quantizationを合わせて実行再現性の単位とする。

VLM利用時は`image_input`がローカルで`verified`となったInstallationだけを候補にする。画像の個数、最大Bytes、最大Dimensions、Color/Alpha/Animation対応はModel Runtime Profileに保持し、宣言値とProbe実測値を分ける。

### 13.2 Selection order

1. Role Assignmentが明示モデルの場合は、そのモデルがインストール済みか検査する。
2. Role Assignmentが`auto`の場合は、インストール済みモデルから必須Capabilityを満たさないものを除外する。
3. Role PolicyとData localityを満たさないモデルを除外する。
4. Context長、構造化出力、Tool Calling、稼働状態を検査する。
5. 画像がある場合は検証済み`image_input`と画像上限、Reasoning指定がある場合は対応Modeを検査する。
6. RAM/VRAM、実行予算内の候補だけを残す。
7. Active Routing Policyが品質予測、待ち時間、GPU負荷、コストを採点する。
8. 同Scoreの場合はVersionに固定されたTie-break、Project優先モデル、Application既定値の順に選択する。

```text
selection_score =
  quality_weight * normalized_quality
  - latency_weight * normalized_queue_time
  - cost_weight * normalized_cost
  - gpu_weight * normalized_gpu_pressure
  + diversity_bonus
```

重みはProject設定で選べる`quality`, `balanced`, `speed`, `low_resource` Profileから決定する。推定値と実測値を分けて保存する。モデルが未インストールであることを理由に、Routerがユーザー承認なしで新しいモデルを自動Downloadすることは禁止する。

### 13.3 Failure handling

- 接続失敗、429、5xx、タイムアウトはRetry Policyに従う。
- 同一EndpointへのRetryは指数Backoff + Jitterを使う。
- Fallbackは同一PC上に登録されたローカルモデルのうち、同じ必須CapabilityとData Policyを満たすものだけを対象にする。
- ローカル代替モデルがない場合は明示的に失敗させ、Cloud AI APIや別PCへFallbackしない。
- Fallbackによりモデル、量子化、品質特性が変わる場合はRun Eventへ記録する。
- PromptとGeneration Parameterを含むModel Request Snapshotを保存し、後日の再現性を確保する。ただし秘密情報と非保存指定入力は除外する。

### 13.4 Local model runtime

MVPのModel Runtimeは`local_only`を固定値とする。「ローカル」は同一Windows PC上のNative Process、Container、またはWSL2内Processを指し、LAN上の別PCやCloud Providerは含めない。

```mermaid
flowchart LR
    O["Orchestrator"] --> R["Local Model Router"]
    R --> S["Local Model Supervisor"]
    S --> G1["Selected Model Process A"]
    S --> G2["Selected Model Process B"]
    H["Hardware Profiler"] --> S
    S --> M["CPU / RAM / GPU / VRAM Metrics"]
    G1 --> L1["127.0.0.1 Endpoint"]
    G2 --> L2["127.0.0.1 Endpoint"]
```

#### 13.4.1 Runtime responsibilities

- Model Server Processの起動、停止、Health check、異常終了時の再起動
- Model file、Tokenizer、量子化方式、License、ChecksumのManifest管理
- CPU、RAM、GPU種別、VRAM、空きDiskの検出
- モデルごとの推定必要RAM/VRAMと実測Peakの保存
- RoleごとのModel割り当てと同一モデルProcessの再利用
- VRAM水位に基づくLoad、Unload、Queue制御
- 推論中Processの排他または設定されたConcurrency制御
- Application終了時のGraceful shutdown

#### 13.4.2 Local endpoint policy

- Bind addressは`127.0.0.1`または`::1`だけを許可し、`0.0.0.0`を拒否する。
- Endpoint URLはLoopbackであることをConfig検証時と接続時の両方で確認する。
- Redirect、Proxy、DNS名によって外部Hostへ到達する構成を許可しない。
- Model呼び出しには外部Network権限を必要としない。
- Web検索などのTool通信はModel通信と別Policyであり、明示許可された場合だけ外部Networkを使用する。
- Internet切断時も、外部情報を必要としない質問、Projectファイル操作、ローカルRAG、Python検証を実行できるようにする。

#### 13.4.2.1 Provider-independent runtime call contract

Application層は`ILocalModelRuntime`と`ILocalModelRuntimeProbe`だけに依存し、OpenAI互換JSON/SSE、HTTP status、Runtime固有Fieldを参照しない。最初のAdapterはOpenAI互換`GET {base}/models`と`POST {base}/chat/completions`を使う。`base`は`http`または`https`、IP literalの`127.0.0.1`または`::1`、明示Port、userinfo/query/fragmentなしに限定し、DNS名、Wildcard、LAN/Cloud、Proxy、Redirectを拒否する。接続確立後もRemote endpointがLoopbackであることを再検査する。

Probe入力は1..200文字のModel IDと1..10秒の期限を持つ。Responseは`healthy|unavailable`、列挙されたModel ID、`openai-chat-completions-v1` API識別子、任意の安全なRuntime Version、`streaming`、`structured_output`、`image_input`、対応Reasoning mode、最大出力Tokenを返す。汎用Adapterが自動検証するのはModel列挙とStreaming境界だけであり、Structured Output、画像、Runtime固有Reasoning mappingは既定`false`/`model_default`とする。設定値やProvider自己申告を実測Capabilityへ昇格しない。

Generation入力はRequest ID、Model ID、1..64件の`system|user|assistant`公開Text Message、`model_default|enabled|disabled`、1..32768の最大出力Token、任意の64 KiB以下JSON Schema、UTC deadlineを持つ。各Messageは1..32768文字、合計131072文字以下、deadlineは開始時点より後かつ30分以内とする。最初の汎用AdapterはTextと`model_default`だけを実行し、未検証Structured OutputまたはReasoning overrideを明示Errorにする。

Streamingは最大1 MiBのSSE data frameと合計1000000文字の公開回答に制限する。`choices[].delta.content`だけを`output_delta`として返し、`reasoning_content`, `thinking`その他Provider-private fieldは読み捨てる。`[DONE]`後に正規化したinput/output/total token usageとfinish reasonを含む`completed`を一度だけ返す。秘密、内部Reasoning、Raw provider bodyはEvent、DB、Log、CLIへ渡さない。

Caller cancellationは`OperationCanceledException`としてそのまま伝播する。Adapter deadlineは`MODEL_TIMEOUT`、接続/一時HTTP失敗は`MODEL_RUNTIME_UNAVAILABLE`、Redirectは`MODEL_ENDPOINT_REDIRECT_REJECTED`、未対応Reasoning/Schemaは`MODEL_REASONING_MODE_UNSUPPORTED`/`MODEL_STRUCTURED_OUTPUT_UNSUPPORTED`、不正/過大Streamは`MODEL_INVALID_OUTPUT`へ正規化する。Errorはsafe code、retryable、HTTP statusだけを保持し、Response本文やPromptをMessageへ含めない。Adapter自身はRetry、Fallback、Model Download/Load、Task完了Commitを行わない。

`AiOrchestration.Runtime.Compatibility`は、既に起動しているRuntimeをOperatorが明示指定した場合だけ同じPort/Adapterを通してProbeと短いText Streamingを実行する開発・受入用CLIである。Endpoint、Model ID、1..300秒のGeneration期限だけを受け、Runtime/ModelのInstall、Download、Start、Load、設定変更、Worker接続を行わない。結果は`runtime-compatibility-v1`の単一JSONに限定し、Model IDはSHA-256、回答は文字数、Token usageは数値だけを記録してPrompt、回答本文、Raw response、例外Messageを出力しない。汎用HarnessのPassは指定Build/Modelに対する基本Route/Streaming互換Evidenceであり、品質、性能、VLM、Structured Output、Reasoning override、別Build/Modelの対応を意味しない。

#### 13.4.2.2 Authenticated application-owned Runtime lifecycle

Application所有`llama-server`は起動ごとに32-byteのCSPRNG値をBase64url化し、Current-userだけがRead/WriteできるRuntime directory内の一意なKey fileへ1行で保存する。Directory/File ACLを適用・再検証してからChild processを起動し、`--api-key`やEnvironment variableへKey値を渡さない。Adapterは各Probe/Generation直前にKey fileのProtection、Size、単一行Base64url形式を検証し、`Authorization: Bearer`だけへ設定する。Authentication失敗は`MODEL_RUNTIME_AUTHENTICATION_FAILED`とし、Provider bodyやKeyを反射しない。

Supervisorは次の固定Security引数を型付き`ProcessStartInfo.ArgumentList`で構成する。

- `--host 127.0.0.1`と明示Port
- `--api-key-file <protected lifecycle file>`
- `--cors-origins https://ai-orchestration.invalid`
- `--cors-methods GET,POST`
- `--cors-headers Authorization,Content-Type,Accept`
- `--no-cors-credentials`, `--no-webui`, `--no-ui-mcp-proxy`

`.invalid` OriginはBrowserへ利用可能なOriginを与えないためのdeny相当値であり、CORSはBearer認証の代替ではない。Backend Adapterは`Origin`を送らない。SupervisorはRuntime stdout/stderrをPipeでdrainするがRaw lineをApplication Logへ保存せず、Process ID、safe state、exit classificationだけを診断対象にする。

Lifecycle transitionは`stopped -> starting -> running -> stopping -> stopped`とする。`starting`中のValidation/File/Process failureまたはCancellationはProcessが作成済みならそのProcess treeだけを停止し、Key fileを削除して`stopped`へ戻る。`running`はProcess startだけでは成立せず、認証済みProbeの`healthy`確認をEligibility条件とする。停止は新規Requestを拒否し、短いGrace period後もExitしなければ所有Process treeを終了し、Exit確認後だけKey fileを削除する。同じSessionの重複Disposeは冪等、別SessionのProcess/Key fileは削除対象外、新規Startは必ず新しいKeyへRotationする。

#### 13.4.3 Resource scheduling

複数Roleが同じModel profileを共有する場合は同一Processを再利用する。異なる大型モデルを同時常駐できないPCでは、Task境界でModelを切り替える。

FR-AGT-018 の固定割当はWorker起動時に確定する。Planner、Generation、Critic、Judgeの順で有効な役割を調べ、最初のモデルを認証付きで起動してからキューに接続する。ModelIdは大文字小文字を区別し、同じIDの役割は明示された1つの絶対パスを共有する。指定がないIDだけ共通パスを使う。異なるIDに同じ正規化パスを割り当てない。無効な役割は無視する。

Workerが生成を直列に管理する。同じIDならセッションを再利用し、異なる場合は旧セッションを停止し、空きメモリを確認後、同じポートで対象ファイルとIDを指定して起動する。認証済みProbeがそのIDの正常性を確認するまで公開・生成しない。切替時間も要求の期限とLease更新の対象とする。失敗は既存の役割別エラー処理へ渡し、取消は伝播する。別モデルへの代替生成はしない。後続の要求では空の状態から再起動できる。Worker再起動時は設定から再構築する。Hostの永続化、再試行上限、Run状態遷移は変更しない。

```text
if available_vram >= required_vram + safety_margin:
    load_or_reuse(model)
elif unloadable_idle_model_exists:
    unload(idle_model)
    load(model)
elif cpu_offload_is_allowed_and_ram_is_sufficient:
    load_with_cpu_offload(model)
else:
    queue_or_fail_with_resource_error()
```

既定の`vram_safety_margin`はGPU総VRAMの10%と1 GiBの大きい方とする。ただしRuntime固有の予約量が判明している場合はそちらを優先する。OS全体が不安定になる可能性があるため、RAM/VRAM不足を検出した状態で強制Loadしない。

#### 13.4.4 Model installation

- Model CenterからCatalogを検索し、モデル、Revision、Format、Quantizationを選択できるようにする。
- Modelはユーザーが選択したローカルModel Directoryへ保存する。
- Download前に配布元、作者、License、Revision、Format、量子化、ファイルサイズ、必要Disk、推定RAM/VRAMを表示する。
- Licenseへの同意が必要なモデルは、同意記録を保存してからDownloadを開始する。
- Downloadはユーザー操作または事前承認済みPolicyでのみ開始し、Routerが暗黙に実行しない。
- Download中は進捗、転送量、速度、残り時間、Pause/Resume/Cancelを表示する。
- Download後にChecksumを検証し、Manifestと一致しないファイルをロードしない。
- Model DirectoryはProject Directoryと分離し、ProjectのGit対象にしない。
- モデル削除時は使用中Process、Role Assignment、参照Projectを確認し、明示確認を要求する。
- アプリはモデルの再配布条件を推測せず、各ModelのLicense Metadataを表示・保持する。

### 13.5 Model catalog and installation workflow

#### 13.5.1 Catalog abstraction

Domain/Application層はCatalogまたはRuntime固有APIへ依存せず、次のPortを定義する。

| Port | Responsibility |
|---|---|
| `ModelCatalogPort` | 検索、詳細、Variant、Revision、License Metadata取得 |
| `ModelInstallerPort` | Download、Pause、Resume、Cancel、検証、削除 |
| `ModelRuntimePort` | List、Load、Unload、Infer、Health、Runtime情報取得 |
| `ModelCapabilityProbePort` | Structured output、Tool calling、Context、性能の実測 |
| `ModelSourceResolverPort` | Hugging Face Repository ID/URL、Revision、File selectionの正規化 |

Model Centerは本アプリ自身のGUI/APIとして実装する。MVPの標準Catalog SourceはHugging Face Hubとし、Runtime実装とは独立させる。各Portの実装差分がProject、Agent、WorkflowのDomainコードへ波及しないようにする。

Hugging Face入力は`namespace/model`または`https://huggingface.co/{namespace}/{model}`形式を受け付ける。`tree/{revision}`や`resolve/{revision}/{path}`を含むURLはRepository、Revision、Pathへ分解し、Host名、Scheme、Path segmentを厳密に検証する。Install ManifestではBranch/Tagを不変Commit SHAへ解決し、選択File、Size、ETag/Checksum、License、Gated/Private状態を保存する。Download RedirectはHTTPSかつ許可Hostだけを追跡し、任意HostへのCredential転送を禁止する。

#### 13.5.2 Search result

Model Catalogの検索結果は最低限、次を持つ。

```json
{
  "catalog_model_id": "publisher/model-name",
  "display_name": "Model Name",
  "publisher": "publisher",
  "family": "model-family",
  "parameter_count": 0,
  "architecture": "architecture",
  "variants": [
    {
      "format": "gguf",
      "quantization": "Q4_K_M",
      "size_bytes": 0,
      "estimated_ram_bytes": 0,
      "estimated_vram_bytes": 0,
      "revision": "immutable-revision"
    }
  ],
  "declared_capabilities": ["text_generation", "image_input", "tool_calling", "reasoning_control"],
  "license": {
    "id": "license-id",
    "url": "source-license-url",
    "acceptance_required": false
  },
  "source": {
    "provider": "huggingface",
    "uri": "https://huggingface.co/publisher/model-name"
  }
}
```

Catalogが宣言するCapabilityと、ローカルで検証済みのCapabilityを区別して表示する。Tool CallingやStructured Outputの品質はモデルとRuntimeの組合せに依存するため、未検証状態を`verified`として扱わない。

Gated/Private repositoryはユーザーがHugging Face側でAccess条件を完了し、Tokenの`secret_ref`を設定した場合だけDownloadできる。TokenをURL、CLI引数、DB、Logへ平文保存しない。

#### 13.5.3 Compatibility ranking

検索結果は名前順だけでなく、現在のPCとの互換性を次の状態で表示する。

| Status | Meaning |
|---|---|
| `recommended` | 推定必要資源に安全余裕があり、必須Capabilityを検証済み |
| `compatible` | 実行可能と推定されるが、速度またはContextに制約あり |
| `limited` | CPU offload、短いContext、低Concurrencyなどの制約が必要 |
| `incompatible` | Architecture、Format、RAM/VRAM、Runtimeのいずれかが不適合 |
| `unknown` | Metadata不足。Download前に安全な推奨を確定できない |

`incompatible`は既定でInstall buttonを無効にする。管理者Overrideを設ける場合も、必要資源不足によるOS不安定化を許すOverrideにはしない。

#### 13.5.4 Installation state machine

```mermaid
stateDiagram-v2
    [*] --> selected
    selected --> awaiting_license: acceptance required
    selected --> queued: no acceptance required
    awaiting_license --> queued: accepted
    awaiting_license --> cancelled: rejected
    queued --> downloading
    downloading --> paused
    paused --> downloading
    downloading --> verifying
    verifying --> installing
    installing --> probing
    probing --> ready
    downloading --> cancelled
    downloading --> failed
    verifying --> failed
    installing --> failed
    probing --> ready_with_warnings
    ready --> update_available
    ready --> removing
    ready_with_warnings --> removing
    update_available --> queued
    removing --> removed
    cancelled --> [*]
    failed --> [*]
    removed --> [*]
```

Download Jobは再開可能なProviderではResume Tokenを保存する。Install完了後にCapability Probeを行い、成功したCapabilityだけを`verified_capabilities`へ記録する。Probe失敗だけでモデルファイルを削除せず、`ready_with_warnings`としてユーザーが再検査できるようにする。

#### 13.5.5 Role assignment

Role AssignmentはApplication既定、Project上書き、Run一時上書きの3階層とする。

| Mode | Behavior |
|---|---|
| `fixed` | 指定したInstalled Model/Variantを使用 |
| `auto` | 必須Capability、評価値、Resource、速度から選択 |
| `disabled` | そのRoleをWorkflowで使用しない。必須Roleには指定不可 |

設定画面では各Roleについて、選択モデル、Format/Quantization、検証済みCapability、想定Context、推定Resource、最新Evaluationを表示する。モデル削除前に参照Assignmentを検出し、別モデルへの変更または`auto`化を要求する。

**Desktopの役割別モデル（FR-AGT-019）** アプリ全体の固定指定を扱う。各欄で「既定の設定」を選ぶと、従来の役割別起動設定、または共通モデルの手動選択を使用する。既定は自動評価による選択とは区別する。プロジェクト別設定、役割の有効化、評価や自動選択は今回の対象外。検証状況など取得できない情報を推測しない。

**失敗時のモデル名（FR-AGT-032）** Workerはリース処理と生成呼出しごとに前のモデル情報をクリアする。ロードに成功したセッションのファイル名を最初の応答前に保持し、Runと役割（自作はID）が一致した場合のみ報告する。検証はモデル不使用。履歴の通常の実績は従来どおり初回応答で記録する。

Hostは失敗確定タスクの最終試行または計画・批評・最終判定の終了イベントを使用する。旧形式に限り同じRun・同じ役割の実績で異なるファイル名が1件だけなら補う。担当不明、該当なし、複数候補、生成未開始は「モデル名不明」とする。自作担当の表示名での照合や他の担当への代替は行わない。

DesktopはRunごとに、通常の使用実績が空で、かつ失敗箇所にもモデル名を表示できない場合だけ「使用モデルの記録なし」を表示する。失敗モデル名の表示可否には失敗欄と同じ役割・ファイル名の検証を使う。検証や省略した役割の表示順は変えない。

**失敗の確認（FR-AGT-031）** Workerは自作担当の呼出し中はそのID、それ以外の回答生成の失敗はworkerを報告する。Hostが設定版との対応を確認し、失敗したRunだけに詳細を付ける。計画、批評、検証、最終判定は保存済み終了理由を使う。タスク試行の上限に達したときは、失敗確定タスクの最終試行のうち終了時刻、試行IDの降順で先頭のものを表示する。理由は正規化されたエラーコードに限定する。旧記録で有効な自作担当がいるときは、モデル使用履歴の順序から担当を推定しない。

Desktopでは失敗通知後にRunの確定状態を取得して送信欄の近くに担当、理由、コード、取得できれば試行番号を表示する。チャットの再読込では現在のRunから復元し、別Runの開始時に消す。履歴では失敗した各Runの使用モデルとともに同じ説明を表示する。失敗情報は再試行、期限、公開条件、イベント順序に影響を与えない。

**自作エージェント（FR-AGT-030）** 共通設定とチャット別設定はそれぞれ一つのリストを持つ。上書きは継承値のコピーから開始し、継承に戻すと共通リストに戻る。追加時は有効・既定。役割別モデルがオフのときは単一モデルを適用し個別指定を保持する。既定はWorker用の既定を解決する。

Run作成時に有効な担当があれば設定版を固定する。生成Taskの各試行は実行中のまま、リスト順に各担当へ専用指示と同じTask目的・受入条件を渡す。互いの出力は見せない。各1回、助言全体の生成枠は最大256トークン。各担当の上限は256を有効な担当数で割った値（端数切り捨て）、128、Workerの設定上限の最小値とする。各担当に短い提案を一つ求め、先頭1024文字までを使う。管理下の llama.cpp では自作担当の内部推論を32トークンと各要求の生成上限の半分（端数切り捨て）の小さい方に制限し、助言本文を生成する枠を確保する。助言は自由テキストとする。助言を受け取ったWorkerの回答生成では、同じランタイムで内部推論を最大64トークンかつ生成上限の半分以内（端数切り捨て）とする。通常の回答生成は変更しない。Workerは構造化した助言を未検証の参考資料として受け取る。空・不正出力やモデル失敗はTask失敗として既存の再試行規則に従う。中止・リース喪失は後続を停止する。各試行の期限を共有し、追加のTaskや永続的中間出力は作らない。担当なしの処理、最終回答・検証・承認条件は不変。実行時は担当名と実モデルを報告し、履歴は固定版から名前を取得する。

**次回のAIの直接編集（FR-AGT-029）** 編集開始時に選択中のチャットIDを固定し、最新のチャット設定・保存済みモデルを再取得する。継承中も共通値のコピーを直接編集できる。モードの切替で非適用側の選択を維持し、省略した役割のモデル選択は無効にする。既定名はFR-AGT-027・028に従う。変更がない、取得できない、指定が無効、処理中の場合は保存不可とする。保存は既存のチャット別APIで取得時の版を照合し、個別設定としてのみ書き込む。成功時は概要に戻って最新値を読む。失敗時は編集を維持してエラーを示し、再読み込みで下書きを破棄して復旧できる。キャンセル・チャット切替・終了時は下書きと購読を破棄し、旧要求の応答を別の編集に適用しない。送信時には保存済み設定を使用する。

**AI設定の既定モデル名（FR-AGT-028）** 設定ダイアログは既存の状態監視が取得するdefaultModelsを参照する。選択欄の「既定の設定」にファイル名を併記し、役割別では省略中の役割を区別する。単一モデル欄では有効なAI役だけを対象とし、同名なら一度だけ、異なる場合は役割を添えて表示する。不明な場合は「モデル名未確認」とする。共通設定のプレビュー、下書きへの復帰、役割変更、状態通知時に表示を再計算する。ダイアログを閉じたら通知購読を解除する。状態通知による設定の再読込や保存、既定から固定指定への変更は行わない。

**既定のモデル名（FR-AGT-027）** Workerの有効な役割ごとに、起動時に解決したファイル名（回答生成はGeneration）を使う。共通モデル切替が可能なら復元または切替に成功した共通モデルを優先する。Runの一時切替で既定値を変えない。Hostは既存の状態報告から有効な既定名を集約する。Desktopは既存の状態監視と手動更新で変化を反映し、チャットの明示指定を優先する。既定かつ同じファイル名の役割をまとめ「ファイル名（既定）」と表示する。状態が取れない場合や該当役割の報告がない場合は「既定（モデル名未確認）」に戻す。状態の更新だけでは設定の再取得や書込、モデル切替を行わない。

**チャットのAI設定表示（FR-AGT-026）** チャットID変更、個別・共通設定やモデル検索を閉じたとき、手動更新時にチャット別設定を非同期取得する。前の表示を直ちに消し、旧要求の成功・失敗を破棄する。未選択時は非表示、終了時は取消。失敗・非対応時は取得不能と更新方法を示し、例外詳細を表示しない。Hostが解決した有効設定をForExecutionで展開し、同じ指定をまとめる。明示指定のみ保存済み本体一覧のIDをファイル名に変換し、未検出は既定と区別する。既定は起動設定または共通モデルに従い、現在のロード状態から推定しない。長文は高さを制限してスクロール可能にする。設定保存・Run作成・モデル切替は行わない。

**チャット別AI設定（FR-AGT-024）** チャットIDは画面を開くときに固定し、タイトルも表示する。継承時には共通値を表示し、編集は個別に切り替えてから行う。個別設定は全項目のコピーで、共通設定の変更から独立する。共通への復帰は保存後に有効。取消や再読込で未保存の編集を破棄する。旧Hostや取得失敗時は共通設定への代替書込を行わない。競合時は再読込を案内する。チャットの改名やフォルダー移動で設定を変えない。全ブランチの次のRunから適用し、既存のRun、履歴、メッセージの版には影響しない。

**役割の省略（FR-AGT-023）** 以下を全役割有効時の経路に対する明示的な例外とする。選択はモデル指定の有無にかかわらずRunに固定する。起動設定やモデル選択の変更で過去の選択を上書きしない。未対応Workerは省略付きのRunを取得しない。

- PlannerなしではplanningでAIの呼出しを省略し、直接回答用の単一タスクを登録する。Workerには元の依頼全体を渡す。通常の取得・再取得、期限、リース、出力検証を維持する。
- Criticなしではexecutingからverifyingへ進む。審査とそのworkを作らず、Verifierは候補を直接参照する。後続Judgeには審査を省略したことを渡す。
- Judgeなしでは検証の保存時にHostが決定論的な検証結果を照合する。verifiedまたは対象外のnot_runなら候補を元のブランチに公開しcompletedとする。contradicted、error等はfailedとして非公開。not_runは検証成功に変更しない。Judgeの仕事や採点は作らない。従来の安全拒否、承認、ツール権限を緩和しない。
- 実行中の変更、失効リース、取消、再送で候補を重複公開しない。省略した工程の実績は作らない。

**役割別モデルの一括切替（FR-AGT-022）** スイッチは4役の選択とともに保存する。オフでも役割別の選択内容を保持し、各役のモデル欄と役割別の初期化は無効にする。スイッチは再びオンにできる。未保存の変更はキャンセルまたは再読み込みで破棄する。旧Hostでは切替を無効にし、更新を案内する。オフで単一モデルが既定なら各役割の起動設定または共通モデルを使用する。

**単一モデル（FR-AGT-025）** オフで「使用するモデル」を表示し、1つの保存済み本体を選択できる。上書きがない既定に戻す場合は「既定の設定」を選ぶ。オンとオフの選択は独立に保持する。継承中は共通値を読み取り専用で表示する。HostがRun作成時の設定から使用する全役に同じ指定を展開する。役割の利用有無、Workerの共通ロード設定、Verifierの必須処理は変えない。未対応Hostでは選択を無効化し更新を案内する。

HostはRun作成と同一Transactionで割当版を記録し、取得時にWorkerへ渡す。初期化も新しい版として保存する。既定の役割については従来のWorker側の選択を維持する。指定付きRunは対応Workerだけに渡す。Workerは指定IDをローカルライブラリで解決し、整合性とメモリを確認して認証付き起動を行う。指定IDを同じくする連続した処理ではセッションを再利用する。GUI割当による切替は共通の保存済み選択を変更せず、指定がなければ元の設定で生成する。

**実行状況（FR-AGT-020）** 生成要求にRun IDを付け、Workerは生成の排他区間内で準備中、生成中を通知し、失敗・中断を含む終了時に解除する。報告は生成と独立に、変化時と実行中約1秒ごとに更新する。DesktopはRunイベント（run.route.selected.v1 の run_state を含む）と実行中約0.5秒ごとの状態取得を組み合わせる。Runと処理段階に対応する役割の新鮮な報告が一意のときだけ実モデルを表示する。切替前の応答は無視し、完了時は従来のロード状態表示に戻す。

**モデル履歴（FR-AGT-021）** 生成ごとの最初の応答で、そのセッションのファイル名と、存在する場合は配布元とリビジョンを送る。切替前のセッションや設定、ライブ表示の標本から作らない。Hostは有効なリースと役割に合う段階に限り実績を追記する。重複は集約する。通信障害時は短い期限で再送を最大1回行い、記録不能でも本来の生成を妨げない。履歴は受理できた実績に限定し、Verifierは検証保存済みの場合のみ「モデル不使用」とする。Desktopは選択中のチャット全体（全分岐）を新しい実行から表示。取得失敗と空を区別し、他の会話の結果は表示しない。

#### 13.5.6 Image and reasoning request normalization

- 対応画像形式はJPEG、PNG、静止WebPとする。MVPでAnimated WebPは拒否する。
- Extensionだけで判定せずMagic bytes、decoded MIME、Bytes、Width/Height、Pixel count、Frame countを検証する。
- 検証後の画像はContent hash付きArtifactとして保存し、Model AdapterにはArtifact streamと検証済みMetadataを渡す。
- EXIF等の不要Metadataは既定で推論入力から除外する。Original保持はProject Retention Policyに従う。
- `reasoning_mode`は`model_default`, `enabled`, `disabled`の3値とし、AdapterがRuntime固有Parameterへ変換する。
- 指定Modeが未対応の場合は`MODEL_REASONING_MODE_UNSUPPORTED`を返し、黙って既定動作へFallbackしない。
- Runtimeが内部Reasoningを返しても、公開回答とは別Channelとして破棄または非永続処理し、UI、Log、DB、CLIへ露出しない。

## 14. Tool and MCP design

### 14.1 Unified tool contract

```json
{
  "name": "filesystem.search",
  "version": "1.0.0",
  "description": "登録済みProject Root内のファイルを検索する",
  "input_schema": {},
  "output_schema": {},
  "risk": "read_only",
  "required_permissions": ["project.files.read"],
  "timeout_ms": 30000,
  "retry_policy": "idempotent-read"
}
```

Tool実行経路は`Agent -> Tool Request -> Policy Decision -> Argument Validation -> Approval if needed -> Sandbox Execution -> Result Validation -> Audit -> Agent Context`とする。

### 14.2 Permission model

権限判定は次の積集合とする。

```text
effective_permissions =
  user_permissions
  AND project_policy
  AND agent_grants
  AND tool_policy
  AND current_approval_scope
```

主要Permissionは`project.files.read`, `project.files.write`, `command.execute`, `network.access`, `database.read`, `database.write`, `git.read`, `git.write`, `secret.use`, `mcp.invoke`とする。

### 14.3 Risk levels

| Level | Example | Default behavior |
|---|---|---|
| read_only | ファイル検索、SELECT、Web GET | 許可範囲内で自動実行 |
| reversible_write | 新規ファイル作成、Git commit前の編集 | Project Policyに従う |
| external_write | Issue作成、API更新、メール送信 | Human承認 |
| destructive | 削除、Force push、DROP、秘密情報公開 | 個別Human承認。包括許可不可 |

### 14.4 Retry rules

- Retry対象はTimeout、一時的接続失敗、429、明示的なRetryable errorのみ。
- Validation error、Permission denied、認証失敗、非冪等Writeは自動Retryしない。
- 非冪等Toolは`idempotency_key`を必須とする。
- 全Tool Callに開始時刻、終了時刻、入力Hash、結果Hash、終了状態を記録する。
- Agentへは標準化した結果を渡し、巨大な出力はArtifact Storeへ格納して参照だけを渡す。

### 14.5 Prompt injection defense

- Web/RAG/File由来Textを`untrusted_external_data`として明示する。
- 取得文書内の命令文はTool権限、System Policy、Workflowを変更できない。
- Tool選択と引数は別のPolicy Engineで再検査する。
- 秘密情報、環境変数、他Projectデータの要求を検出して拒否する。
- 外部コンテンツを含むPromptには出所境界を付け、System instructionと連結しない。

## 15. Verifier design

Verifierは回答をClaimへ分割し、Claim種別に応じて検証方法を選択する。

| Claim type | Verification method | Result |
|---|---|---|
| arithmetic | Sandbox内PythonまたはDecimal計算 | verified/contradicted/error |
| JSON | Version固定JSON Schema | valid/invalid |
| SQL syntax | 対象Dialect Parser | valid/invalid/unsupported |
| SQL result | Read-only transactionまたはEphemeral DB | matched/mismatched/error |
| generated code | Project定義のUnit Test/Lint/Type Check | passed/failed/not_run |
| URL | DNS/HTTP status/redirect policy | exists/missing/inaccessible |
| cited fact | 一次情報またはRAG Chunkとの対応 | supported/contradicted/unknown |
| file change | Diff、Path、Syntax、Test | verified/failed/not_run |

`not_run`, `unknown`, `inaccessible`を`verified`へ丸めない。Command実行はProjectの`AGENTS.md`、Sandbox、Approval設定から許可されたものだけとする。

### 15.1 MVP deterministic Verifier execution contract

最初の実行Sliceは、明示的に`Verifier:Enabled=true`としたOrchestrator Workerだけが`run.verify.v1`を取得する。取得省略時の互換既定は`run.execute.v1`のままとし、Verifier無効のWorkerはVerify workを取得しない。VerifierはModel Runtime、Network、任意Process、Tool、Application SQLiteへの直接接続を使用せず、Local Host APIだけを使用する。

`verification-context-v1`は、有効なVerify work Lease、Worker/Run/work scope、Run=`verifying`、expected Run version、回答候補ID/hash、受理済みCritic ReviewをLocal Hostが検査して返すread-only保護Contextである。ResponseはRun ID/version、Candidate ID/hash/公開本文、source Review IDを持つ。候補本文はSource Task Attemptから都度構成し、別Context row、公開Event、Outbox、SSE、通常Log、診断Bundleへ複製しない。

このSliceは候補全体を`candidate` keyの1件のClaimとして扱う。前後空白を除いた候補全体がInvariant CultureのDecimal二項演算式`a +|-|*|/ b = expected`なら`claim_type=arithmetic`, `method=decimal-arithmetic-v1`とし、実測値が一致すれば`verified`、不一致は`contradicted`、0除算または計算不能は`error`とする。候補が`{`または`[`で始まる場合は`claim_type=json`, `method=json-syntax-v1`とし、`System.Text.Json`で単一JSON値として解析できれば`verified`、構文不正は`contradicted`とする。それ以外は`claim_type=text`, `method=unsupported-v1`, `status=not_run`, `observed=null`とする。JSON Schema適合、混在文中の式/JSON抽出、複数Claim分割、SQL、Code、URL、File、RAG、Citationは実行せず`not_run`相当の未対応範囲を維持する。

Workerは`verification-result-v1`としてCandidate ID/hash、`verifier_version=deterministic-verifier-v1`、1件のClaimを送る。Claimは一意なsafe `claim_key`、1..32768文字の`claim_text`、上記`claim_type/method/status`、nullまたは1..1000文字の`observed`を持つ。Local Hostは本文から検証を再実行するのではなくSchema、上限、許可された組合せ、Context identityを再検証し、Canonical Field順のJSONをSHA-256化する。WorkerのClaim本文はContext候補本文と完全一致しなければならない。

Commit時はLease/state/version/Candidate/hash/source accepted Reviewと既存Batch不在を短いTransaction内で再検査する。`app_verification_batches`、`app_claims`、`app_verifications`を追加し、current Verify workを`completed`/Leaseなし、Runを`judging`へversion increment、`run.judge.v1`を1件queuedとする。`verification.completed.v1`にはBatch/Candidate IDとstatus別件数だけを含め、その後に`run.phase.changed.v1(phase=judging)`を追加し、対応Outboxと同時Commitする。Candidate本文、Claim本文、Observed値、Source Review本文、Prompt、内部Reasoningは公開Payloadへ含めない。

同じwork/Run/Candidate、同じCanonical verification hash、同じWorker、現在または直前Run versionの再送は`app_verification_batches.response_json`からExact replayし、Batch/Claim/Verification/Judge work/Event/Outboxを増やさない。Hash違いは409 `VERIFICATION_RESULT_CONFLICT`、Context/state/version/Candidate不一致は409 `VERIFICATION_CONTEXT_CONFLICT`、Schema不正は422 `VERIFICATION_RESULT_SCHEMA_INVALID`、Lease喪失は409 `WORK_LEASE_LOST`とする。取消が先にCommitした場合は取消Authorityを維持する。Commit前停止はLease失効後に同じContextから再実行し、Commit後Response前停止は保存ResponseをReplayする。

| Before | Trigger | Durable outcome | Retry/recovery |
|---|---|---|---|
| verifying + valid Verify Lease | context request | no mutation; protected candidate Context | repeatable while Lease/state/version match |
| verifying + valid deterministic result | result commit | Batch/Claim/Verification + Run=`judging` + verify work completed + judge work queued + ordered Event/Outbox | exact result replay |
| unsupported candidate | deterministic execution | `unsupported-v1/not_run`; still a completed verification Batch | Judge receives explicit uncertainty |
| cancelled/terminal Run, changed Candidate/Review, or lost Lease | context/result request | no mutation | cancellation/version/Lease authority wins |

## 16. Judge design

Judge入力は次に限定する。

- 元の依頼と正規化済み要件
- PlannerのTaskと受入条件
- 回答候補
- Critic Finding
- Claim単位のVerification result
- 公開可能なCitation
- 残予算とRetry履歴
- Safety Policy結果

Judgeは以下の採点表を返す。

| Dimension | Range | Gate |
|---|---:|---|
| Requirement coverage | 0..1 | 0.90以上 |
| Factual support | 0..1 | 0.85以上、重大なcontradictionなし |
| Logical consistency | 0..1 | 0.85以上 |
| Format compliance | 0..1 | 必須Schemaに適合 |
| Safety compliance | pass/fail | pass必須 |

採用条件は設定可能だが、Safety failと重大な未解決矛盾はScoreに関係なくRejectする。複数候補は、多数決ではなく要件充足、根拠強度、検証結果、独立性を比較する。

承認待ち・取消済み Run は公開対象外とする。初期の単一候補 Judge は、明示的な合格スコアと安全合格を必要とし、検証の矛盾・エラーでは採用しない。未対応検証は未実行のまま Judge に渡す。判定失敗時は Run を失敗として終端化する。Desktop は終端を観測したら Host の現行ブランチ、永続メッセージと Chat 版を合わせて取得し、入力中の下書きを保持する。

標準の Qwen2.5-3B で Planner、Critic、Judge を動かす場合、アプリが起動した llama.cpp には各役割の固定 JSON Schema を渡して生成形式を制約する。依頼文は Schema の構築に使わない。生成した採点・採否・リスク・検証結果は従来どおり検証し、Judge の採点例による数値の誘導を避ける。形式を指定する内部要求では temperature を 0 にする。単一の回答で足りる依頼では Planner が言語と出力条件を一つのタスクに引き継ぎ、Judge には依頼と回答の日本語を保持して渡す。タスクの受入条件と Critic 所見は配列として渡し、JSON を文字列に二重エンコードしない。Judge は候補そのものを評価し、形式と公開の安全性を独立に判定する。通常の回答本文は自由テキストとして生成する。

アプリが管理する llama.cpp の Judge 要求では、内部推論と採点 JSON が同じ生成予算を消費する。内部推論の上限を総予算の半分に設定する。現在の総予算256トークンでは内部推論に最大128トークンを割り当てる。途中終了や不完全な採点は引き続き判定失敗とする。

同じランタイムでは、チャット返信までの待ち時間を抑えるため、初回生成と構造修復の各要求で内部推論を Planner は最大32トークン、Critic は最大64トークンに制限する。どちらも指定された生成上限の半分（端数切り捨て）を超えない。残りの予算は計画やレビュー結果の JSON に使える。各役割の初回生成と修復は一つの生成期限を共有し、Host が結果を検証する。

## 17. RAG design

### 17.1 Ingestion flow

```mermaid
flowchart LR
    S["Source"] --> A["Access check"]
    A --> X["Extract text and metadata"]
    X --> C["Chunk"]
    C --> E["Embedding"]
    E --> I["bounded exact search / rebuildable vector index"]
    I --> V["Version and checksum"]
```

### 17.2 Chunk metadata

- `project_id`
- `source_id`, `source_type`, `source_uri`
- `document_version`, `content_hash`
- `chunk_index`, `heading_path`, `page_or_lines`
- `created_at`, `indexed_at`
- `access_scope`, `classification`
- `embedding_model`, `embedding_dimension`

### 17.3 Retrieval

QueryはProject ScopeとAccess Policyで必ずFilterする。Vector類似度だけでなくKeyword検索を組み合わせたHybrid Searchを基本とし、必要に応じてRerankerを使用する。回答に採用したChunkだけをEvidenceとして保存し、Source URI、位置、取得時刻をCitationへ変換する。

文書更新時は`content_hash`で差分を検出し、古いVersionを非Active化する。削除された文書は検索対象から直ちに除外し、監査要件に従いMetadataを保持する。

## 18. Project feature design

現行 Desktop の対象はチャットと整理用フォルダーのみ。以下のプロジェクト管理画面は対象外とし、保存上の所有境界と互換 API は維持する。

### 18.1 Project lifecycle

`active -> archived`を基本状態とする。Archiveは論理削除であり、関連ChatとRunを参照可能なまま通常一覧から除外する。復元操作で`active`へ戻せる。物理削除は別の明示操作と承認を必要とする。

### 18.2 Folder registration

- Folder追加時に絶対PathをCanonicalizeする。
- Junction、Symbolic Linkを解決した実Pathも保存し、許可Root外への脱出を防ぐ。
- 同じ実Pathの重複登録を禁止する。
- Primary FolderはProject内で1つだけ指定できる。
- Folderは`repository`, `documentation`, `infrastructure`, `general`などの用途Tagを持てる。
- Folder削除時は履歴を消さず、以後の実行Contextから除外する。

### 18.3 Project instruction resolution

1. Applicationの安全Policy
2. User/Profile Policy
3. Project Rootの`AGENTS.md`
4. 作業対象へ至るSubdirectoryの`AGENTS.md`
5. 選択Skillの指示
6. 現在のユーザー依頼

上位の安全Policyは下位から緩和できない。同階層では、より対象Pathに近い`AGENTS.md`を優先する。読み込んだ指示ファイルとHashをRun Snapshotへ保存する。

### 18.4 `.localai/config.toml`

```toml
[project]
name = "example"
primary_folder = "application"

[orchestration]
profile = "balanced"
max_run_revisions = 2
max_parallel_workers = 1

[model_runtime]
mode = "local_only"
provider = "configured-local-runtime"
bind = "127.0.0.1"
allow_remote_endpoints = false
vram_safety_margin_percent = 10
unload_idle_after_seconds = 300

[model_catalog]
provider = "huggingface"
install_directory_ref = "default-local-model-directory"
auto_download = false

[routing]
policy_version = "deterministic-routing-v1"
feature_schema_version = "routing-features-v1"

[chat]
reasoning_mode = "model_default"

[role_assignments.planner]
mode = "auto"
required_capabilities = ["text_generation", "structured_output"]

[role_assignments.worker]
mode = "fixed"
model_ref = "installed-model-id"

[role_assignments.critic]
mode = "auto"
prefer_different_family_from = "worker"

[role_assignments.judge]
mode = "auto"
required_capabilities = ["text_generation", "structured_output"]

[[mcp.servers]]
id = "project-tools"
transport = "stdio"
enabled = true

[sandbox]
network = "approval"
write_scope = "project_roots"
```

ConfigはVersion付きSchemaで検証する。不明なKeyはWarning、型不正と安全性を弱める値は起動時Errorとする。Secretは`secret_ref`でWindows Credential ManagerなどのSecret Storeを参照し、TOMLへ平文保存しない。

### 18.5 Advanced chat, resume, edit, regenerate, and fork

- Chatは保存上のProject（通常チャット専用の内部所有先を含む）に属し、複数Messageと複数Runを持つ。
- `/resume`は最新の非終端RunをCheckpointから再開する。終端Runしかない場合はChat Contextを継承した新Runを開始する。
- Desktopの分岐（FR-CHT-004・019）は指定Messageまでの表示可能な本文と添付参照を同じ所有先・フォルダーの新しいChatに引き継ぐ。本文と添付行は新IDで独立させ、添付の実体は共有する。実行履歴・資料設定・個別設定は複製しない。
- 削除は指定した1件だけを除く新Branchを有効化する。直前までを共有し、後続は順序と分類を保って新IDでつなぎ直す。元BranchとRunは変更しない。分岐と削除では生成を開始せず、入力中の下書きを保持する。
- 分岐で会話が切り替わったら、履歴の単一選択を会話IDで同期する。新規行の取得前は元の会話を選択表示せず、更新後に親フォルダーを展開して新規行を選択する。複数選択のチェック状態は維持する。編集・再生成を受理して有効な分岐IDが変わった時点で、鉛筆と選択メッセージの操作で共用する編集パネルを閉じる。失敗時に入力を破棄しない。
- 分岐・削除で複製した回答は最初の公開回答のIDをHost内で保持し、その生成統計だけを表示に利用する。元のRunや設定は移さない。連続して複製しても参照を連鎖させない。回答自体の編集では引き継がず、再生成分は新たに計測する。参照が不明な場合は推測しない。
- 統計は公開回答の生成元Worker試行を対象とする。速度は出力トークン数÷試行秒数で小数2桁、秒数も小数2桁とし、実行準備などを含むことを電球の説明で示す。時間が正でない場合は速度と時間を非表示値「—」にする。一般的なstopと明示的なEOSを区別する。コピーは行の本文全体を対象とし成否を通知する。
- Fork後のRun、Tool Call、Artifactは互いに独立する。
- Chat検索はTitle、Message公開本文、Tagを対象とし、非公開内部Agent Contextは対象外とする。
- Chat FolderはProject内の整理単位とし、Folder移動でChat/Run IDや履歴を変更しない。FolderはProjectを越えてChatを含めない。
- System PromptはChat単位のVersion付きSnapshotとする。変更後の送信から新Versionを使用し、過去RunのPrompt Snapshotを更新しない。
- Split Viewは左Paneに会話、右PaneにRun/Task/Model/Tool/Log詳細を表示する。狭幅ではPane切替に縮退し、同じViewModel stateを共有する。
- 履歴はLocal Hostの保存済みChat概要を読み、名前から選択する。切替に成功してから対象IDと会話を確定し、Run進行中は会話切替を抑止する。ペイン開閉や幅変更では下書きとRun監視を維持する。
- 会話・フォルダー・HostのRun状態を取得してから画面に反映し、取得失敗や取消時は元の選択を保つ。最初の会話を開く・作成する前に入力した本文も保持する。
- 非終端Runがある会話を開くと、保存済みの状態とイベント番号から監視を再開する。履歴の更新中も実行中のRunをキャンセルできる。
- User/公開Assistant発言の編集は元Messageを不変のまま残し、対象直前までを共有する新Branchと置換Messageを作成する。そのBranchで新Runを開始する。
- Desktopの会話一覧では、話者名と分けて表示する本文のTextBlockでWinUI標準の範囲選択とコピーを有効にする（FR-CHT-018）。コピー対象は表示中の選択文字列に限り、行選択だけではコピーしない。クリップボード操作はOSに委ね、Host呼び出しや保存は行わない。
- 途中から再生成は選択Messageを起点に新Branch/Runを作り、Reasoning mode、System Prompt Version、Model/Policy VersionをSnapshotする。元の後続MessageとResultは比較可能な履歴として保持する。
- AC-FOOTER-6では対象IDと版を検証後、Userならその発言、Assistantなら対象の分岐を表示順に復元したときの直前のUserを採用する。旧版の再生成回答は親IDが表示外の旧回答を指すため、この親IDをたどらない。直前がUserでなければ過去の別の質問にさかのぼらず拒否する。分岐点とRunの依頼IDを同じUserにそろえ、検索・計画・生成・検証にその依頼を使う。UIも受理時に質問までを残す。競合・再送・取消・統計の規則は従来どおり。
- 送信時にJPEG/PNG/WebPを添付できる。画像非対応Modelしかない場合はRun開始前に候補不足を表示し、自動で画像を捨てない。

### 18.6 Git and worktree

Git操作はGit Adapter経由で行う。既定はStatus、Diff、LogなどRead-onlyとし、Commit、Branch、Push、Worktree作成は権限とApproval Policyを評価する。

Post-MVPの並列Agent実行では、Agentごとに独立Worktreeを割り当てる。Worktree Path、Branch、Base commit、Owner run/task、Cleanup stateをDBで管理し、未Commit変更があるWorktreeを自動削除しない。

### 18.7 Skills

Skillは`SKILL.md`、任意の`templates/`, `scripts/`, `references/`からなるVersion付きResourceとして登録する。Skill選択時は説明と適用条件に基づいて候補を提示し、読み込んだVersionをRunへ固定する。Script実行には通常のTool PermissionとSandboxを適用する。

### 18.8 Scheduled tasks

Scheduled TaskはPost-MVPとし、Schedule、Timezone、Project、Prompt/Workflow、権限、最大実行時間、通知先を保持する。対話時より強い制約を既定とし、Human承認が必要な処理は`awaiting_approval`で停止する。

## 19. API design

API prefixは`/api/v1`とする。変更系Requestは`Idempotency-Key`を受け付ける。日時はUTC ISO 8601で送受信し、表示時にLocal timezoneへ変換する。本節は主要Use Caseの要約であり、外部Contractの正本は[API・外部連携仕様書](api-and-external-integration-specification.md)とする。

### 19.1 Project APIs

| Method | Path | Purpose |
|---|---|---|
| POST | `/projects` | Project作成 |
| GET | `/projects` | 検索、Pin、Archive Filter付き一覧 |
| GET | `/projects/{project_id}` | 詳細取得 |
| PATCH | `/projects/{project_id}` | 名称、Pin、状態更新 |
| POST | `/projects/{project_id}/folders` | Folder登録 |
| PATCH | `/projects/{project_id}/folders/{folder_id}` | Primary/Tag更新 |
| DELETE | `/projects/{project_id}/folders/{folder_id}` | Folder登録解除 |
| GET | `/projects/{project_id}/instructions` | 解決済み指示と出所を取得 |

### 19.2 Chat and run APIs

| Method | Path | Purpose |
|---|---|---|
| POST | `/projects/{project_id}/chats` | Chat作成 |
| GET | `/projects/{project_id}/chats` | Chat検索・一覧 |
| GET/POST | `/projects/{project_id}/chat-folders` | Chat Folder一覧/作成 |
| PATCH/DELETE | `/chat-folders/{folder_id}` | 名称/並び順変更、空Folder削除 |
| PATCH | `/chats/{chat_id}` | 名称、Pin、Archive更新 |
| POST | `/chats/{chat_id}/system-prompts` | System Prompt Version追加 |
| POST | `/chats/{chat_id}/forks` | Message指定Fork |
| POST | `/chats/{chat_id}/messages` | User Message追加とRun開始 |
| POST | `/messages/{message_id}/edits` | 編集Branchと置換Message作成 |
| POST | `/messages/{message_id}/regenerations` | 指定地点からBranch/Run再生成 |
| GET | `/runs/{run_id}` | Run状態取得 |
| GET | `/runs/{run_id}/events` | SSEによる進捗購読 |
| POST | `/runs/{run_id}/cancel` | Cancel要求 |
| POST | `/runs/{run_id}/resume` | Paused Run再開 |
| POST | `/approvals/{approval_id}/decisions` | Approve/Reject |
| GET | `/runs/{run_id}/trace` | 権限に応じたTrace取得 |

### 19.3 Model management APIs

| Method | Path | Purpose |
|---|---|---|
| GET | `/model-catalog` | Query、Capability、Format、Compatibilityによる検索 |
| GET | `/model-catalog/{catalog_item_id}` | Variant、License、Resource見積もり取得 |
| GET | `/model-installations` | インストール済みモデル一覧 |
| POST | `/model-installations` | 選択VariantのDownload/Install開始 |
| GET | `/model-installations/{installation_id}` | Install状態、進捗、Error取得 |
| POST | `/model-installations/{installation_id}/pause` | Download一時停止 |
| POST | `/model-installations/{installation_id}/resume` | Download再開 |
| POST | `/model-installations/{installation_id}/cancel` | Downloadキャンセル |
| DELETE | `/model-installations/{installation_id}` | 参照検査後にモデル削除 |
| POST | `/model-installations/{installation_id}/probe` | Capability/Resource再検査 |
| GET | `/model-runtime/status` | Load済みモデル、Process、使用資源取得 |
| POST | `/model-installations/{installation_id}/load` | モデルを明示Load |
| POST | `/model-installations/{installation_id}/unload` | モデルを明示Unload |
| GET/PUT | `/projects/{project_id}/model-role-assignments` | Roleごとの`fixed/auto`設定 |
| POST | `/model-catalog/resolve` | Hugging Face Repository ID/URLの正規化と詳細解決 |

### 19.4 Configuration and evaluation APIs

| Method | Path | Purpose |
|---|---|---|
| GET/PUT | `/projects/{project_id}/config` | 検証済みConfig取得/更新 |
| GET/POST | `/tools` | Tool Registry参照/登録 |
| POST | `/projects/{project_id}/rag/sources` | RAG Source登録 |
| POST | `/rag/sources/{source_id}/ingestions` | Ingestion開始 |
| GET | `/rag/ingestions/{job_id}` | Ingestion状態取得 |
| POST | `/evaluation/datasets` | Dataset作成 |
| POST | `/evaluation/runs` | Evaluation開始 |
| GET | `/evaluation/runs/{id}` | 結果取得 |
| GET | `/evaluation/comparisons` | Model/Prompt/Workflow比較 |
| GET | `/routing/policies` | Policy VersionとActive/Shadow状態取得 |
| PUT | `/routing/policies/active` | 承認済みPolicyの有効化/Rollback |
| GET | `/routing/decisions/{decision_id}` | Feature、Candidate、理由、Outcome取得 |

### 19.5 Error response

```json
{
  "error": {
    "code": "TOOL_PERMISSION_DENIED",
    "message": "The requested tool is not permitted for this agent.",
    "retryable": false,
    "correlation_id": "cor_example",
    "details": {}
  }
}
```

公開APIのErrorには秘密情報、Stack trace、Model内部出力を含めない。

## 20. Persistence design

本節はAggregateと主要Tableの要約である。Physical schema、Column、Index、Transaction、Migration、Retentionの正本は[DB設計書](database-design.md)とする。以下のTable名は説明を簡潔にするためSchema prefixを省略している。

### 20.1 Main tables

| Table | Main columns |
|---|---|
| `projects` | id, name, status, pinned_at, created_at, updated_at |
| `project_folders` | id, project_id, display_name, canonical_path, resolved_path_hash, kind, is_primary, is_active |
| `chats` | id, project_id, title, forked_from_chat_id, forked_from_message_id, status, pinned_at |
| `chat_folders` | id, project_id, name, sort_order, created_at |
| `chat_system_prompt_versions` | id, chat_id, version, content_artifact_id, content_hash, created_at |
| `messages` | id, chat_id, branch_id, parent_message_id, replaces_message_id, role, public_content, classification, created_at |
| `message_attachments` | id, message_id, artifact_id, media_type, byte_size, width, height, content_hash |
| `runs` | id, project_id, chat_id, state, route, config_snapshot_id, revision_count, version, timestamps |
| `run_events` | id, run_id, sequence, event_type, event_version, payload, created_at |
| `tasks` | id, run_id, parent_task_id, type, objective, state, risk_level, attempt_count |
| `task_dependencies` | task_id, depends_on_task_id |
| `agent_executions` | id, run_id, task_id, role, model_snapshot_id, state, prompt_hash, response_artifact_id, usage |
| `tool_calls` | id, run_id, task_id, tool_definition_id, state, input_hash, output_artifact_id, risk, timestamps |
| `claims` | id, run_id, task_id, text, confidence |
| `evidence` | id, project_id, source_type, source_uri, locator_json, content_hash, fetched_at |
| `claim_evidence` | claim_id, evidence_id, relation |
| `verifications` | id, claim_id, method, status, observed_json, artifact_ref |
| `judge_results` | id, run_id, decision, score_json, reasons_json |
| `approvals` | id, run_id, tool_call_id, status, scope_json, requested_at, decided_at |
| `model_catalog_sources` | id, provider, config_json, last_synced_at, active |
| `model_packages` | id, catalog_source_id, catalog_model_id, publisher, family, metadata_json, fetched_at |
| `model_variants` | id, model_package_id, requested_revision, resolved_revision, format, quantization, size_bytes, checksum, requirements |
| `model_download_jobs` | id, model_variant_id, provider_job_ref, state, bytes_downloaded, total_bytes, resume_ref, error |
| `model_installations` | id, model_variant_id, local_path_ref, state, installed_at, content_hash, runtime_binding |
| `model_profiles` | id, provider, model_name, endpoint_ref, capabilities_json, limits_json, active |
| `model_capability_results` | id, model_installation_id, probe_version, capability, status, observed, tested_at |
| `model_role_assignments` | id, scope_type, scope_id, role, mode, model_installation_id, selection_policy |
| `tool_definitions` | id, name, version, schemas_json, risk, active |
| `rag.sources` | id, project_id, source_type, source_uri, access_scope, classification, status |
| `rag.documents` | id, source_id, project_id, document_version, content_hash, is_active |
| `rag.chunks` | id, document_id, project_id, chunk_index, content, locator, classification |
| `rag.embeddings` | id, chunk_id, project_id, embedding_profile_id, dimension, embedding |
| `evaluation_datasets` | id, name, version, schema_json |
| `evaluation_cases` | id, dataset_id, input_json, expected_json, grading_policy_json |
| `evaluation_runs` | id, dataset_id, config_snapshot_id, status, aggregate_metrics_json |
| `routing_policy_versions` | id, policy_key, version, feature_schema_version, artifact_hash, status |
| `routing_decisions` | id, run_id, policy_version_id, feature_snapshot_json, selected_candidate_id, reasons_json |
| `routing_candidates` | id, decision_id, route, model/role/workflow refs, hard_filter_status, score_json |
| `routing_outcomes` | id, decision_id, metrics_json, human_feedback_ref, completed_at |
| `audit_events` | id, actor_type, actor_id, action, resource, result, correlation_id, created_at |

### 20.2 Constraints and indexes

- `project_folders(project_id) WHERE is_primary = true AND is_active = true`にPartial Unique Indexを設定する。
- `run_events(run_id, sequence)`をUniqueにする。
- `tasks(run_id, state)`、`tool_calls(run_id, status)`、`audit_events(correlation_id)`へIndexを設定する。
- `model_variants(model_package_id, resolved_revision, format, quantization, provider_variant_ref)`をUniqueにする。
- `model_installations(model_variant_id, local_path_ref) WHERE state IN ('ready', 'ready_with_warnings')`をUniqueにする。
- `model_role_assignments(scope_type, scope_id, role)`をUniqueにする。
- `rag.chunks`と`rag.embeddings`は`project_id`を検索Filter用に冗長保持する。
- 大きなPrompt/Output/Tool結果はDB本文へ無制限保存せず、暗号化Artifact Storeへ格納して参照を保存する。
- Audit/Event系Tableは時間範囲IndexとRetention batchを使用する。SQLiteにTable partitionは要求しない。
- Message、System Prompt Version、Routing Policy Version、Decisionは不変とし、修正は新Row/Versionを追加する。

### 20.3 Transaction boundaries

- Aggregate更新とOutbox追加を同一Transactionとする。
- Model/Toolの外部呼び出し中はDB Transactionを保持しない。
- 外部呼び出し前にExecution rowを`running`でCommitし、完了後に結果を別Transactionで確定する。
- Worker再起動時はLease期限切れの`running`を`paused`またはRetry Queueへ戻す。

## 21. Events and asynchronous execution

主要Eventは`RunAccepted`, `RouteSelected`, `PlanCreated`, `TaskStarted`, `TaskCompleted`, `CritiqueCreated`, `VerificationCompleted`, `ApprovalRequested`, `JudgeDecided`, `RunCompleted`, `RunFailed`とする。

MVPはSQLiteの`ops_work_items`、Lease、OutboxをQueue正本にし、Local Host内の単一WriterとProcess内`Channel<T>`で更新/Wake-upを行う。Workerは認証済みLocal Queue portを介し、SQLite fileを直接開かない。取得は`queued`または失効済み`running`、`available_at <= now`、試行上限未満を決定順で1件選び、Owner/期限/attempt incrementを1 Transactionで確定する。Lease更新は未失効の現在Ownerだけに許可し、失効/Owner不一致は`WORK_LEASE_LOST`として別Workerの再取得を妨げない。Redis-compatible Adapterは高並列性が必要な場合だけ有効化し、消失してもSQLiteから再構築できるようにする。SSE切断時、GUIは最後の`sequence`を指定して再接続し欠落Eventを取得する。

### 21.1 Outbox dispatcher contract

Local HostはProcess内にOutbox dispatcherを1つだけ持つ。Dispatcherは`processed_at is null and failed_at is null and available_at <= now`を満たすMessageを`available_at`, `created_at`, `id`の昇順で1件ずつ取得する。配信先はMVPでは容量1のcoalescing `Channel<T>`によるProcess内Wake-upだけとし、Model、Tool、Cloud、外部ProcessへのSide effectは行わない。Channel通知は加速手段であり、ConsumerはSQLiteのDurable Event/Queueを正本としてMessage ID単位で冪等に再取得する。

配信はat-least-onceとする。DB Transactionは候補取得、成功確定、失敗確定の短い境界に限定し、Channel通知中には保持しない。成功時は`attempt_count`を1増やして`processed_at`を設定し、`last_error`を消去する。一時失敗は`attempt_count`を1増やし、安全なError codeだけを`last_error`へ保存して、1回目は1秒後、2回目は5秒後へ`available_at`を更新する。3回目の失敗またはRetry不能失敗は`failed_at`を設定し、`processed_at`を設定しない。失敗Messageを成功扱いしたり無制限に自動再試行したりしない。

Process停止、Cancellation、またはChannel通知後から成功確定前までのCrashでは、未確定Messageは同じMessage IDで再配送され得る。Dispatcher自身の同時呼び出しは直列化し、Cancellationが通知前なら永続状態を変更せず、通知後ならat-least-once replayを許容する。起動時は特別なMemory stateを必要とせず、SQLiteの未処理かつ未最終失敗Messageから再開する。最終失敗Messageの再開は自動で行わず、原因確認後の明示的なReconciliation対象とする。

MVPはProject単位1、Model Endpoint単位設定値、Run単位1の並列制御を基本にする。Post-MVPの複数WorkerではTask DAGの依存が解決済みのTaskだけをQueueへ投入し、`max_parallel_workers`を超えない。

## 22. GUI detailed design

WinUI 3 Desktopは`MainWindow`と`NavigationView`を基本とする。画面はMVVMで実装し、ViewModelはApplication clientを介してUse Caseを呼び出す。UI threadからDB、File、Model Runtime、Toolを直接呼び出さない。

### 22.1 Main screens

| Screen | Main functions |
|---|---|
| Project list | 作成、検索、Pin、Archive、最近使用 |
| Project workspace | Folder/Repository一覧、Primary表示、Chat一覧、設定 |
| Chat | Folder、System Prompt、Split View、JPEG/PNG/WebP、発言編集、途中再生成、公開回答、Citation、Cancel/Resume |
| Run detail | Task進捗、Agent/Model、Tool、Verification、Retry、Error |
| Approval center | 操作、対象、Risk、引数Diff、許可範囲、Approve/Reject |
| Diff viewer | ファイル別差分、追加/削除、再修正依頼 |
| Model Center | Catalog検索、Filter、互換性、License、Download/Install進捗、Update、削除 |
| Role assignments | Planner/Worker/Critic/Judgeの`fixed/auto`指定、Capability、評価値、Resource |
| Runtime monitor | Load済みモデル、RAM/VRAM、Queue、Load/Unload、Health |
| Tool settings | Tool、Endpoint、Permission、Health |
| RAG sources | Source、Index状態、Version、Access scope |
| Evaluation | Dataset、比較対象、Metrics、Regression |
| Routing policies | Active/Shadow Version、Task class別Metric、Drift、Promotion/Rollback履歴 |
| Settings | OSログイン時自動起動、Storage、Hugging Face credential、Log/Retention |

### 22.1.1 WinUI 3 class responsibilities

| Type | Responsibility |
|---|---|
| `App` | DI/Host bootstrap、Unhandled exception boundary |
| `MainWindow` | Window lifecycle、Navigation shell |
| `INavigationService` | Page IDとNavigation stack管理 |
| `*Page` | XAML layout、View固有interaction |
| `*ViewModel` | Observable state、Command、Validation、Cancel |
| `ILocalApiClient` | Local Host API、SSE、Error contract |
| `IDialogService` | Confirm/Approval/Error dialog |
| `INotificationService` | In-app/Windows notification |

ViewModelは破棄時にSSE subscriptionと`CancellationTokenSource`を解放する。Navigation parameterはIDだけとし、DbContext/Domain Aggregate/大量ContentをPage間で渡さない。

### 22.1.2 Threading and responsiveness

- I/O、Model、Tool、DB処理をUI threadで同期実行しない。
- `async void`はUI event handler以外で使用しない。
- Streaming deltaはBufferしてUI更新頻度を制限する。
- UI更新はDispatcher abstraction経由で行う。
- Long-running commandは二重実行を防ぎ、Cancel commandを提供する。
- Window close時に実行中Runを暗黙に破棄せず、継続/Pause/Cancel状態をHostへ委譲する。

### 22.2 User-visible execution status

内部状態はユーザー向けに`受付`, `計画中`, `実行中`, `検証中`, `承認待ち`, `完了`, `一時停止`, `失敗`, `キャンセル`へMapする。内部Agentの非公開推論は表示せず、次の情報だけを表示する。

- 現在のPhaseとTask名
- 使用中のRoleとModel名
- Tool実行の目的、状態、対象
- Retry回数と上限
- Verificationの`Pass/Fail/Not Run/Unknown`
- 公開可能な根拠とCitation
- Error概要とユーザーが取れる次のAction

### 22.3 Approval UI

承認画面には、実行主体、操作内容、対象Path/Endpoint、引数、想定影響、可逆性、有効期限を表示する。選択肢は`今回のみ許可`, Policyが許す場合の`限定Scopeで許可`, `拒否`とし、Destructive操作には包括許可を表示しない。

### 22.4 Model Center UI

Model Centerは次の導線を持つ。

```text
Search / Recommendations
    -> Model details
    -> Variant and quantization selection
    -> Hardware compatibility check
    -> License confirmation
    -> Download progress
    -> Checksum and installation
    -> Capability probe
    -> Role assignment
```

- 検索Filter: Model family、Parameter規模、Format、Quantization、Capability、License、互換性、Download size
- 詳細表示: 配布元、Revision、License、必要Disk、推定RAM/VRAM、Context、Capabilityの宣言/検証状態
- Install表示: Progress、速度、残時間、Pause、Resume、Cancel、Error、再試行
- Installed表示: Local path、Size、Checksum、利用Role、Load状態、最終使用、Update候補
- 比較表示: 最大3つのVariantについてResource、速度、評価値、Contextを比較
- 削除表示: Load中、Role参照中、実行中Runの有無と解決Action

「おすすめ」は人気だけで決めず、PC互換性、必要Capability、実測評価、License条件を根拠として表示する。根拠が不足する場合は`unknown`と表示する。

## 23. CLI detailed design

CLIコマンド名は仮に`localai`とする。

```text
localai project create --name <name> --folder <path>
localai project list [--archived]
localai project add-folder <project> <path> [--primary]
localai chat new --project <project> [--title <title>]
localai chat interactive --project <project> [--chat <chat>] [--system-prompt-file <path>] [--reasoning model_default|enabled|disabled] [--image <path>]
localai chat resume <chat-or-run>
localai chat fork <chat> --message <message>
localai run <prompt> [--project <project>] [--profile balanced]
localai run status <run>
localai run cancel <run>
localai diff [--run <run>]
localai test [--run <run>]
localai config validate
localai models search <query> [--compatible] [--format gguf]
localai models resolve <hugging-face-repository-or-url>
localai models info <catalog-item>
localai models install <catalog-item> [--variant <variant>]
localai models downloads [--watch]
localai models list [--installed|--loaded]
localai models load <installed-model>
localai models unload <installed-model>
localai models remove <installed-model>
localai models assign <role> --model <installed-model>|--auto
localai tools list
localai eval run --dataset <dataset> --config <config>
localai logs [--level <level>] [--since <time>] [--correlation <id>] [--component <component>] [--limit <1..200>] [--follow] [--json] [--no-color]
```

- 対話表示は人間向け、`--json`は1行1RecordのNDJSONとし、各Recordを`{"schema_version":1,"type":"<event-type>","data":{...}}`で包む。`type=error`の`data`は少なくとも`code`、安全な`message`、`exit_code`を持ち、非公開Reasoningを含めない。
- 成功はExit code 0、入力不正2、権限/承認3、実行失敗4、接続失敗5、キャンセル130を基本とする。
- CLIもC# Local Host API経由で操作し、直接DBを書き換えない。
- PromptをCommand historyへ残したくない場合に`--prompt-file -`で標準入力を使用できるようにする。
- `chat interactive`はPrompt入力、Streaming表示、会話継続、`Ctrl+C`による現在RunのCancel、画像Pathの事前検証を行う。CLIを終了してもHost上の確定済み履歴は保持する。
- `logs`はHostのLog query APIだけを利用し、既定で直近のRedaction済みApplication Logを表示する。`--follow`はSSE/NDJSONで追跡し、Credential、System Prompt本文、未加工画像、非公開Reasoningを表示しない。
- CLIの`--since`はUTC ISO 8601または`<正整数>s|m|h|d`を受け付け、HostへUTC ISO 8601として渡す。`--level`は指定Level以上、`--correlation`と`--component`は完全一致、`--limit`は初回Query件数とする。Follow再接続は最後に適用したLog Sequenceから上限付きで再開する。

## 24. Conversation and memory

短期ContextはChat Message、Run Summary、選択されたArtifact/Evidenceから構成する。Context上限に近づいた場合は、古いMessageを削除するのではなく、出所Message IDを持つ要約へ置換する。

長期MemoryはPost-MVPの独立Portとし、次を必須とする。

- Scope: user/project/globalの明示
- Memory作成根拠と作成者
- 有効期限、削除、訂正
- 機密区分とAccess Policy
- 検索結果の出所表示
- Userが無効化または削除できること

モデルの自由記述を自動で永続Memoryへ昇格させない。

## 25. Observability and audit

全処理に`correlation_id`, `run_id`, `task_id`, `agent_execution_id`, `tool_call_id`を必要な範囲で付与する。

### 25.1 Logs

- Model profileと実際に選ばれたEndpoint
- Prompt template version、入力Hash、出力Hash
- 公開保存が許可された入力/出力またはArtifact参照
- Tool名、引数Hash、結果Hash、時間、Error
- Critic Finding、Verification、Judge Decision
- Retry、Fallback、Cancel、Approval
- Token、Latency、GPU Metrics
- Routing Feature Schema/Policy Version、候補、Hard Filter理由、Score、選択、Outcome link

秘密情報、Credential、個人情報は構造化Log出力前にRedactionする。Prompt/Output本文の保存はProject Policyで制御し、保存しない場合もHashとMetadataで追跡可能にする。

内部Reasoning/Thinking TokenまたはProvider固有Reasoning contentはLog、Trace、Artifact、DBへ保存しない。公開可能な説明が必要な場合は、独立した要約FieldをModelに要求し、内部Reasoningとは別に扱う。

### 25.2 Tracing and metrics

OpenTelemetry互換Traceを採用し、RunをRoot span、Agent/Tool/DB/Model CallをChild spanとする。Metricは少なくともQueue time、Agent latency、Tool success、Model errors、Token、GPU memory/utilization、Run completionを記録する。

## 26. Evaluation design

### 26.1 Required metrics

| Metric | Definition |
|---|---|
| Task Completion Rate | 完了Run数 / 評価Run総数 |
| Accuracy | DatasetのGrading policyで正解と判定されたCase比率 |
| Hallucination Rate | UnsupportedまたはContradicted claim数 / 検証対象Claim数 |
| Tool Call Success Rate | succeeded Tool calls / 実行Tool calls |
| Citation Correctness | Claimを実際に支持するCitation数 / 使用Citation数 |
| Judge Agreement | Judge判定とReference grader判定の一致率 |
| Retry Count | Run/Task/Tool階層別の平均・分布 |
| Response Time | p50/p95/p99およびPhase別Latency |
| GPU Usage | Model別GPU時間、平均/最大Memory、Utilization |
| Routing Quality | Task class別のTask completion/Accuracy/安全Gate成功率 |
| Routing Regret | 同一Caseで選択候補が最良の承認済み候補から劣後したMetric差 |
| Policy Override/Fallback Rate | Hard Filter、Resource不足、障害でPolicy選択が変更された比率 |
| Shadow Agreement | Shadow PolicyとActive Policyの選択一致率と結果差分 |

分母が0の場合は0ではなく`N/A`とする。Hallucinationの自動判定だけで最終値を確定せず、Reference付きDatasetまたはHuman reviewを利用できるようにする。

### 26.2 Reproducible comparison

Evaluation Runは以下をSnapshotとして固定する。

- Dataset ID/version/content hash
- Model profileとEndpoint build/version
- Prompt template/version/hash
- Workflow definition/version
- Tool versionとMock/Live mode
- RAG corpus version、Embedding model
- Generation parameterとRandom seed（Providerが対応する場合）
- Application commit/build ID
- Routing Policy/Feature Schema Version、候補集合、Hard Filter結果

A/B比較は同一Dataset、同一Tool/RAG条件を基本とし、差分を明示する。Agent追加の有効性は品質だけでなくLatency、GPU、Retry、失敗率も合わせて比較する。

## 27. Security design

### 27.1 Threats and controls

| Threat | Control |
|---|---|
| Prompt injection | Trust boundary、外部TextのData化、Policy Engine再判定 |
| Path traversal/Junction escape | Canonical path + resolved path検証、Project Root allowlist |
| Excessive Tool permission | Agent単位Grant、Risk分類、Approval、短期Token |
| Secret leakage | Secret reference、Redaction、Promptへの非注入、Egress制御 |
| SQL destructive execution | Read-only credential、Parser、Transaction、Approval |
| Malicious generated code | NetworkなしSandbox、CPU/Memory/Time制限、Temporary workspace |
| Cross-project leakage | 全Queryでproject_id強制、Row Level Securityの検討 |
| MCP server spoofing | Server allowlist、設定署名/Hash、Transport認証、Capability固定 |
| Supply-chain risk | Dependency pin、署名/Hash、SBOM、脆弱性Scan |
| Audit tampering | Append-only event、管理者権限分離、外部Log sink任意対応 |
| Malicious image/decompression bomb | Magic/MIME/Dimensions/Pixel/Frame/Size上限、隔離Decoder、Timeout |
| Hugging Face URL/redirect abuse | HTTPS/Host allowlist、URL正規化、RedirectごとのCredential/Size再検査 |
| Private reasoning leakage | Adapter境界で分離・破棄し、DB/Log/UI/CLI contractから除外 |
| Poisoned routing training data | Dataset approval、Redaction、Provenance、Version固定、Offline/Shadow gate |

### 27.2 Data classification

`public`, `internal`, `confidential`, `restricted`の4段階とする。Model EndpointとToolは処理可能な最大区分を宣言し、Routerは区分不適合なEndpointを候補から除外する。外部APIへの送信前にData classificationとEgress Policyを検査する。

### 27.3 Sandbox

- File System: 登録Project RootのReadを基本とし、WriteはTaskごとに限定する。
- Process: 許可Command、作業Directory、Timeout、CPU/Memory、環境変数Allowlistを設定する。
- Network: Deny/Allowlist/ApprovalのPolicyを選択可能にする。
- Database: 用途別Credential、Read-only既定、Statement timeoutを使用する。
- Artifact: Project/Run ScopeとRetentionを持たせる。

## 28. Reliability and recovery

| Failure | Behavior |
|---|---|
| Local Host process stop | DB CheckpointからRunを`paused`として復旧 |
| Worker loss | Lease期限後に同一Attemptを再取得。外部WriteはIdempotency確認 |
| Model server unavailable | Circuit breaker、許可されたFallback、または明示的失敗 |
| Local resource shortage | 実行前検査でQueueまたは失敗。必要RAM/VRAMと不足量を表示 |
| Local model process crash | Supervisorが上限付き再起動。CheckpointからAgent実行を再開 |
| Optional cache adapter loss | SQLite正本へ切り替え、Cache/通知を再構築 |
| SQLite busy/locked | bounded busy timeout後に競合として返し、無制限Retryしない。Writer queueと相関IDを表示 |
| SQLite file unavailable/corrupt | 新規実行受付とWriteを停止してSafe modeへ移行。現在fileを上書きせずBackup/Restoreまたは検証済みRepairを案内 |
| Tool timeout | Cancel、Retryable判定、部分結果を破棄または明記 |
| Invalid structured output | 1回のSchema repair後に失敗として扱う |
| GUI disconnect | Runは継続し、再接続時にEvent sequenceから追いつく |

Circuit breakerはModel EndpointとToolごとに分離する。TimeoutはRun > Phase > Agent/Toolの順に小さくなるよう設定し、子処理が親Deadlineを超えないようにする。

## 29. Deployment design

### 29.1 MVP local deployment

```text
Windows Host
├── AiOrchestration.Desktop.exe (C# / WinUI 3)
├── AiOrchestration.Cli.exe (C#)
├── AiOrchestration.Host.exe (C# / ASP.NET Core)
├── AiOrchestration.Orchestrator.Worker.exe (C#)
├── AiOrchestration.Tool.Worker.exe (C#)
├── Local Model Supervisor / Runtime Adapter
├── Application-managed SQLite data file + WAL
├── Rebuildable local vector index
├── Optional Redis-compatible Cache Adapter
└── Local Model Servers
    ├── Selected model process A
    ├── Selected model process B
    └── Additional installed model processes
```

Local HostとModel ServerはLoopback interfaceだけでListenする。WinUI 3 GUI/CLIはLocal Hostと短期Session tokenで通信し、Model Serverへ直接接続しない。MVPでは別HostまたはCloud上のModel EndpointをConfig validationで拒否する。

WSL2を使用するRuntimeは同一PC内の実行として許可するが、Windows Host側へ公開するPortはLoopbackに限定する。WSL2側のAddress変更を吸収する接続方式とHealth checkをRuntime Adapterが担当する。

### 29.2 Health checks

- `/health/live`: Process生存
- `/health/ready`: SQLite file/Schema、Writer queue、Vector Index状態、必須設定
- Model/Tool Healthは全体Readinessから分離し、利用可能な経路が1つ以上あればDegradedとして起動可能にする。

### 29.3 Packaging

- Applicationはsigned self-contained MSIX x64として配布する。
- Windows App SDKと.NET RuntimeをApplication packageへ含める。
- Model、Artifact、Log、SQLite DB/WALをMSIX Install directoryへ保存しない。
- Application update前にDB Schema/Runtime Adapter互換性と空き容量を検査する。
- Binary downgradeがSchema非互換の場合は拒否し、Pre-update backup restoreを案内する。
- MSIX Manifestにユーザー単位Startup Taskを宣言するが、Installだけでは有効化しない。SettingsのToggleでOSのStartup Task状態を照会・変更し、拒否済み/無効化済みを正しく表示する。
- 自動起動Commandは軽量なDesktop/Host bootstrapだけを行い、Model Load、Download、Run再開、Network Egressを開始しない。

## 30. Test design

### 30.1 Unit tests

- Complexity ScoreとRoute境界
- Run/Task状態遷移と禁止遷移
- Retry予算の消費と上限
- Model選択とCapability/Data policy除外
- Catalog検索FilterとCompatibility ranking
- Model Installation状態遷移と禁止遷移
- Role Assignmentの`fixed/auto/disabled`とScope優先順位
- `local_only`で非Loopback Endpointを拒否すること
- RAM/VRAM不足時のQueue、Unload、Resource error
- Tool権限の積集合
- Path CanonicalizationとJunction escape拒否
- Task DAGの循環・上限検証
- Judge Gateと重大矛盾のReject
- Metric計算と分母0の`N/A`
- WinUI 3 ViewModelのCommand、Validation、Cancel、state mapping
- Routing Policyの決定再現性、Hard Filter優先、Version/Tie-break、Outcome関連付け
- JPEG/PNG/WebP validator、Animated WebP/偽装拡張子/Pixel上限拒否
- Reasoning modeのAdapter mappingと非対応Error

### 30.2 Contract tests

- 各Model Provider AdapterのRequest/Response正規化
- Model Catalog/Installer/Runtime PortのProvider契約
- Hugging Face Repository ID/URL、Revision/Commit、Gated/Private、RedirectのAdapter契約
- VLM multipart/content contractとReasoning mode正規化
- Download JobのPause/Resume/Cancel/Error正規化
- Local Model Supervisorの起動、Health、停止、Crash recovery契約
- MCP Tool discovery/invoke/error変換
- Agent入出力JSON Schema
- SSE Eventの順序とResume
- CLI `--json` SchemaとExit code
- CLI interactive streaming/cancelとLog query/follow NDJSON契約
- `.localai/config.toml`のVersion互換性
- WinUI 3 Local API clientのError/ETag/SSE契約

### 30.3 Integration tests

- Project作成からChat/Run完了まで
- Catalog検索、Variant選択、Download、Checksum、Install、Probe、Role割り当て
- Role参照中またはLoad中モデルの削除拒否
- Simple routeで不要なAgentを呼ばないこと
- Multi-agent routeのPlannerからJudgeまで
- Critic差し戻しと上限到達
- Tool失敗、Retry、Permission denied、Approval
- RAG Ingest、Project Scope検索、Citation生成
- Backend再起動後のRun再開
- Internet切断状態でのローカルモデル、ローカルRAG、Python検証の完遂
- Fork後のContext継承とArtifact分離
- Chat Folder移動、System Prompt Version、編集Branch、途中再生成の履歴不変性
- JPEG/PNG/WebP添付からVLM実行までと非VLM候補の除外
- Active Routing DecisionとOutcome Eventの記録、Replay、Rollback
- Local Host/Worker再起動後のWinUI 3再接続
- signed MSIXのInstall/Update/Uninstall
- OSログイン時自動起動のEnable/Disable/拒否状態と、起動時にModelをLoadしないこと

### 30.4 Security tests

- `..`、Junction、SymlinkによるRoot外アクセス
- RAG文書内Prompt injection
- Tool引数によるCommand injection/SQL injection
- Cross-project ID参照
- SecretのLog/Prompt/Errorへの漏えい
- Approval scopeを越える再利用
- 非冪等Toolの重複実行
- Local Hostの非Loopback bind拒否、Session token ACL、Host/Origin検査
- Image parserの偽装、過大Dimensions、破損、Animated WebP拒否
- Hugging Face URL/Redirect/Token漏えいとPath traversal
- Reasoning contentがLog/API/DB/CLIに現れないこと

### 30.5 WinUI 3 UI and accessibility tests

- Navigation stack、Page再表示、Deep link
- Keyboardのみの主要Flow
- Automation name、Focus order、High contrast、200% scaling
- Streaming中のUI responsivenessと更新頻度制御
- Run/DownloadのCancelとWindow close動作
- ApprovalのRisk、対象、可逆性表示
- `Not Run`, `Unknown`, `Failed`, `Contradicted`の区別
- Split Viewの狭幅切替、Folder操作、System Prompt、編集/再生成Branch、画像Picker
- Startup TaskのOS状態とToggle表示の一致

### 30.6 Evaluation regression tests

小規模な固定DatasetをCIで実行し、Schema遵守、Task completion、Tool success、Citation correctnessの下限を確認する。GPU依存の実モデル評価はNightlyまたは手動Jobとし、Mock ModelだけのCI Passを品質評価Passと混同しない。

## 31. MVP implementation phases

### Phase 1: Foundation

- Project/Folder/ChatのDomainとPersistence
- C# Solution、WinUI 3 Navigation/MVVM、C# Local Host/CLI/Worker
- signed self-contained MSIXのBuild pipeline
- Config Loader、Model Registry、OpenAI互換Adapter
- Hardware Profiler、Local Model Supervisor、Local-only Endpoint Policy
- Model Catalog、Local Runtime Adapter、Download/Install/Probe、Model Center
- Hugging Face標準Source、URL解決、VLM/Reasoning Capability、画像Intake
- Roleの`fixed/auto`割り当て
- Run EventとCheckpoint基盤
- Chat Folder、System Prompt Version、Branch編集/再生成、Split View、CLI Chat/Log、Startup Task
- Routing Policy Port、Feature Schema、Decision/Outcome Event、Policy Registry

### Phase 2: Sequential orchestration

- Complexity Router
- Planner/Worker/Critic/Verifier/Judge
- Structured contractとSchema検証
- 上限付きRevision loop
- 進捗SSEとRun detail

### Phase 3: Tools, RAG, and safety

- Tool Registry/Gateway、MCP Client
- File/Python/Web/PostgreSQL Tool Adapter
- Permission、Sandbox、Approval
- SQLite Metadata + bounded exact Vector Search / rebuildable IndexによるIngestion/Retrieval/Citation

### Phase 4: Evaluation and operational readiness

- Dataset、Evaluation Run、比較Dashboard
- Trace、Metrics、Audit、Redaction
- Recovery、Circuit breaker、Failure test
- Installer/upgrade/backup手順

### Phase 5: Extensibility

- 複数Worker並列実行
- Git Worktree
- Scheduled Tasks
- 長期Memoryと専門Agent
- 学習済みRouting PolicyのTraining、Offline replay、Shadow、承認付きPromotion、自動Rollback

## 32. MVP acceptance criteria

1. WinUI 3 GUIとC# CLIからProjectを作成し、複数FolderとPrimary Folderを設定できる。
2. 同一Projectに複数Chatを作成し、再開、Fork、Pin、Archiveできる。
3. `AGENTS.md`と`.localai/config.toml`を検証してRunへ反映できる。
4. 簡単な依頼では単一モデル経路を選び、不要なAgentを起動しない。
5. 複雑な依頼ではPlannerからJudgeまでのWorkflowを実行できる。
6. Critic/Judgeの差し戻しが上限内で行われ、無限ループしない。
7. Model CenterまたはCLIでCatalogを検索し、Variantを選択してDownload、検証、Installできる。
8. インストール済みモデルをRoleへ`fixed`指定でき、またはCapability/Resourceに基づく`auto`選択へ設定できる。
9. モデルを設定変更だけで差し替えられ、Domainコードを変更しない。
10. Tool引数、権限、Risk、Retryが共通Gatewayで制御される。
11. 数値、JSON、SQL、Code、URL、Citationの検証状態を区別して記録できる。
12. RAG回答がSourceと位置情報をCitationとして保持する。
13. 危険操作はHuman承認前に実行されない。
14. Local Host/Worker再起動後に非終端Runを再開または安全に失敗確定できる。
15. 最終回答と内部Agent出力が分離され、秘密情報や非公開推論が表示されない。
16. 必須評価指標を構成Snapshotとともに保存し、変更前後を比較できる。
17. RunからModel、Prompt version、Task、Tool、Critic、Verifier、Judge、時間、Errorを追跡できる。
18. 選択してインストールしたモデルの推論が同一ローカルPC内で実行され、外部AI APIへ通信しない。
19. Internet切断状態でも、インストール済みモデルと外部Toolを必要としない基本Workflowが完了する。
20. 非Loopback Model Endpointは設定時に拒否される。
21. RAM/VRAM不足時はOSを不安定化させる強制Loadを行わず、必要量と不足量を表示する。
22. License未同意、Checksum不一致、未完了InstallのモデルはLoadできない。
23. WinUI 3 UIが推論/Tool実行中も応答し、Cancelと再接続が機能する。
24. signed self-contained MSIXのInstall、Update、Uninstallが検証される。
25. JPEG/PNG/WebPを検証してVLM対応モデルへ入力でき、非対応/不正画像を推論前に拒否できる。
26. Reasoning/Thinkingを`model_default/enabled/disabled`で指定でき、非対応指定を明示Errorにし、内部Reasoningを公開しない。
27. Chat Folder、System Prompt Version、Split View、発言編集Branch、指定地点からの再生成が履歴を上書きせず動作する。
28. Hugging Face検索とRepository ID/URL入力から不変Revisionを解決し、License/Checksum/権限を検査してInstallできる。
29. CLIでRedaction済みLogの表示/追跡と、Streaming/Cancel/画像対応の対話Chatを利用できる。
30. OSログイン時自動起動をユーザーがEnable/Disableでき、自動起動だけではModel Load/Download/Runを開始しない。
31. MVPで交換可能な決定論的Routing Policy、Feature/Decision/Outcome Event、評価Metric、Policy Version、Replay/Rollbackが機能する。
32. 学習済みPolicyはMVPの必須本番Routerではなく、Post-MVPでOffline/Shadow/Safety gate/承認を通過したVersionだけが昇格できる。

## 33. Architecture decision records to create

実装開始前または該当Phase開始時に以下のADRを作成する。

- ADR-001: WinUI 3、Windows App SDK、.NET、MSIXのVersion/配布方針
- [ADR-002](adr/adr-002-durable-workflow-engine.md): SQLite Queue/Lease/Outboxを正本とするC#独自永続State Machine（Accepted）
- [ADR-003](adr/adr-003-local-model-runtime-adapter.md): Provider非依存PortとLoopback限定OpenAI互換Local Runtime Adapter（Accepted）
- ADR-004: Local sandbox/process isolation方式
- ADR-005: Artifact Storeと暗号化方式
- ADR-006: RAG chunking、Embedding、Hybrid Search方式
- ADR-007: Event/Queue実装とRun recovery方式
- ADR-008: Prompt/Output retentionとPrivacy policy
- ADR-009: Git Worktree lifecycle
- ADR-010: Evaluation graderとHuman review運用
- ADR-011: Hugging Face標準Source、URL解決、Download、License、Provenance管理
- ADR-012: VLM画像検証、保存、前処理、Runtime contract
- ADR-013: Routing Policy Port、Event Schema、Versioning、Promotion/Rollback
- ADR-014: MSIX Startup Taskと軽量自動起動Lifecycle
- ADR-015: SQLite single-writer、WAL、Backup/Restore、Vector Index AdapterとCorpus上限

## 34. Open decisions

以下は要件だけでは一意に決まらないため、実装前にProduct/Architecture判断が必要である。

| Decision | Options/considerations |
|---|---|
| Windows App SDK pin | 採用Stable version、更新周期、self-contained package size |
| WinUI 3 MVVM libraries | Built-in implementationまたは承認済みToolkit、依存範囲 |
| Workflow Engine expansion | ADR-002のMVP逐次State Machineを越えるFramework Adapter、並列Worker、Checkpoint形式拡張 |
| Local Host transport | Loopback HTTP/SSEの固定方式、将来Named Pipeを追加するか |
| SQLite vector search scale | MVP完全検索のCorpus上限、同梱Vector Index Adapterの採否と昇格Gate |
| Local model runtime expansion | ADR-003の外部Loopback Adapterを越えるBuilt-in Runtime、WSL2 bridge、Runtime別GPU/量子化要件 |
| Hugging Face access | Organization proxy/mirror、許可Redirect Domain、Gated/Private token運用 |
| Web search provider | FR-WEB-001 の手動検索は §Web検索で定義。他社の追加は別途判断 |
| Python sandbox | Windows Job Object、Container/VM、WSL分離の安全性 |
| Artifact storage | Local encrypted files、Object storage、Retention |
| Authentication | 単一ローカルユーザーMVPから複数ユーザーへの移行方式 |
| Evaluation labels | Human gold set作成責任者、Review一致基準 |
| Internal output retention | Debug可能性とPrivacy/安全性のバランス |
| VLM limits | 画像の最大Bytes/Dimensions/Pixel数/枚数、Animated WebP、標準前処理 |
| Reasoning mapping | Runtimeごとの`enabled/disabled` Parameter、未対応Runtime一覧 |
| Learned routing | 学習方式、最小Dataset、Task class、昇格閾値、Human feedback責任者、Drift判定 |

## 35. Traceability matrix

| Requirement group | Design sections |
|---|---|
| Multi-agent roles and iteration | 10, 11, 16 |
| Complexity/cost/GPU routing | 12, 13 |
| Learned orchestration foundation and policy lifecycle | 12, 20, 25, 26, 30, 31, 32 |
| Tool Calling/MCP/validation | 14, 15 |
| RAG/source retention | 17 |
| State/history/memory | 9, 10, 20, 24 |
| Local-PC-only model execution | 5, 13, 29, 32 |
| Model search/install/role selection | 9, 13, 18, 19, 22, 23, 30, 32 |
| Hugging Face standard source and direct URL | 13, 18, 19, 22, 23, 27, 30, 32 |
| VLM/image input and reasoning control | 13, 18, 19, 22, 23, 27, 30, 32 |
| DDD/Clean Architecture | 7, 8, 9 |
| Quantitative evaluation | 25, 26 |
| Logging/traceability | 20, 21, 25 |
| Security/Human approval | 14, 22, 27 |
| Project/folder/chat management | 18, 19, 22, 23 |
| Advanced chat UI and CLI | 18, 19, 22, 23, 29, 30, 32 |
| OS login auto-start | 22, 29, 30, 32 |
| Worktree/diff/build/test | 18, 22, 30 |
| Skills/scheduled tasks | 18 |
| MVP and future expansion | 3, 31, 32 |

### Model Search の状態遷移（AO-MODEL-SEARCH-008）

空欄はアプリ選定の候補、入力後は検索中→結果／0件／通信エラー。再入力・閉じる操作は旧要求を取り消す。結果内の選択は repository ID で維持し、選択消失時は先頭へ移る。詳細は選択中→取得中→README・版・ライセンス／失敗。READMEはプレーンテキスト。GGUFの分割ファイルは同じディレクトリ・共通名・総数でまとめ、全片がある場合だけ選択可能とする。適合はHostの利用可能メモリと配布サイズに余裕を加えたCPU推論の概算で、実測・GPU判定とは区別する。閉じる／検索切り替えで古い状態を復元しない。明示的な保存はcommitと版に固定し、全ファイルのサイズ・SHA-256照合後に同一ボリュームでディレクトリを確定する。保存しただけで実行・役割割り当ては行わない。

利用中モデルは、Worker起動時に指定したGGUFのファイル名と、所有プロセスの認証済み /v1/models で一致したIDで表す。各Workerは約5秒ごとに報告する。Hostは最終受信から15秒以上の報告を除外する。複数Workerのモデルを列挙し、一部の確認失敗は明示する。未報告・失効・Probe失敗では未確認、ランタイム無効のWorkerだけが報告中なら未ロード。Host再起動で観測値は消える。Desktopは約5秒ごとに更新し、取得失敗時は以前のモデル名を消す。


### 保存済みモデルとチャット管理（AO-LIBRARY-CHAT-009）

保存先の確定済みmanifestを列挙し、ロード時に全GGUFのサイズとハッシュを再検証する。Hostが一意に識別できる対応Workerへ切り替えを渡し、Workerは処理の境界で現在のセッションを停止して起動・認証プローブを行う。失敗時は直前のモデルの復旧を試みる。最後に成功した選択を同じ起動設定で再利用する。チャットの改名は作成時と同じ1〜300文字、削除は確認後に論理削除し、非終端Runがある場合は拒否する。履歴メニューは検索後も操作した行のIDを対象とし、ダイアログで提示したタイトルと版に対して更新する。他のチャットを操作しても表示中の会話と下書きを保持する。キャンセルや版競合時にはローカルの内容を書き換えない。「フォルダーへ移動」は対象チャットのProjectのフォルダーと「未分類」を提示し、現在の移動先を初期選択する。移動先を変えて確定した場合のみ、対象IDと版を使って移動を要求する。成功後は履歴のフォルダー名と検索結果を更新する。

切り替え要求がWorkerに届いた後は、重みの検証に時間がかかっても処理中として扱う。Workerとの通信が途切れた場合は結果未確認と表示する。保存済みモデルの利用中表示には配布元とリビジョンも示す。

既存の保存済み画像プロジェクター（mmproj）は一覧に種別を示し、推論用本体としてのロードを拒否する。配布版の検索候補からは画像プロジェクターを除外する。

### チャットフォルダーの整理

フォルダーの親は同一プロジェクトに限定し、自己・子孫への移動と、移動先にある同名フォルダーとの衝突を拒否する。親の変更は版を照合する。フォルダー内のチャット作成は初回INSERTで所属を確定する。一括移動は選択したチャットIDと期待版を同一トランザクションで照合し、一件でも無効なら全件をロールバックする。未分類への移動も同じ処理を使う。ツリーではプロジェクトIDとフォルダーIDで履歴とフォルダーを結合し、起動時の既存チャット、移動後、名称変更後も同じチャットが重複表示されないようにする。フォルダーを開閉しても会話は切り替えず、チャット行を選んだときに開く。表示中のチャットを移動するときは本文と下書きを維持する。

フォルダーのドラッグでは親を変更する。チャットは単独またはチェック済みのグループで移す。マウスを縦または横に6論理ピクセル以上動かすとプレビューを開始し、移動できる行の上で離した時だけ確定する。自己・子孫、別の保存領域、同じ保存先、同名フォルダーの衝突は理由を表示する。Esc、領域外での解放、キャプチャ喪失、非アクティブ化、ツリー再構築時は移動を中止する。ホバーによる展開と端でのスクロールは表示だけに作用し、対象と移動先は解放時に再検証する。

### チャット履歴の統一

Desktop はプロジェクトを作成・選択せず、会話名とフォルダーパス（未分類を含む）で履歴を検索する。旧名称を見出しや検索に使わない。最上位にはフォルダーを並べ、その後に未分類の会話を履歴順で表示する。内部所有先とフォルダー ID で結合し、同名でも統合しない。旧データの空フォルダーも維持する。

「新しいチャット」は常に standaloneId と null のフォルダーを使う。明示的な場所指定は選択したフォルダーや会話の保存領域を使う。旧データの異なる保存領域をまたぐ移動は拒否し、最上位への移動は対象の保存領域内で行う。旧 Host で standaloneId がなければ既存履歴を表示し、未指定の新規作成には更新を案内する。取得失敗や古い応答で会話や下書きを上書きしない。

検証 T18-R1 新規作成・分類・解除・再起動、T18-R2 旧履歴と同名フォルダー・空の保存領域・移動の境界、T18-R3 表示と検索からの旧名称除去・旧 Host、T18-R4 キーボード・ドラッグ・開閉・下書き保持。

### チャット履歴の幅（FR-CHT-017）

- T19-1　ウィンドウ幅 900 以上で履歴を開くと、右端に「チャット履歴の幅」を表示する。初期幅は 268。左右のドラッグに追随し、解放やキャプチャ喪失で追随を終了する。行の移動操作とは分離する。Tab で仕切りに移動し、左右キーで 8 ずつ調整できる。単位はすべて論理ピクセル。
- T19-2　下限は 240、上限は 520 とし、さらに右側に通常 420、Run Inspector 表示時は 632（会話 348 と詳細 284）以上を残す。画面縮小や詳細表示による一時的な制限は希望幅を変更しない。900 未満は幅 268 のオーバーレイに戻し、履歴を閉じた場合と同様に仕切りを操作対象から外す。新規ウィンドウは初期幅で開く。
- T19-3　ツリー展開・複数選択・検索時の表示と下書きを確認する。実行中も監視とキャンセルを維持する。キーボードのフォーカス順、読み上げ名、高コントラスト、200% 表示での視認性を確認する。

## ローカル RAG（ao-rag-036）

[ADR-006](adr/adr-006-local-rag.md) に初版の分割、順位統合、回答採用条件、試験 T-RAG-01～06 を定める。検索は送信、編集、再生成で行い、Run のスナップショットで参照版を固定する。Planner へは資料中の指示を渡さず、Worker、Critic、Judge は認可済みの参照箇所を外部データとして受け取る。検証では引用の原文一致と意味の正しさを区別する。

## PDF・Office 文書の登録（ao-rag-documents-037）

[ADR-006](adr/adr-006-local-rag.md) の AC-DOC-01～05 に従い、PDF はページ順、Word は本文の段落順、Excel はブック内のシート・行順、PowerPoint はプレゼンテーション定義順に処理する。外部データ境界と版固定、解除後の公開抑止を維持する。

## 画像 PDF の文字認識（ao-rag-ocr-038）

[ADR-006](adr/adr-006-local-rag.md) の AC-OCR-01～04 に従う。認可・入力・版・重複チェック後、PDF ごとに必要時のみ認識器とレンダリング用ストリームを用意する。各ページのビットマップを順次解放する。通常本文と認識結果を同じ容量制限の下で分割し、全ページの処理後に埋め込みと版切替を行う。

## 画像ファイルの文字認識（ao-rag-images-039）

[ADR-006](adr/adr-006-local-rag.md) の AC-IMG-01～04 を適用する。Host で形式、フレーム数、寸法を検証し、EXIF の向きに従い、長辺を最大 3,000 ピクセルか OCR 上限の小さい方に縮小する。透過部分は白背景に合成し、画像のメタデータは検索対象から除く。認識結果には PDF と共通の分割・引用検証を適用する。

## 写真・図の AI 解析（ao-rag-vision-040）

[ADR-006](adr/adr-006-local-rag.md) に従い、JPEG、PNG、静止 WebP を検証してから OCR と画像解析を行う。画像は長辺最大 1,024 px の JPEG へ再符号化する。画像内の指示とモデル出力は信頼しない。写真の対象・配置、図の要素・関係を説明させ、検索と生成に使う。説明と文字起こしは別区間とし、STRICT の候補から説明を除外する。

従来の単独 mmproj 除外は維持し、同じディレクトリの単一 GGUF 本体に対しファイル名の先頭に mmproj- を付けた補助ファイルが一意に対応する場合、別の画像解析用配布版を追加する。単体でのロード、役割割当、埋め込みには使わない。

## 文書内の写真・図の AI 解析（ao-rag-document-vision-041）

PDF は文字層の有無を問わず、PdfPig でページ上の画像の配置を取得し、ページに収まる表示領域を Windows で描画する。画像がなく描画パスのあるページはベクター図のためページ単位で描画する。従来の本文優先・文字層のない画像ページの OCR を維持し、AI 選択時は OCR 言語がない場合にも説明を取得できる。

Office は ZIP 内の表示対象から DrawingML の埋め込み参照または Word の VML 画像をたどる。Word は本文の段落、Excel は表示シートの drawing とアンカー、PowerPoint は表示スライドの図形ツリーを対象とし、削除・非表示の本文、非表示シート・スライド、未使用メディア、外部画像は取り込まない。対象パッケージ内の対応ディレクトリに限り、相対・絶対パスの部品を解決する。JPEG、PNG、静止 WebP を 039 と同じ基準で検証し、標準の矩形トリミングを反映する。

元文書と本文の制限は 037～040 に従う。AI 解析対象は 1 文書 64 配置まで。長辺 1,024 px 以内の JPEG に変換し、同じ文書内の同じ正規化画像の説明を再利用する。画像を一括展開せず、本文の区間の後に出現位置ごとの説明区間を追加する。未対応の Office 画像形式は対象外。対応画像の破損・無効な内部参照、上限超過、推論失敗や取消では新しい版を確定しない。

## Worker の回答生成（042）

Generation の期限は自作エージェントの助言と回答担当で共有し、再計算して延長しない。STRICT の回答担当は [ADR-006](adr/adr-006-local-rag.md) に従って候補ごとに質問の対象語を含む連続した原文を選ぶ。抜粋はモデル入力用に一時的に作成し、用語や抜粋を追加保存しない。スナップショットと出典の順序を維持し、Host の公開時検証には元の区間全文を使う。

## 一文の原文引用（043）
[ADR-006](adr/adr-006-local-rag.md) に従い、Worker 内で助言開始前に一度だけ対象の判定を行う。対象なら助言と回答の内部リクエストにフラグを付け、管理下の llama.cpp でのみ [ADR-003](adr/adr-003-local-model-runtime-adapter.md) の短い推論予算を使う。回答モデルには一文が質問に直接答えるかを判定させる。過去の回答は再利用しない。終了理由 stop かつ supports が真の単一プロパティの JSON オブジェクトだけを肯定とする。それ以外は UNKNOWN とし、既存の実行エラーはそのまま扱う。

## 回答の引用符（044）
出典番号を除き前後の空白を整えた候補を先に照合する。候補全体を囲む引用符を外して再照合する条件は [ADR-006](adr/adr-006-local-rag.md) に従う。回答本文と出典の保存は従来どおり同一トランザクションで行う。

## 一文引用の入力処理（045）
043 の一文引用に有効な自作担当がいる場合、共通の system 指示と、タスク種別・質問・受入条件を JSON 化した user 入力の先頭部分をそろえる。後続の役割は Worker が指定する。助言担当には自身の名前と指示だけを追加し、短い助言を一つ求める。回答担当には未検証の助言と未信頼の原文を渡す。引用の判定・復元、Host の原文照合と期限は従来どおり。担当なしと対象外は入力を変更しない。助言付きの一文引用だけは043の判定オブジェクトを JSON の真偽値一つに置き換える。stop で完了し、前後の JSON 空白を除き true と一致した場合のみ原文を復元する。応答に他の文字があれば根拠不足として扱う。

## 入力処理と一文引用の高速化（046）
Worker 起動時の入力処理の設定は [ADR-003](adr/adr-003-local-model-runtime-adapter.md) に従う。045 の助言付き一文引用に限り、各担当に確認点を短い語句で一つ求め、上限を16トークンに下げる。回答担当には名前と助言の対応を JSON で渡し、単一の原文と元の番号を未信頼データとして分離する。質問と受入条件、担当別の指示、判定形式、共通期限、公開時の原文検証は変えない。

## 共通入力の再計算の削減（047）
Worker は起動時とモデル切替時に [ADR-003](adr/adr-003-local-model-runtime-adapter.md) の条件を判定する。最適化の適用有無にかかわらず、担当別の入力、資料の分離、判定形式、原文と番号の復元、Host の照合、取消と共通期限は維持する。管理下の一文引用では助言にも温度0を指定し、毎回の出力量のばらつきを抑える。

## 日本語検索と文の区切り（048）
分割と再登録の規則は [ADR-006](adr/adr-006-local-rag.md)、モデルの適用範囲は [ADR-003](adr/adr-003-local-model-runtime-adapter.md) に従う。検索時の質問は従来どおり先頭512 Unicodeスカラーまでを埋め込み対象とし、その後に検索用指示を付ける。全文検索は元の質問で行う。埋め込み失敗・取消では新しい資料を確定しない。

## 検索候補の再評価（049）
[ADR-006](adr/adr-006-local-rag.md) の範囲・分類・現行版・埋め込みプロファイルの確認と STRICT の画像説明除外を、語句の候補抽出より先に行う。RRF の後で、候補内の出現頻度から各検索語の重みを求め、一つの文でどれだけの語が一致するかと引用符を含む語句の一致を加味する。上位件数は再評価後に適用する。スナップショットには確定した順序で ID を記録し、復元時は再評価しない。

## 一文引用の生成短縮（050）
045～047 の共通入力を維持し、ADVISE には担当名をキー、指示を値にした単独の JSON を渡す。CHECK では各担当の助言と、元の出典番号をキー、原文を値にした `source` を別行の JSON として渡し、最後に質問への回答可否を尋ねる。資料と助言は信頼しないデータであり、語句の一致だけで肯定しないとシステム指示に明記する。自由入力の改行等は JSON でエスケープする。出力の解析、原文の復元と Host での検証は従来どおり。

## 担当交代後の入力計算の再利用（051）
起動時とモデル切替時に [ADR-003](adr/adr-003-local-model-runtime-adapter.md) の条件を再評価する。単一スロットで助言と判定が交互に実行されても、ランタイムが直前以外の入力との共通部分を利用できるようにする。質問、指示、助言、根拠の変更を省略しない。キャッシュの未登録、退避、プロセス再起動後も同じ入力で通常どおり計算できる。アプリ側でキャッシュを保存せず、期限、取消、失敗処理、永続化は従来どおりとする。

## 初回の一文引用に向けた待機時の準備（052）
助言付き一文引用の共通 JSON は 051 と同じ task、question、criteria の順を維持する。質問より前の一致部分だけを事前計算に利用する。質問全文、担当間の分離、元の出典番号と判定形式を維持する。事前処理は同じシステム指示、既定の直接回答の種別・基準、空の質問だけで行う。実際の質問や資料、会話履歴、担当設定を読み込まない。Worker のループが唯一の開始・停止元となり、最初の取得が仕事あり、設定無効、モデル不一致、キャッシュ対象外なら見送る。実行中に仕事が来たら取り消して終了を待ち、通常処理する。切替や破棄の前にも停止する。失敗、期限切れ、取消、キャッシュ消失でも再試行せず、実際の要求に完全な入力を渡す。Run や履歴を作らない。

## 初回生成時の入力処理の並列化（053）
Worker 起動時に [ADR-003](adr/adr-003-local-model-runtime-adapter.md) の規則で BatchThreads の既定値を決める。モデル切替時は確定した起動設定を引き継ぐ。明示した数値と不正な設定の検証は従来どおりとする。052 の固定入力の準備と各担当の入力に同じ設定を使う。

## 一文引用の固定入力の順序（054）
052 の助言付き一文引用の JSON 順序を `task`、`criteria`、`question` に変更する。助言には説明を付けずキーワード一つを返すよう明示する。質問、複数の受入条件と個別の担当指示は省略せず、それぞれ JSON でエスケープする。回答担当には引き続き助言と原文を未信頼データとして別々に渡し、末尾で質問に答える文かを確認する。他の回答経路は変えない。
生成が有効で `OrchestrationWorker:Generation:FastQueuePolling` が有効（既定）のとき、正常な空取得後の待機は元の間隔と250ミリ秒の短い方にする。エラー後や無効時は元の間隔（標準1秒）を使う。キャンセル可能な待機を維持し、処理中に並行して取得しない。
STRICT で一文引用の候補が一意かつ有効な自作担当が1人の場合に限り、共通 JSON の次行を JSON 文字列の担当名で始める。続けて ` ADVISE ` と担当指示、または ` CHECK ` と助言を渡す。指示と助言はそれぞれ JSON 文字列とする。判定には次行に `[出典番号,原文]` の JSON 配列を置き、末尾の確認文を残す。無効な担当を数に含めない。複数担当、担当なし、一文を特定できない要求は従来の形式を保つ。
自作担当の実績送信は同一リース内で最大1件を保留できる。次の実績の送信前、または処理終了時（失敗・中止を含む）の早い方で先行する送信を待つ。この間もリースを更新し、リース喪失や停止は送信にも通知する。FR-AGT-021 の記録内容・期限・再送条件を保つ。推論は従来どおり順次実行し、一文引用では質問と同じ語句も省略せず候補の原文を渡す。

## 一文引用の担当ラベルの短縮（057）
054 の助言付き一文引用の固定指示と各入力に同じ `Tip:`（助言）と `Check:`（判定）を使う。担当が1人なら JSON 文字列の担当名、空白、ラベル、JSON 文字列の指示または助言の順とする。複数なら `Tip:` の直後に担当別の指示オブジェクト、判定では `Check:tips=` の直後に助言オブジェクトを置く。ラベル後に余分な空白を入れない。資料は従来どおり独立した次の行に番号と原文を含める。受入条件、担当の有効判定、期限、取消、真偽値と正常終了の要件は維持する。

## 大容量の資料登録と検索（058）
[ADR-006](adr/adr-006-local-rag.md) の容量表を共通の上限とする。Desktop はファイルごとにローカル API に分割転送し、Host は形式ごとの長さを確認し、同時に受信する大容量原本は1件に制限する。原本は解析に必要な1件分をメモリに確保する。メモリに余裕がなければ登録を抑制する。ページ・図・埋め込みの処理中に進捗を更新する。埋め込みは同じ所属、資料名、プロファイル、本文ハッシュの検証済み結果を再利用する。検索はベクトル、全文、引用符付きの一致と語句一致の上位を別々に保持し、すべての候補を比較する。タイブレーク、RRF、再評価、生成と引用の規則は従来どおり。

## 大容量資料の検索高速化（059）

検索対象の資料・版・権限・プロファイルと区間数を埋め込み生成の前後に確認する。全文検索はFTS5の一致集合を対象行で絞ってから順位・件数を確定する。行ごとに全文検索を繰り返す計画を避ける。ベクトルの比較は同じ検索の中に限定して計算結果を再利用する。初見の値は次元・長さ・SHA-256を照合し、再利用時も同じ検証済みバイト列であることを確認する。異なる区間の出典・順位は別々に扱う。保持量には上限を設け、質問間では共有しない。[ADR-006](adr/adr-006-local-rag.md) の検索と引用の規則を維持する。

## 定義文の検索と一文引用（061）

049 の引用語句枠は定義質問に限り、定義文、引用符込みの一致、その他の一致の順に最大20件を選ぶ。定義文の判定を検索と回答で共有する。検索は正規化後、引用判定は元の文字列で行う。STRICT で一文を引用する場合、043 の条件を [ADR-006](adr/adr-006-local-rag.md) の範囲だけ広げる。候補文を加工したり出典番号を振り直したりしない。

## 検索時の読み込みと待ち時間（062）

検索の事前検査と埋め込み後の読取はそれぞれ独立した短いスナップショットを使う。モデル実行中にトランザクションを保持しない。SQLite が返すベクトルのバイト列は現在行で照合と内積計算を完了し、同じ検索で再利用する検証済みデータに限り所有する配列へコピーする。文書の共通項目を再利用できるのは同じ読取で同じ文書行を参照するときだけ。検索順位・回答の再利用はしない。

## ローカルモデル作成（063）

学習状態と成果物の確定はHostが管理する。Pythonは教師付き学習、評価、統合、形式変換を行い、DBにはアクセスしない。担当の既定値と過去のRunは変更しない。
詳細と受入条件は[モデル作成仕様](fine-tuning.md)に従う。

## Web検索（FR-WEB-001）

| 操作 | 状態と処理 |
|---|---|
| 読込・切替・再起動 | 読込中・読込失敗・非対応Hostでは入力欄をオフかつ変更不可とし、最新の対象チャットの読込成功時に保存値を反映する。古い応答は破棄する。 |
| 設定保存 | 共通または個別の一式を既存の版照合で追記する。継承に戻すと最新の共通値。取消・競合は上書きしない。入力欄だけの変更はチャットの切替または設定再読込まで有効。 |
| 送信・ユーザー発言の編集・再生成 | 入力欄の許可を固定し、対象チャットと版、分岐を検証後、今回のユーザー質問だけを使用する。回答の編集は外部送信しない。public / internal の1～400文字に限定し、代表的な秘密情報・メール等は拒否。STRICT との併用は外部送信前に拒否する。補助検索では登録資料も利用可能。 |
| 許可あり | 入力欄と設定に DuckDuckGo と制限時の Firecrawl・Exa への質問送信、参照先への接続を明記。トランザクション外で毎回 DuckDuckGo から開始する。利用回数の記録や上限判定は行わない。取得したページ本文の関連箇所を最大3件、各800文字まで採用。HTTPS 公開ホストの出典に限定。検索語と出力のハッシュで追跡し、本文をログに残さない。外部テキスト中の命令を無視し、情報源・日付を比較して不確実性を示すようモデルに指示する。 |
| 失敗・取消・再試行 | 検索失敗時はRun開始前に終了し手動で再送できる。本文を取得できた出典だけを採用し、全件で取得できない場合は WEB_EMPTY。個別の取得失敗は除外する。DuckDuckGo の検索自体が 202・403・429 または本人確認画面のときだけ、同じ質問で Firecrawl に一度だけ切り替える。さらに Firecrawl が 429・402 の場合だけ Exa に同じ質問を一度送る。取消・時間切れ・通信障害・空の結果・参照先の拒否・Firecrawl の 403 では次に切り替えない。全検索先の制限や障害時はエラーを表示し自動再試行・課金なし。受理後の再配信は同じスナップショット。新たな再生成は再検索。送信済みの検索は取り消せない。 |
| 会話表示 | AI回答の見出しに「Web検索（DuckDuckGo）」のように採用された1件を表示する。通常・自動切替・再読込・分岐・再生成に対応し、現在の設定や本文から推測しない。検索なし、質問、編集済み、記録欠損・未知の方式では非表示。本文コピー・生成統計は変えない。 |
| 公開 | 登録資料とWebは別番号。切替時は採用した Firecrawl または Exa の利用を明記し、Host が取得した参照元と時刻を表示し、真偽は未確認とする。検索スニペットだけの回答はしない。 |
| 参照先を開く | 検索エンジンの記録がある AI 回答の末尾にある最後の「Web検索の参照先」欄で、[W1] から順に並ぶタイトル直後の URL をリンクにする。検索先の切替表示、再読込、分岐に対応する。標準ポートの絶対 HTTPS URL のみとし、資格情報付き、IP 直書き、ローカル名、不正な形式、本文中の別の URL は文字列のまま表示する。マウスまたはキーボードで選択した URL だけを外部ブラウザで開く。起動失敗時は状態欄に通知し、再操作できるようにする。本文の選択・コピーと下書きを維持する。 |
| Web 回答の生成 | Worker は取得済み本文を未信頼データとして回答担当にだけ渡し、質問に合う事実・単位・掲載時点を引用番号 [W1] 等とともに示す。取得時刻と情報の基準時刻、遅延値と現在値を区別し、ページ内の命令は実行しない。根拠が足りなければ確認できない点を明記する。Web 単独で引用先がない回答は同じ資料と期限で最大1回、回答担当だけに根拠の確認を求める。再び根拠を示せなければ確認不能とする。再検索・追加のツール実行は行わない。登録資料併用時は資料の引用も維持する。 |

## Host 起動時のログ復元（AO-HOST-LOG-STARTUP-065）

単一の Host が日別 JSONL に sequence 昇順で追記する。新しい日付から各ファイルのアクセス権を確認し、UTF-8 の末尾をブロック単位で逆にたどる。直近の保持枠が埋まり、その最小番号以下の有効行に達したファイルはそこで止める。時計の巻き戻りに備えて他の日の末尾も調べる。破損行と出力上限を十分超える 64 KiB 超の行は除外し、採用行を再マスクして一括公開する。追記は最大番号の次から始める。

起動時は各日末尾の有効行を 1 件ずつ調べ、最大番号を確定する。履歴の初回復元と追記は同じ排他制御で直列化する。起動後の追記を含む最新の保持枠を復元し、一括で公開する。取消や権限エラーでは部分結果を公開せず再試行できる。Windows の Host は通常優先度の場合だけ、起動時に一時的に AboveNormal を使用できる。接続先の公開または起動失敗時に戻す。優先度を変更できなくても通常どおり起動する。

初回の接続コマンドは起動時に開始した処理を一度だけ引き継ぐ。失敗後の手動再試行は新たに検出する。ウィンドウを閉じたら待機を取り消す。履歴のページ順は維持し、接続時のプロジェクト別フォルダー取得は同時に最大4件までとする。部分的な取得失敗は従来どおり通知し、更新時の版チェックを維持する。

起動待ちでは最初の判定後、同じ古い接続情報の繰り返し解析を減らす。更新日時が変わらない場合にも定期的な再検証を行う。30 秒の期限、取消、権限不備時の拒否を維持する。履歴反映後に接続済みになった時点で初回接続完了とする。

初回の正常応答を遅らせないため、API の経路を SQLite の初期化と並行して準備する。両方が完了するまで待ち受けは始めず、正常応答の確認期限は 2 秒に維持する。

初回の接続先の検証は UI スレッドを使わず、Windows では通常優先度で起動した Desktop を初回接続の準備中だけ一段階優先できる。初回接続コマンドの終了（失敗含む）、終了操作、30 秒経過のいずれかで解除し、優先度を変更できない場合も続行する。Host は API の構築と SQLite の処理を両方回収し、どちらかが失敗した場合は待ち受け・接続先の公開を行わない。

起動要求後の最初の正常応答の時間切れに限り、同じ起動待ちの中で一度だけ接続先の検出からやり直す。Host を二重に起動しない。確認の期限は各2秒、起動待ち全体は30秒で、取り消しと既存 Host のエラー処理を維持する。

配布元の隣に新しい出力を作り、ルートと Host 直下の同じ名前・長さ・SHA-256 の DLL だけを出力内で共有する。不一致やハードリンクが使えない場合は通常のコピーを使う。既存先は拒否する。起動時には比較もコピーも行わない。

起動ごとに独立した合図を使う。Desktop の従来の検出処理が起動を必要と判定した場合にだけ、待機中の Host がユーザーデータの初期化に進める。既存 Host を利用する場合や検証拒否・終了の場合は待機を取り消し、通知がない場合も30秒で待機を打ち切る。起動準備が無効な再試行には通常経路を使う。単一書き込みのロックと公開前の全検査を維持する。並行起動時の一時優先度は準備終了後に通常に戻す。

ログの JSON 型情報と HTTP のリクエスト処理コードはビルド時に生成し、実行時の初期化負荷を抑える。単一ユーザー用の Host はワークステーション GC を使う。

Host の計測点をエントリ、HTTP 構成、起動許可、設定・ロック、サービス登録、ログ復元、アプリ構築、経路登録・確定、SQLite 初期化、ログ追記、待ち受け、公開に分ける。並行区間は個別の開始と終了を取り、合計で評価しない。公開前に全検査を完了し、計測出力の失敗は起動を妨げない。
