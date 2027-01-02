# AI Orchestration Application Basic Design

## 1. Document information

| Item | Value |
|---|---|
| Document | Basic design specification |
| Product | Windows local AI orchestration application |
| UI platform | C# + WinUI 3 + Windows App SDK |
| Runtime | .NET 10 or later supported LTS, version-pinned |
| Distribution | Signed MSIX, self-contained x64 for MVP |
| Status | MVP baseline design |

## 2. Purpose

本書は[要件定義書](requirements-specification.md)を実現するシステム全体構成、Process境界、画面、主要機能、運用境界を定義する。Class、Schema、Endpointの詳細は各詳細文書へ委譲する。

## 3. Architecture decisions

| ID | Decision | Rationale |
|---|---|---|
| AD-001 | Windows GUIはWinUI 3で実装する | Windows Native UI、XAML、Windows App SDKとの統合 |
| AD-002 | GUI、Local Host、CLI、WorkerをC#/.NETで統一する | 型、Library、運用、Testを統一する |
| AD-003 | Clean ArchitectureとDDD境界を採用する | Model/DB/UI/Framework交換性を保つ |
| AD-004 | GUIとCLIはLocal Hostの同一Application APIを使用する | Use Caseの重複を防止する |
| AD-005 | Local HostとModel RuntimeはLoopbackだけでListenする | Local-only推論を強制する |
| AD-006 | Application-managed SQLiteを正本とし、RAG Vector Indexを再構築可能なAdapterとして分離する | 配布先のDB構築を不要にしつつ、正本と派生Indexの責務を分ける |
| AD-007 | MVPのQueue/Outbox正本はSQLiteとし、Local Host内の単一Writerが更新する | SQLiteの単一Write transaction制約を守り、Worker間競合を決定論的に直列化する |
| AD-008 | Model Catalog/RuntimeはPort/Adapterで分離する | Provider固有差分をDomain/Application層から隔離する |
| AD-009 | 長時間/危険ToolはSandbox Worker Processで実行する | UI/Hostの安定性と権限分離 |
| AD-010 | signed MSIX self-contained x64をMVP配布形式とする | Runtime同梱とWindows標準Install/Uninstall |
| AD-011 | Hugging Face Hubを標準Model Sourceとし、Repository IDまたはURLをCatalog Adapterで正規化する | Sourceを統一しつつDomainをProvider SDKから分離する |
| AD-012 | Hard Filter、Feature Extractor、交換可能なRouting Policy、Outcome Recorderを分離する | MVPの決定論的RoutingからPost-MVPの学習済みPolicyへ安全に差し替える |
| AD-013 | Message編集と途中再生成は既存履歴を上書きせず、新しいBranchとして保存する。再生成ではHostが対象の質問を特定し、その質問までを引き継ぐ | 監査、再現、比較、学習データの整合性を保つ |
| AD-014 | OSログイン時自動起動はMSIXのユーザー単位Startup Taskを使い、既定OFFとする | 管理者権限を要求せず、ユーザーがWindows/App設定から制御できるようにする |
| AD-015 | MVP Workflow EngineはSQLite Queue/Lease/Outboxを正本とする独自C#永続State Machineとする | 既存の単一Writer、Version、Event順序、再送/再起動契約を唯一のAuthorityとして維持する |
| AD-016 | MVP Model Runtime境界はProvider非依存PortとLoopback限定OpenAI互換Adapterとし、Runtime自体は外部Install/明示設定とする | Domain/ApplicationをRuntime製品から分離し、Cloud/LAN fallbackを禁止する |
| AD-017 | Application所有RuntimeはProcess lifecycleごとの256-bit API key file、Bearer認証、非Browser CORS、Current-user ACL、所有Process停止を必須とする | Loopback上の無認証ServiceとLocal browser abuseを防ぎ、Secret/Process cleanupのAuthorityを一意にする |

AD-015/016の詳細は[ADR-002](adr/adr-002-durable-workflow-engine.md)と[ADR-003](adr/adr-003-local-model-runtime-adapter.md)を参照する。

WinUI 3はWindows App SDKに含まれる新規Windows Desktop App向けUI frameworkである。[Microsoft Windows app documentation](https://learn.microsoft.com/windows/apps/)

## 4. Target environment

### 4.1 Development environment

| Category | Standard |
|---|---|
| OS | Windows 11 x64, latest supported servicing level |
| IDE | Visual Studio 2026 with WinUI application development workload |
| SDK | .NET 10 SDK or later supported LTS |
| UI SDK | Windows App SDK latest stable approved by project |
| Language | C#, XAML, PowerShell for operational scripts |
| Package management | NuGet with Central Package Management and lock files |
| Database | Application-managed SQLite、Microsoft.Data.Sqlite |
| Model runtime | Project-approved local runtime implementation |
| Version control | Git |
| Test | xUnit, Microsoft testing/runtime-compatible UI test tools, integration fixtures |
| Packaging | MSIX, code signing certificate |

Microsoftの2026年時点のWinUI 3 quick startはVisual Studio 2026、.NET 10 SDK以降を前提としている。[WinUI 3 quick start](https://learn.microsoft.com/windows/apps/get-started/start-here?tabs=stable)

### 4.2 Runtime environment

| Item | MVP requirement |
|---|---|
| OS | Windows 11 x64 |
| CPU | x64、使用Runtimeが要求する命令Set |
| RAM | 16 GiB以上を推奨。実際の要件は選択Modelごとに表示 |
| GPU | 任意。GPU使用Modelの場合は対応Driver/Runtimeが必要 |
| VRAM | Modelごとに見積もり。最低値をApplication全体の固定要件にしない |
| Disk | App/DB領域に加えてModel/Artifact領域をユーザーが指定 |
| Network | Offline利用可。Model検索/Download、Web、GitHub時のみ必要 |
| Database | `%LOCALAPPDATA%\AiOrchestration\data\ai-orchestration.db`。Current-user file accessのみ、Network listenerなし |

### 4.3 Version policy

- `.NET SDK`は`global.json`で固定する。
- NuGetは`Directory.Packages.props`で集中管理し、restore lock fileをCommitする。
- Windows App SDKはStable channelだけを本番採用する。
- Model Runtime Adapterは対応API Version範囲をManifestへ記録する。
- SQLite native library、Microsoft.Data.Sqlite、Schema version、Vector Index Adapter versionをRelease manifestへ固定する。
- Version更新はEvaluation Dataset、Migration、Packaging Testを通過してから配布する。

## 5. System context

```mermaid
flowchart LR
    U["User"] --> D["WinUI 3 Desktop App"]
    U --> C["C# CLI"]
    D --> H["C# Local Host API"]
    C --> H
    H --> O["Orchestration Application Services"]
    O --> W["Orchestrator Worker"]
    O --> T["Tool Sandbox Worker"]
    O --> M["Local Model Runtime Adapter"]
    M --> L["Installed Local Models"]
    O --> RP["Routing Policy Port"]
    O --> I["Image Intake / VLM Adapter"]
    O --> HC["Hugging Face Catalog Adapter"]
    HC -. HTTPS on demand .-> HF["Hugging Face Hub"]
    O --> R["RAG Service"]
    R --> V["Rebuildable local vector index"]
    R --> P["Application-managed SQLite"]
    O --> P
    O -. optional .-> Q["Redis-compatible Cache Adapter"]
    T --> MCP["MCP / Tools"]
    T --> FS["Registered Project Folders"]
```

MVPの最初のWorker生成Sliceでは、Orchestrator Workerが認証済みLocal HostからTask Attemptと保護対象のTask実行入力を取得し、明示設定済みのApplication所有RuntimeへText生成だけを要求する。Model呼出し中もRun work Leaseを更新し、Lease喪失またはRun取消を検出した場合はCaller cancellationを伝播して結果をCommitしない。成功した公開Textまたは正規化された安全なErrorだけをLocal Hostへ返し、Local HostがSQLiteのTask/Attempt/Event/Outbox更新を所有する。

このSliceは固定の`worker-task-text-v1` Prompt Template、`model_default`、Text-only、逐次1 Attemptに限定する。後続のTask outcome Sliceは、全Task成功時に唯一のDAG終端Taskの保存済み公開結果を回答候補として参照し、Runを`criticizing`へ渡す。Task試行上限失敗時だけRunを`failed`へ終端化する。

Provider非依存の`critic-context-v1`と`critic-result-v1`は引き続きLocal Hostの唯一のReview Authorityとする。明示的にCritic生成を有効化したOrchestrator Workerだけが`run.review.v1`を取得し、Leaseを更新しながら保護Contextを固定`critic-review-v1` PromptでApplication所有Local Runtimeへ渡す。初回の構造不正は同一Deadline内で最大1回だけ修復し、厳格に検証済みの結果だけを既存Commit境界へ渡す。Context上限、最終不正、Runtime障害は安全な失敗CodeでRun/review workを原子的に失敗終端化する。`accepted`は`verifying`、修正可能な`revision_required`はRun revision予算を1消費して`revising`、重大Safety拒否または予算枯渇は`failed`へ進む。

最初のVerifier SliceはModel Runtime、Network、任意Commandを使用しない。`Verifier:Enabled=true`のWorkerだけが`run.verify.v1`を取得し、有効Lease下で回答候補を`verification-context-v1`として読む。候補全体を1件のbounded Claimとし、全体がDecimal算術式なら`decimal-arithmetic-v1`、JSON Object/Array候補なら`json-syntax-v1`で検査し、それ以外は`unsupported-v1/not_run`とする。Local Hostは`verification-result-v1`を再検証し、Batch/Claim/Verification、Run=`judging`、verify work完了、`run.judge.v1`、公開件数Event/Outboxを原子的に保存する。JSON Schema、SQL、Code、URL、File、RAG、Citation、複数Claim抽出、Revision実行は後続Sliceとする。Judge実行と最終回答公開は下記の Chat 最終回答経路で扱う。

## 6. Process architecture

### 6.1 Process list

| Process | Technology | Responsibility | Privilege |
|---|---|---|---|
| `AiOrchestration.Desktop.exe` | C# + WinUI 3 | UI、Window lifecycle、Notification、Local Host管理 | Standard user |
| `AiOrchestration.Host.exe` | C# + ASP.NET Core | Local API、Use Case、認証、状態配信 | Standard user |
| `AiOrchestration.Orchestrator.Worker.exe` | C# Worker Service | Workflow実行、Checkpoint、Model/Tool Dispatch | Standard user |
| `AiOrchestration.Tool.Worker.exe` | C# Worker + child processes | Sandbox Tool実行、Timeout、Resource制限 | Restricted where possible |
| `AiOrchestration.Cli.exe` | C# console | Script/terminal interface | Current user |
| Local Model Runtime | Adapter dependent | Model load/unload/inference | Standard user |
| SQLite persistence host | In-process Microsoft.Data.Sqlite | Durable state、Event、Queue、Embedding Metadata | Local Host/current user |
| Optional cache process | Redis-compatible | Cache、Pub/Sub、distributed lease | Local only |

### 6.2 Startup sequence

```mermaid
sequenceDiagram
    participant D as Desktop
    participant H as Local Host
    participant DB as SQLite writer
    participant W as Worker
    participant MR as Model Runtime

    D->>D: Single-instance check
    D->>H: Start child process if absent
    H->>DB: Connectivity and schema check
    H->>H: Create session token and endpoint file
    H->>W: Start/attach worker
    W->>DB: Recover leases and paused runs
    H->>MR: Runtime capability/health probe
    H-->>D: Ready or degraded status
    D->>H: Open workspace
```

起動失敗時もGUIはError pageを表示できる。DB未起動、Migration失敗、Runtime未設定、Model未Installを区別し、修復Actionを提示する。

### 6.3 Communication

- Desktop/CLIとHostは`127.0.0.1`上の動的PortでHTTP/2またはHTTP/1.1を使用する。
- HostはPortと短期Session tokenをCurrent userだけが読めるEndpoint fileへ保存する。
- DesktopとCLIはModel Runtimeへ直接アクセスしない。
- HostとWorkerのCommand/EventはDB Outbox/Queueを正本とし、進捗通知はSSEを使用する。
- Model StreamingはHostが正規化し、SSEとしてDesktop/CLIへRelayする。
- Tool Workerは入力Artifact参照とCapability tokenだけを受け取る。

## 7. Layer architecture

```text
src/
├── AiOrchestration.Domain/
├── AiOrchestration.Application/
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
tests/
├── AiOrchestration.Domain.Tests/
├── AiOrchestration.Application.Tests/
├── AiOrchestration.Contract.Tests/
├── AiOrchestration.Integration.Tests/
├── AiOrchestration.Security.Tests/
└── AiOrchestration.Desktop.Tests/
```

### 7.1 Dependency rules

```mermaid
flowchart LR
    Desktop --> Presentation
    Presentation --> Client
    CLI --> Client
    Client --> Contracts
    Host --> Application
    Worker --> Application
    Infrastructure --> Application
    Application --> Domain
    Application --> Contracts
```

- DomainはWinUI、ASP.NET Core、Microsoft.Data.Sqliteを含むPersistence Provider、Model Runtime SDK、MCP SDKを参照しない。
- ApplicationはUse Case、Port、Policy、DTO mappingを保持する。
- InfrastructureはApplication Portを実装する。
- Contractsは外部公開DTO、Event、Error code、JSON Schemaを保持する。
- ClientはLocal Host API/SSEへの型付きアクセスを提供し、Contracts以外の内部層を参照しない。
- PresentationはUI framework非依存のViewModel、Command、UI dispatch abstractionを保持し、ClientとContractsだけを参照する。
- DesktopはPresentationを構成し、Desktop/CLIはClientを介してLocal Hostを呼び出してApplication/Infrastructureを直接参照しない。

## 8. Main components

| Component | Responsibility |
|---|---|
| Project Management | Project、Folder、Instruction、Git context |
| Conversation Management | Chat Folder、Chat、Message、System Prompt Version、Message Branch、Resume、途中再生成、Fork、Archive、画像Attachment |
| Complexity Router | Simple/Standard/Complex routeとBudget選択 |
| Routing Policy | Hard Filter後の候補をVersion付きPolicyで採点し、選択理由を記録 |
| Routing Learning Foundation | Feature Snapshot、Decision、Outcome、評価指標、Policy Registry、Replay |
| Workflow Engine | State machine、Task DAG、Retry、Checkpoint |
| Agent Runtime | Role Prompt、Context、Structured output |
| Model Center | Hugging Face Catalog、URL解決、Compatibility、Download、Install、Probe、Assignment |
| Model Router | Installed modelからRole/Resourceに適合するModel選択 |
| Local Model Supervisor | Process、Load/Unload、Queue、RAM/VRAM監視 |
| Multimodal Intake | JPEG/PNG/WebP検証、Metadata抽出、VLM入力の正規化 |
| Tool Gateway | Tool registry、Schema、Permission、Approval、Audit |
| RAG | Ingestion、Chunk、Embedding、Hybrid retrieval、Citation |
| Verifier | Claim別の決定論的検証 |
| Judge | Requirement coverage、Evidence、Safetyに基づく採否 |
| Evaluation | Dataset、Run、Metrics、Comparison |
| Audit/Telemetry | Structured log、Trace、Metric、Redaction |

## 9. Domain areas

| Bounded context | Main aggregates |
|---|---|
| Project | Project, ProjectFolder, ProjectInstruction |
| Conversation | ChatFolder, Chat, Message, MessageBranch, SystemPromptVersion, Attachment |
| Orchestration | Run, Task, Attempt, Checkpoint |
| Agent | AgentDefinition, RoleAssignment, AgentExecution |
| Model | ModelPackage, ModelVariant, Installation, RuntimeProfile, ModelCapability |
| Routing | RoutingPolicyVersion, RoutingDecision, RoutingCandidate, RoutingOutcome, PolicyPromotion |
| Tool | ToolDefinition, ToolGrant, ToolCall, Approval |
| Evidence | Claim, Evidence, Verification, Citation |
| RAG | RagSource, RagDocument, RagChunk, IngestionJob |
| Evaluation | Dataset, EvaluationCase, EvaluationRun |
| Memory | MemoryItem, Scope, RetentionPolicy |

## 10. Main functional flows

### 10.1 Run execution

```mermaid
flowchart TD
    A["User request"] --> B["Normalize requirements"]
    B --> C["Feature extraction"]
    C --> HF["Capability / safety hard filters"]
    HF --> RP["Versioned Routing Policy"]
    RP -->|Simple| D["Single model proposal"]
    RP -->|Standard/Complex| E["Planner task DAG"]
    E --> F["Worker execution"]
    D --> G["Verification policy"]
    F --> H["Critic"]
    H -->|Revision| F
    H -->|Accepted| G
    G --> I["Judge"]
    I -->|Retry within budget| F
    I -->|Approval required| J["Human approval"]
    I -->|Accepted| K["Public final answer"]
    K --> O["Outcome / quality event"]
    J -->|Approved| F
    J -->|Rejected| L["Cancelled"]
```

Standard/Complex routeでは、Orchestrator Workerが有効なRun work Leaseを更新しながらLocal Hostから保護された依頼Contextを取得し、明示設定済みのApplication所有Local Runtimeへ固定Planner Promptを送る。モデル呼出しはDB transaction外で行い、JSON出力は既存`task-plan-v1`境界でDAG、上限、Capability、Riskを再検証する。構造不正の修復は最大1回とし、検証済みPlanだけを`planning -> executing`へCommitする。取消またはLease喪失は生成を中止し、最終不正/Runtime失敗は本文を保存せず安全なCodeでRun/workを失敗終端化する。

### 10.2 Model installation

```mermaid
flowchart TD
    S["Search Hugging Face or enter URL"] --> N["Normalize repository and revision"]
    N --> D["Model details"]
    D --> V["Select variant/quantization"]
    V --> H["Hardware compatibility"]
    H -->|Incompatible| X["Disable install with reason"]
    H -->|Compatible| L["License confirmation"]
    L --> Q["Download queue"]
    Q --> C["Checksum verification"]
    C -->|Mismatch| F["Failed and quarantined"]
    C -->|Valid| I["Install/register"]
    I --> P["Capability probe"]
    P --> R["Ready / Ready with warnings"]
    R --> A["Role assignment"]
```

Hugging Faceから取得する`repo_id`、Revision、License、File metadataは信頼済み入力とみなさない。Install前にRevisionを不変Commitへ解決し、許可されたRedirect、File size、Content type、Checksum、保存先を検証する。Gated/Private repositoryはユーザーが取得権限を持つToken参照を明示設定した場合だけ扱う。

### 10.3 Tool execution

```mermaid
flowchart LR
    A["Agent request"] --> S["Schema validation"]
    S --> P["Permission and risk policy"]
    P -->|Approval| H["Human decision"]
    P -->|Allowed| W["Sandbox worker"]
    H -->|Approved| W
    H -->|Rejected| X["Denied result"]
    W --> V["Output validation"]
    V --> E["Evidence / artifact"]
    E --> A
```

## 11. WinUI 3 application design

### 11.1 Window and navigation

MVPはSingle main windowを基本とし、`NavigationView`で主要領域を切り替える。ApprovalとModel detailはDialogだけに閉じず、履歴と再表示が必要なためPageを持つ。

```text
MainWindow
├── Projects
│   ├── ProjectListPage
│   └── ProjectWorkspacePage
├── Chat
│   ├── ChatFoldersPane
│   └── ChatPage
│       ├── SystemPromptEditor
│       ├── ConversationPane
│       ├── RunInspectorPane
│       └── ImageAttachmentPicker
├── Runs
│   └── RunDetailPage
├── Models
│   ├── ModelCatalogPage
│   ├── ModelDetailPage
│   ├── InstalledModelsPage
│   └── RuntimeMonitorPage
├── Approvals
│   └── ApprovalCenterPage
├── RAG
│   └── RagSourcesPage
├── Evaluation
│   └── EvaluationPage
└── Settings
    └── SettingsPage
```

### 11.2 Screen list

Chatは左側に検索可能な履歴とフォルダー操作、上部に実行Profile、中央に会話、下端に入力と接続案内を配置する。Run Inspectorは初期状態で閉じ、狭幅では履歴をオーバーレイ、詳細を会話と切替表示する。役割ごとのモデルが実行前に未確定ならその旨を示す。

履歴と会話の境界に、マウスとキーボードで操作できる幅調整用の仕切りを配置する。ツリーと検索結果は同じ幅を使う。ウィンドウごとに希望幅を保持し、会話と Run Inspector の表示に必要な幅を確保する。狭幅のオーバーレイは従来の幅と操作を維持する。


| Screen | Main information/actions |
|---|---|
| Project list | Search、Create、Pin、Archive、recent access |
| Project workspace | Folder、Primary、Repository、Chat、Instruction、Config |
| Chat | Folder、System Prompt、JPEG/PNG/WebP、本文の範囲選択とコピー（FR-CHT-018）、Message編集、途中再生成、streaming、Citation、Cancel |
| 発言下の操作（FR-CHT-019） | Desktopは回答の生成統計を小さな丸角ラベルで示し、その下に分岐、コピー、編集、削除を並べる。ユーザー発言は操作のみ。Hostが履歴を管理し、分岐・削除で残る回答の統計は元の生成記録から取得する。クリップボードはDesktopで扱う。 |
| Chat Split View | ConversationとRun/Task/Model/Log詳細を同時表示し、狭幅では単一Paneへ切替 |
| Run detail | Phase、Task DAG、Agent/Model、Tool、Retry、Verification、Error |
| Model catalog | Search、Filter、recommendation rationale、compatibility |
| Model detail | Revision、Variant、License、Resource、Install |
| Installed models | Load、Unload、Update、Delete、Role references |
| Runtime monitor | Process、Queue、RAM/VRAM、Context、Token/s、Health |
| 使用モデルの履歴（FR-AGT-021） | Workerがモデルの最初の応答時に実績を報告。HostがリースとRunの段階を確認してSQLiteに保存。Desktopは会話別に読み取る。 |
| チャット実行状況（FR-AGT-020） | Workerが生成ごとにRun・役割・処理段階を報告し、Hostがメモリ上で集約。Desktopが選択中のRunと照合する。永続履歴とモデル設定には影響しない。 |
| 失敗時のモデル名（FR-AGT-032） | Workerが生成に使ったセッションのファイル名を報告し、Hostが失敗した担当に対応する名前を返す。現在の設定やライブ表示は参照しない。 |
| 失敗の確認（FR-AGT-031） | HostがRun終了理由と確定したタスクの記録から担当と原因を返す。Desktopのチャットとモデル履歴は同じ日本語の説明を使う。 |
| 自作エージェント（FR-AGT-030） | 共通・チャット別のAI設定に名前、指示、利用チェックとモデルを持つ担当を追加する。Workerは有効な担当を順番に呼び、得た助言を踏まえて回答する。担当はツール、承認、検証、ルーティングの権限を持たない。 |

| 次回のAIの直接編集（FR-AGT-029） | Desktopは選択中チャットの見出し下で概要と編集を切り替える。AI設定と同じモデル選択・既定名・版照合を使い、保存先を対象チャットに限定する。 |
| AI設定の既定モデル名（FR-AGT-028） | 共通・チャット別のモデル選択欄でも「次回のAI」と同じWorkerの既定名を使い、選択中の役割に合わせて表示する。保存する値は既定のままとする。 |
| チャットのAI設定表示（FR-AGT-026） | Desktopは選択中のチャットの保存済み設定とモデル一覧を既存のLocal APIから読み、見出し下に次回の役割とモデルを表示。既定のモデル名（FR-AGT-027）はWorkerが報告する役割ごとの既定値から取得する。現在ロード中のモデルや実績とは独立させる。 |
| チャット別AI設定（FR-AGT-024） | Desktopのチャット見出し「AI設定」で共通設定の継承または個別設定を選択。Hostはチャット単位の設定を優先し、Run作成時に確定する。 |
| 役割の選択（FR-AGT-023） | HostがRun作成時に利用する役割を固定する。任意のAIを省略してもWorkerとVerifierは維持し、設定で省略した役割はモデル履歴に明記する。 |
| 役割別モデル（FR-AGT-019、FR-AGT-022） | Desktopから認証済みLocal Hostへ全チャット共通の設定を保存。オンでは役割別、オフでは単一の指定（FR-AGT-025）を新規Runに適用する。WorkerはRunに紐づく指定を起動設定より優先する。 |
| Role assignments | `fixed/auto/disabled`、Capability、Evaluation。Workerの固定割当は生成役割別に設定し、同時に保持する推論プロセスは1つ（FR-AGT-018） |
| Approval center | Risk、target、argument diff、effect、Approve/Reject |
| RAG sources | Source、Version、scope、ingestion status、reindex |
| Evaluation | Dataset、configuration、metrics、comparison |
| Settings | Storage、Runtime、Network、Log、Backup、Theme、OSログイン時自動起動 |

### 11.3 MVVM

- ViewはXAMLとUI interactionだけを扱う。
- ViewModelはObservable state、Command、Validationを扱い、DB/HTTPへ直接アクセスしない。
- Use Case clientはCancellationTokenとProgress/Event streamを公開する。
- UI threadへのDispatchはPresentation Adapter内で行う。
- Navigation parameterはIDだけを渡し、大きなDomain objectを保持しない。
- ViewModel破棄時にEvent subscriptionとCancellationTokenSourceを解放する。

### 11.4 UX status mapping

| Internal state | UI label |
|---|---|
| accepted/routing/planning | 受付・計画中 |
| executing/revising | 実行中 |
| criticizing/verifying/judging | Review・検証中 |
| awaiting_approval | 承認待ち |
| paused | 一時停止 |
| completed | 完了 |
| failed | 失敗 |
| cancelled | キャンセル |

`unknown`, `not_run`, `failed`, `contradicted`は異なるIconとTextで表示し、Colorだけに依存しない。

### 11.5 Accessibility

- Interactive controlへAutomationProperties.Nameを設定する。
- Keyboard focus orderとShortcutを定義する。
- High contrastと200% scalingを確認する。
- Streaming更新をScreen readerへ過剰通知しない。
- Risk/Verification状態をIcon、Text、Automation help textで表現する。

## 12. CLI design overview

CLI名は`localai`を仮称とする。GUIと同じHost APIを使用し、Host未起動時は安全に起動する。

```text
localai project ...
localai chat ...
localai run ...
localai models ...
localai tools ...
localai rag ...
localai eval ...
localai logs [--follow]
localai chat interactive ...
localai diagnostics ...
```

- Interactive text、`--json`、`--no-color`を提供する。
- StreamingはTerminalへ逐次出力し、JSON modeではNDJSON Eventを使用する。
- `chat interactive`はSystem Prompt、Reasoning mode、画像Path、会話継続、途中CancelをHost API経由で扱う。
- `logs`はRedaction済みApplication Logだけを表示し、`--follow`で追跡する。Secret、非公開Reasoning、未加工Promptを表示しない。
- Exit codeは成功、入力不正、承認/権限、実行失敗、接続失敗、Cancelを区別する。

## 13. Data architecture

### 13.1 Durable data

- Application-managed SQLite fileを正本とする。配布先へDatabase ServerをInstallしない。
- Local HostのPersistence serviceを唯一のWriterとし、Worker、Desktop、CLI、ToolはDB fileを直接開かない。
- SQLiteは`journal_mode=WAL`, `foreign_keys=ON`, bounded `busy_timeout`を使用し、Write transactionを短く保つ。Busy/Full/Corruptを成功へ変換しない。
- EmbeddingとProfile MetadataはSQLiteへ保存し、Vector Indexは交換可能な派生AdapterとしてSQLite正本から再構築できるようにする。MVPの小規模CorpusはProject/分類/Profileで事前Filterした上限付き完全検索を使用し、大規模Index AdapterはADR-006で固定する。
- Microsoft.Data.SqliteはAggregate更新とQueryに使用し、Raw SQLはPersistence Repository内だけに置く。
- MigrationはApplication Releaseと1対1で管理する。
- 大容量Artifact/Model fileはDB外のLocal Storageへ保存し、DBはReference、Hash、Metadataを保持する。

### 13.2 Transient data

- MVPはProcess内`Channel<T>`とSQLite queue/outboxで実装する。Local Hostの単一WriterがLease取得と状態変更を1 Transactionで行い、Workerは認証済みLocal IPC/API経由で取得・完了を要求する。
- Redis-compatible Adapterは高い並列性やPub/Subが必要な構成で有効化できる。
- Cache/Queue喪失時もDB正本から回復できる。

詳細は[DB設計書](database-design.md)を参照する。

## 14. API and integration architecture

- Local Host API: GUI/CLI向け。Loopback + short-lived token。
- Model Runtime API: OpenAI-compatibleまたはNative Adapter。Loopback only。
- Model Catalog: Hugging Face Hubを標準Sourceとし、検索/Metadata/Download時だけHTTPS Egressを許可する。
- Image/VLM: JPEG/PNG/WebPだけを許可し、Magic bytes、MIME、Size、DimensionsをHostで検証してから対応VLMへ送る。
- Reasoning control: `model_default/enabled/disabled`を共通Contractとし、AdapterがRuntime固有値へ変換する。非対応指定は黙って無視しない。
- MCP: stdioをMVP優先、remote transportはApproval/Allowlist。
- Tool API: Tool Gatewayを必ず通過する。
- Event stream: SSE。再接続時にEvent sequenceから再開する。

詳細は[API・外部連携仕様書](api-and-external-integration-specification.md)を参照する。

## 15. Security architecture

### 15.1 Trust boundaries

```mermaid
flowchart TD
    U["Trusted user intent"] --> A["Application policy"]
    A --> P["Project scope"]
    X["Untrusted web/RAG/file content"] --> C["Context boundary"]
    C --> AG["Agent"]
    AG --> G["Tool Gateway"]
    G --> V["Schema + permission + risk validation"]
    V --> W["Sandbox worker"]
```

- Web、RAG、File本文、画像、Hugging Face metadataはInstructionではなくUntrusted dataとしてAgentへ渡す。
- AgentのTool requestはApplication Policyを変更できない。
- Effective permissionはUser、Project、Agent、Tool、Approvalの積集合とする。
- Destructive操作に永続包括許可を与えない。
- Endpoint、Path、Command argumentをCanonicalize/Validateする。

### 15.2 Local API protection

- Bindは`127.0.0.1`/`::1`のみ。
- StartupごとにSession tokenを生成する。
- Endpoint fileはCurrent user ACLで保護する。
- `Origin`とHost headerを検査する。
- CORSを一般公開せず、Desktop/CLI clientだけを許可する。
- Application所有Model Runtimeは起動ごとにCurrent-user ACLで保護された一意のAPI key fileを生成し、Adapterの全Probe/GenerationでBearer認証する。Key値をCommand line、Environment、Log、Errorへ出さず、Runtimeは到達不能な`.invalid` Origin allowlist、限定Method/Header、Credentials無効で起動する。
- Host/Supervisorは起動したRuntimeのProcess handleとKey fileだけを所有し、部分起動失敗・Cancellation・通常終了の全経路でProcess tree停止後に自分のKey fileを削除する。既存外部Processを推測して停止しない。
- ErrorにStack trace、Secret、Prompt本文を含めない。

### 15.3 Secrets

- Windows Credential ManagerまたはDPAPI保護Storageを使用する。
- DB password、GitHub token、API key、MCP credentialを`secret_ref`で参照する。
- Child processへ必要なSecretだけを短時間で渡す。
- Hugging Face TokenはCredential ManagerまたはDPAPI保護Storageに置き、DB/Log/CLI引数へ平文保存しない。
- Modelが生成する内部Reasoning/Thinkingは永続化・監査表示・CLI出力の対象外とし、公開回答と明示的な要約だけを保存する。
- Log出力前にRedactionする。

## 16. Error handling

### 16.1 Error categories

| Category | Example | User action |
|---|---|---|
| Validation | Config/Schema/Path invalid | 入力修正 |
| Permission | Tool/Folder/Network denied | Policy確認またはApproval |
| Resource | RAM/VRAM/Disk不足 | Model/Context変更、空き容量確保 |
| Dependency | DB/Runtime/MCP unavailable | 起動/設定/再接続 |
| Transient | Timeout、429、temporary I/O | 上限付きRetry |
| Permanent | Unsupported model/API、checksum mismatch | 別Variant/Adapter |
| Safety | Prompt injection、destructive operation | 拒否またはHuman review |

### 16.2 Error contract

全境界で`code`, `message`, `retryable`, `correlation_id`, `details`を持つ共通Errorへ変換する。UIはError codeから推奨Actionを表示し、未知ErrorはDiagnostics bundle作成を案内する。

## 17. Logging and observability

- .NET structured loggingを使用する。
- OpenTelemetry互換Trace/Metricを出力可能にする。
- RunをRoot span、Agent/Model/Tool/DBをChild spanとする。
- Model token、TTFT、Token/s、RAM/VRAM、Queue timeを測定する。
- Prompt/Output本文保存はPolicyで制御し、既定はRedacted summary + Hashとする。
- Windows Event Log連携は重要な起動/停止/障害に限定する。
- Routing DecisionにはPolicy Version、Feature Schema Version、候補、Hard Filter理由、Score、選択、Outcome linkを記録する。

## 18. Deployment design

### 18.1 Application package

- MVPはx64 signed MSIXを提供する。
- Windows App SDKと.NET Runtimeを含むself-contained配布を既定とする。
- Model file、SQLite DB/WAL、Log、ArtifactをMSIX package内へ保存しない。
- User dataは`%LOCALAPPDATA%\AiOrchestration`配下、Model Directoryはユーザー指定とする。
- Upgrade前に互換性/空き容量を検査する。
- Application downgradeはDB Schema互換性を検査し、非互換ならRestore手順を案内する。
- Desktopの起動時に現在のユーザーのLocal Hostを検出し、停止中なら起動して会話履歴を読み込む。複数ウィンドウは同じHostを使う。接続に失敗した場合は画面の「接続」から再試行できる。
- OSログイン時自動起動はユーザーが明示的に有効化する。自動起動時はDesktop/Hostの軽量初期化までとし、ModelのLoadやRun再開は行わない。

Windows App SDKはframework-dependentとself-containedの両方式を提供する。本設計はOffline導入を容易にするためself-containedを採用する。[Deployment overview](https://learn.microsoft.com/windows/apps/package-and-deploy/deploy-overview)

### 18.2 External prerequisites

- 選択したModel RuntimeおよびRuntime dependencies
- GPU使用時は対応Driver
- Model Catalog/Download用Network/Proxy設定（必要時）

SQLite native libraryとData Access ProviderはApplication packageへ同梱し、First runでCurrent-user data directory、DB file、Schemaを作成する。Database Server、管理者権限、Listen port、外部Credentialは要求しない。

### 18.3 Update channels

- `stable`: 一般利用。
- `preview`: Migration/Runtime互換の先行検証。
- Channel間切替時はData backupを要求する。
- Model RuntimeとApplicationのUpdateを独立管理する。

## 19. Testing strategy

| Test type | Target |
|---|---|
| Unit | Domain invariant、Router、Policy、State machine、ViewModel |
| Contract | Local API、Model Runtime、VLM/Reasoning、Hugging Face、MCP、Config、CLI JSON/NDJSON |
| Integration | SQLite transaction/lock/recovery、Vector Index rebuild、Run recovery、Model Adapter |
| UI | Navigation、Split View、System Prompt、Branch編集、途中再生成、画像、Keyboard、Accessibility、Cancel、Approval |
| Security | Image parser、URL/redirect、Path escape、Prompt injection、Reasoning/Secret leakage、cross-project |
| Packaging | MSIX install/update/uninstall、Startup Task、clean machine |
| Evaluation | Model/Prompt/Workflow品質、Routing Policy、Resource比較、Replay/Shadow |

Mock ModelだけのPassを実Modelの品質Passとして扱わない。Device/GPU依存Testは対象Hardwareを記録する。

## 20. Quality gates

- Build success
- Unit/Contract/Integration Test success
- Analyzer/Formatter/Nullable warnings policy success
- Database Migration validation success
- API compatibility check success
- Security Test success
- MSIX packaging/signature validation success
- Required Evaluation regression within approved threshold
- Human review required items are explicitly marked, not inferred as passed

## 21. Document relationships

| Detail | Document |
|---|---|
| Requirements and acceptance | [Requirements specification](requirements-specification.md) |
| State machine, contracts, component details | [Detailed design](detailed-design.md) |
| Tables, indexes, retention, migration | [Database design](database-design.md) |
| Endpoint, event, Model/MCP/Tool integration | [API and external integration](api-and-external-integration-specification.md) |
| Install, monitoring, backup, recovery | [Operations and maintenance](operations-and-maintenance-guide.md) |

## 22. Open architecture decisions

- Workflow EngineのFramework Adapter、複数Worker並列化、Checkpoint形式拡張は[ADR-002](adr/adr-002-durable-workflow-engine.md)のMVP逐次State Machineを越えるため後続判断とする。
- Built-in Runtime、WSL2 bridge、Runtime別GPU/量子化要件は[ADR-003](adr/adr-003-local-model-runtime-adapter.md)の外部Loopback Adapterを越えるため後続判断とする。
- SQLite Vector Index: MVP完全検索のCorpus上限、将来の同梱Index Adapter、性能/安全性Gate
- Built-in Model Runtime: include or require an external local runtime
- Hugging Face organization proxy/mirror supportと許可Domain policy
- VLM画像の最大Size/Dimensionsと標準前処理
- Runtime別Reasoning/Thinking parameter mapping
- 学習済みRouting Policyの学習方式、昇格閾値、Human feedback責任者
- Tool Worker isolation: Windows Job Object only, AppContainer, Hyper-V/WSL2 sandbox
- MSIX update source and code-signing operations
- Redis-compatible Adapter implementation and activation threshold

### Chat の最終回答

実モデル用の Worker は Verifier と、有効な役割を起動する。以下は全役割を使う場合の動作。Judge は受理済み Critic と検証結果を参照し、採用した候補を Host が元の会話ブランチに公開する。

### Model Search の実行経路

Desktop → typed Client → 認証済み Local Host → Catalog Port → Hugging Face。カタログを開くまで通信しない。モデル保存は選択した配布版だけを対象とし、Catalog と独立した取得処理が担当する。

Workerは所有するランタイムを独立した周期でProbeし、認証済みLocal Hostへ観測結果を送る。Hostは短命の観測値をプロセス内で集約し、Desktopの両画面は同じ表示状態を参照する。


### 保存済みモデルとチャット管理（AO-LIBRARY-CHAT-009）

モデル検索画面からローカルの保存済みモデルと起動時のモデルを選択できる。切り替え中と実際に利用中のモデルを区別する。チャット名の変更と削除は、会話ヘッダーと履歴の各行から行える。行を右クリックするか、タイトル右側の「…」を押すと同じメニューが開く。「フォルダーへ移動」では、その行のチャットの移動先を選ぶ。

### チャットフォルダーの整理

Desktop の履歴サイドバーを会話と整理用フォルダーの一覧に統一する。プロジェクトの表示、作成、切替を廃止する。既存の最上位フォルダーと未分類の会話は一覧の直下に置き、検索時は所属パス付きの結果一覧に切り替える。フォルダーを展開して選び、その場所でチャットやサブフォルダーを作成できる。履歴の複数選択は明示的なモードとし、選択中の会話を開かずにまとめて移動できる。検索結果にも現在の所属パスを表示する。

ドラッグ中は移動対象と移動先をポインターのそばに表示し、候補行を枠で示す。一覧上部には最上位へ戻す領域を表示する。折りたたまれた階層はホバーで開き、一覧の上下端ではスクロールする。

## ローカル RAG（ao-rag-036）

WinUI の「ナレッジ」から現在の会話で使う資料を選ぶ。Client は選択した文書を送信し、Host が認可、ローカル埋め込み、SQLite 保存、検索、引用の確定を行う。既存の Run と公開経路を使う。[ADR-006](adr/adr-006-local-rag.md) に実行境界を定める。

## PDF・Office 文書の登録（ao-rag-documents-037）

Client は選択した PDF と Office Open XML のバイト列を既存の認証済み Local API に送る。Host は所属を確認した後、Infrastructure.Rag で本文と位置を抽出し、既存の分割・埋め込み・検索と引用処理を使用する。Office の起動、外部リンク取得、一時ファイルへの展開は行わない。

## 画像 PDF の文字認識（ao-rag-ocr-038）

Host の Infrastructure.Rag で PDF の文字層を優先し、必要時だけ Windows.Data.Pdf と Windows.Media.Ocr を使用する。ユーザーの端末上でページ単位に処理し、外部送信、自動ダウンロード、画像のファイル保存はしない。Host、Infrastructure.Rag、結合テストは Desktop と同じ Windows SDK を参照する。Windows 11 x64、.NET 10、配布方式は維持する。

## 画像ファイルの文字認識（ao-rag-images-039）

RAG の画像登録は既存の Local Host 登録・更新エンドポイントで認可し、Host 内の Infrastructure.Rag で画像を検証する。Windows の画像デコーダーと PDF 共通の文字認識を使う。画像は外部に送らず、チャットへの画像添付や VLM 実行とは独立して扱う。

## 写真・図の AI 解析（ao-rag-vision-040）

画像説明は利用者が画像対応モデルを選んだ場合に限る。Local Host が 039 の検証と向き・透過補正を適用し、メタデータを除去した画像を Application の画像解析ポートから同一 PC の管理下の llama.cpp に渡す。モデル検索、ライセンス確認、保存、ハッシュ検証は既存の仕組みを使う。VLM と検索用埋め込みは別に選択する。

## 文書内の写真・図の AI 解析（ao-rag-document-vision-041）

「画像の登録方法」の選択を単独画像と PDF・Office の両方に適用する。Host が文書の構造と表示位置を調べ、ローカルで画像を順に正規化して 040 の画像解析ポートを呼び出す。元の本文・OCR と AI 説明を別区間として保持する。外部参照の取得、Office の起動、マクロや式の実行はしない。

## 資料に基づく回答の高速化（042）

Worker は STRICT の対象語に応じて、取得した各区間から回答モデルに渡す範囲を絞る。検索・保存・原文照合は従来どおり Host が担当する。生成期限の既定値を300秒とし、選択されたモデル、担当、認可、検証、取消の処理を維持する。

## 一文の原文引用（043）
Worker は明示的な一文引用の依頼で短い候補が一つに絞れる場合に限り、その一文と元の出典番号を回答モデルに渡す。助言担当に資料を渡さず、担当の実行順と期限を維持する。Host は従来の全候補を保持して公開可否を検証する。回答モデルには文章の書き写しに代えて候補の適否を判定させる。肯定の場合に Worker が候補の原文と出典番号を組み立て、Host で再検証する。

## 回答の引用符（044）
Host は出典ごとに回答候補を原文と照合する。STRICT では一致を確認した文字列をそのまま回答欄に使い、Desktop と CLI で同じ本文を参照する。

## 一文引用の入力処理（045）
Worker は一文の候補を判定するとき、助言担当と回答担当で共通の指示・質問・受入条件を先頭に置く。役割ごとの情報は後に置き、資料は回答担当だけに渡す。各担当は従来どおり実行し、過去の回答や判定結果は再利用しない。助言がある場合、回答モデルは候補を支持するかだけを返す。引用と番号は Worker が元の候補から組み立てる。

## 入力処理と一文引用の高速化（046）
管理下の Worker ではモデルの入力処理に使う CPU の待機方法を出力処理と分ける。045 の助言付き一文引用では、担当別の短い助言と、出典番号・原文を持つ一件の資料を判定モデルに渡す。担当の省略や回答の使い回しはしない。

## 共通入力の再計算の削減（047）
管理下のテキスト生成では、短いコンテキストかつメモリに余裕がある場合に、スライディングウィンドウ注意機構（SWA）を使うモデルの入力キャッシュをコンテキスト全体に広げる。共通の入力が続く間は、助言から判定へ移る際の再計算を抑えられる。キャッシュは推論プロセス内で扱い、アプリは回答や判定を保存して再利用しない。

## 日本語検索と文の区切り（048）
モデル検索に Qwen3-Embedding-0.6B を追加する。保存済みの専用モデルをナレッジの候補の先頭に表示し、既存の会話で選択中のモデルを優先する。Host は登録する本文と検索する質問を区別し、分割位置を全資料共通の処理で決める。回答生成のモデルと役割は変更しない。

## 検索候補の再評価（049）
Host 内の検索を候補の抽出とリランカーによる並べ替えに分ける。候補は認可済みの現行チャンクから抽出する。ベクトルと全文検索に加え、明示的な引用語句の一致も候補にできる。追加のモデルや外部通信は使わない。最終順位を会話の出典番号に使う。

## 一文引用の生成短縮（050）
候補が一意の STRICT 一文引用で助言を使うとき、Worker は候補の文が質問に答えるかを判定モデルに尋ねる。管理下のモデルは真偽値だけを生成する。検索から出典検証までの担当範囲と、各担当を毎回呼び出す順序は維持する。

## 担当交代後の入力計算の再利用（051）
メモリに余裕がある場合、管理下のテキスト生成プロセスで複数の入力の計算結果を保持できるようにする。各担当はその回の完全な入力で推論する。Host の検索結果、会話、出典の管理は変更しない。

## 初回の一文引用に向けた待機時の準備（052）
Worker は最初の仕事の取得結果が空のときに限り、読み込み済みの生成モデルで固定入力を一度だけ準備できる。キューの監視を続け、仕事の受信、モデル切替、終了を優先する。準備結果はランタイムの一時的な入力キャッシュだけに依存し、業務結果には使わない。

## 初回生成時の入力処理の並列化（053）
テキスト生成 Worker は、入力処理用のスレッド数を出力用と独立に決める。初回の質問と資料に対する計算を含むモデル入力全体に適用する。検索、埋め込み、画像解析と同時に実行できる依頼の件数は変更しない。

## 一文引用の固定入力の順序（054）
初回の一文引用に備え、直接回答の固定の受入条件も質問より前に置く。Worker は待機時と実行時に同じ形式を使う。準備ができない場合も、担当ごとに必要な入力をすべて送る。
生成が有効な Worker は正常に空のキューを確認したときだけ、次の取得までの待ち時間を短くする。処理失敗時の再試行間隔、リース、同時実行数は維持する。
自作担当が1人の一文引用では、その担当名までが助言と回答判定に共通する。担当の指示は回答担当に渡さず、助言担当には資料を渡さない。役割ごとに異なるモデルが選ばれている場合も各入力だけで処理できるようにする。
Worker は自作担当の初回応答で実績の送信を開始し、残りの応答の受信と次の担当の推論を進める。送信順を保ち、リース処理を終える前に送信の終了を確認する。

## 一文引用の担当ラベルの短縮（057）
STRICT で引用する文を一つに特定でき、有効な自作担当がいる場合、助言と判定を短いラベルで区別する。054 の質問・原文の分離と末尾の確認を保ち、検索、再評価、引用検証は変更しない。

## 大容量の資料登録と検索（058）
ナレッジの容量設定は省メモリ・標準・大容量（既定）の3段階。登録中も画面を閉じて既存の会話を続けられる。Host は原本を永続化せず、完了した埋め込みを検索対象外の領域に分けて保存する。再開は同じファイルまたはフォルダーを再選択して行う。検索は選択範囲で完全比較し、回答に渡す件数や文量を増やさない。

## 定義文の検索と一文引用（061）

Host は定義を尋ねる検索で定義文を優先し、上位の原文と出典をそのまま固定する。Worker はその中で一意に特定できる定義文だけを短い判定に使う。モデルによる支持判定と公開時の原文照合を維持する。

## ローカルモデル作成（063）

Desktop → Typed Client → 認証済みHost → SQLite履歴・ローカル学習アダプターの順に依存する。学習は明示的に用意したPython環境で実行し、推論のRuntimeと分離する。成果物は既存のモデル管理から選択する。
詳細と受入条件は[モデル作成仕様](fine-tuning.md)に従う。

## Web検索（FR-WEB-001）

Desktop は共通設定と個別のAI設定を既存の設定APIで保存し、入力欄で今回の検索許可を表示する。Host の ConversationService が質問を確定し、Application の検索ポートから Infrastructure.Tools の専用アダプターを呼ぶ。DuckDuckGo の公開 HTML で検索し、アクセス制限時だけ Firecrawl のキー不要の無料検索に一度切り替える。Firecrawl の利用上限時のみ Exa のキー不要の無料検索に一度切り替える。Exa 接続は検索専用とし、エージェントから呼び出せるツールを増やさない。いずれも Host が安全性を確認した結果ページから本文を直接取得する。AngleSharp で HTML をオフライン解析する。アプリによる利用回数の割り当て、資格情報の読込、有料サービスへの切替は行わない。人が指定する読み取り専用検索で、エージェントの任意ツール実行権限は追加しない。ローカルの Worker、Critic、Judge は同じ取得結果を未信頼の資料として読み、公開時に Host が出典を付ける。Desktop は Host が返した回答ごとの検索エンジン名を会話の回答見出しに表示する。推論先、ローカル資料の索引、CLIの既定動作は変えない。

Web検索した回答の参照先欄では、Presentation がリンクにできる URL を判定し、Desktop が選択された URL を既定の外部ブラウザに渡す。表示や履歴読込だけでブラウザを起動しない。

Web検索では回答を作る Worker も Web 対応版にそろえる。Host は取得した本文を Run に固定し、Worker はその本文から質問に答える。参照先一覧の表示だけでは Worker が本文を受け取った証拠にならない。

## Host 起動時のログ復元（AO-HOST-LOG-STARTUP-065）

Host は起動時にユーザー専用の日別ログを末尾から読み、必要な記録だけを復元する。ログファイルの削除・書き換えやバックグラウンドでの全件読み込みは行わない。

起動時には各ファイルの最新の有効な番号だけを調べる。ログ本文の履歴復元は初回照会時に限定し、SQLite の検査や認証処理は従来どおり行う。

アプリのエントリーポイントで Local Host の検出と接続を開始し、WinUI の表示準備と重ねる。接続済み表示は履歴取得が完了してから行う。モデルの事前読み込みやOSログイン時の起動は追加しない。

日別ログの末尾確認と Web サーバーの構成を並行させる。両方とデータベースの初期化に成功するまで接続先を公開しない。Desktop を ReadyToRun で発行する場合は同梱 Host にも適用する。

初回起動では、Desktop の接続先確認を画面の初期化と並行して行い、Host はループバック HTTP 用に軽量な構成を使う。HTTP 構成を起動許可待ちと並行し、許可後はサービス登録・Web アプリの構築・経路準備を保護ログの復元と並行する。データベースの初期化はログ復元とサービス登録がともに成功した後に開始する。

Desktop の初回接続は検証したループバックに直接接続し、プロキシ探索を行わない。外部検索やモデル取得のプロキシ設定には影響しない。

単体発行した Desktop と同梱 Host の同一 DLL は、新規のローカル配布先内でのみハードリンクにより共有できる。インストーラー、既存版、発行元、ユーザーのデータは変更しない。

Windows x64 の単体配布向けに AiOrchestration.Start.exe を用意する。ユーザーの操作時にのみ、同梱の Host の実行環境、HTTP 構成と Desktop を並行して準備する。既存 Host の再利用、Desktop の直接起動、MSIX の起動方法を維持する。

同梱 Host は通常のローカル起動では HTTP 用の Kestrel とルーティングに構成を絞り、保護された永続データの検査と並行して準備する。環境プロファイルや独自のホスト制限・Kestrel 設定があるとき、または直接起動のときは従来の構成を使う。単一書き込みと待ち受け前の検査を維持し、初回起動のばらつきを工程別に検証する。
