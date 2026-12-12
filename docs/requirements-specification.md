# AI Orchestration Application Requirements Specification

## 1. Document information

| Item | Value |
|---|---|
| Document | Requirements specification |
| Product | Windows local AI orchestration application |
| Target release | MVP and extensible post-MVP architecture |
| Primary platform | Windows 11 x64 |
| Application environment | C#/.NET + WinUI 3 |
| Status | Baseline requirements |

## 2. Purpose

本書は、複数のローカルAIモデル、Agent、Tool、RAGを組み合わせてユーザーの目的を達成するWindowsアプリケーションの要件を定義する。実装方式ではなく「何を満たす必要があるか」を正本として扱う。

## 3. Product vision

ユーザーがWindows PC上のProjectを開き、ローカルAIモデルを選択・インストールし、調査、計画、実装、レビュー、検証を複数Agentへ安全に委任できる開発環境を提供する。

単一モデルの回答をそのまま採用せず、依頼の難易度に応じてPlanner、Worker、Critic、Verifier、Judgeを組み合わせ、根拠、検証結果、再試行履歴を追跡可能にする。

## 4. Stakeholders

| Stakeholder | Needs |
|---|---|
| End user | ローカルデータを維持したままAI支援を受けたい |
| Developer | Projectのソース、規約、TestをAgentへ安全に扱わせたい |
| Administrator | Model、Tool、権限、Log、更新を管理したい |
| Reviewer | 回答、変更、根拠、検証結果を追跡したい |
| Operator | 障害、容量、Model Runtime、DBを監視・復旧したい |

## 5. Scope

### 5.1 MVP scope

- C#/.NETとWinUI 3によるWindows GUI
- 同一Application Serviceを利用するCLI
- ローカルフォルダおよび複数Repositoryを束ねるProject
- 複数Chat、Chat Folder、Resume、Fork、Pin、Rename、Archive、System Prompt、Split View、編集起点の分岐、途中からの再生成
- `AGENTS.md`と`.localai/config.toml`
- Agent Roleと上限付きWorkflow
- Complexity Routerによる単一モデル/複数Agent経路の選択
- ローカルModel Centerによる検索、選択、Download、Install、Load、Unload、削除
- Hugging Face Hubを標準Model Catalog Sourceとする検索、Model URL直接入力、Revision固定Download
- VLMによるJPEG、PNG、WebP画像入力と、Reasoning/Thinking modeの明示制御
- Planner、Worker、Critic、Judgeへのモデル手動/自動割り当て
- 交換可能でVersion管理されたRouting Policy、学習用Routing Event、Outcome、評価指標
- Tool Calling、MCP、ファイル、Python、PostgreSQL、Web、GitHub、外部API、RAG
- Human-in-the-loop、Sandbox、Approval
- 実行状態、履歴、根拠、評価値、監査Logの保存
- Applicationに同梱したSQLiteによる追加環境不要のローカル永続化と、再構築可能なローカルRAG検索Index
- Model、Prompt、Workflow変更前後の評価
- OS Login時のユーザー選択式自動起動
- 対話式CLI ChatとRedaction済みLog表示/Follow

### 5.2 Post-MVP scope

- 複数Workerの並列推論
- Git WorktreeによるAgent別作業領域
- 専門AgentとAgent間Debate
- Scheduled Tasks
- ユーザー別長期Memory
- 複数のLocal Runtime Adapter
- Version付き学習Data、Offline Replay、Shadow mode、昇格Gate、Rollbackを備えた学習済みRouting Policy
- 評価値とHuman Feedbackに基づくModel/Workflow自動最適化

### 5.3 Out of scope for MVP

- Cloud AI APIへの推論Fallback
- LAN上の別PC、Cloud、オンプレミスクラスタでのModel推論
- AIモデル本体の学習、Fine-tuning
- 管理者権限を常時要求する無制限なPC操作
- Agentの非公開内部推論をそのままユーザーへ表示する機能
- 危険操作をJudgeだけで自動承認する機能
- 複数ユーザー同時利用を前提とするServer製品
- 特定の外部デスクトップ型Model Runtime製品に固有の管理API連携、およびその製品が管理するモデル・設定・状態のImport、Reconcile、Migration

## 6. Operating assumptions

### 6.1 Local-only definition

「ローカルAI推論」とは、同一の物理Windows PC上で動作するNative Process、Container、またはWSL2 Processによる推論を指す。AIモデルへの通信はLoopback interfaceだけを許可する。

モデル検索、モデルDownload、Web検索、GitHub、外部APIなど、機能上必要な外部通信はAI推論とは分離し、ユーザーまたはProject Policyが許可した場合だけ実行する。

### 6.2 Development and runtime environment

- Windows 11 x64をMVPの標準環境とする。
- GUIはC#、XAML、WinUI 3、Windows App SDKで実装する。
- Application、Domain、Infrastructure、Local API、CLI、WorkerはC#/.NETで実装する。
- 実装時点のサポート対象となる.NET LTSとWindows App SDK Stableを採用し、RepositoryでVersionを固定する。
- 2026年8月時点の開発基準はVisual Studio 2026、.NET 10 SDK以降とする。
- Model Runtimeの具体実装はADRで決定し、Domain/Application層はRuntime固有APIへ依存しない。

Microsoftは新規Windows Native Desktop開発向けにWindows App SDKとWinUI 3を案内している。[Windows app development](https://learn.microsoft.com/windows/apps/)

## 7. Functional requirements

### 7.1 Project management

| ID | Requirement | Priority |
|---|---|---|
| FR-PRJ-001 | ユーザーは1つのアプリまたはシステムごとにProjectを作成できる | Must |
| FR-PRJ-002 | Projectへ1つ以上のローカルFolderを登録できる | Must |
| FR-PRJ-003 | Projectへ複数Folder、複数Git Repositoryを登録できる | Must |
| FR-PRJ-004 | 登録Folderのうち1つをPrimary Folderに指定できる | Must |
| FR-PRJ-005 | Projectを検索、Pin、Rename、Archive、Restoreできる | Must |
| FR-PRJ-006 | Project外のPathは既定で読み書きできない | Must |
| FR-PRJ-007 | Source、Tests、Docs、InfrastructureなどFolderの用途を分類できる | Should |
| FR-PRJ-008 | ProjectのGit Status、Diff、Logを確認できる | Must |
| FR-PRJ-009 | 書き込みやGit変更操作は権限とApproval Policyに従う | Must |

### 7.2 Project instructions and configuration

| ID | Requirement | Priority |
|---|---|---|
| FR-CFG-001 | Projectの`AGENTS.md`から開発規約を読み込める | Must |
| FR-CFG-002 | 対象Pathに近い`AGENTS.md`を適用できる | Must |
| FR-CFG-003 | `.localai/config.toml`でModel、Agent、MCP、Sandbox等を設定できる | Must |
| FR-CFG-004 | 設定はVersion付きSchemaで検証される | Must |
| FR-CFG-005 | Secretは設定ファイルへ平文保存せずSecret Storeを参照する | Must |
| FR-CFG-006 | 実行時に適用した設定とInstructionのSnapshotを保存する | Must |

### 7.3 Chat and task management

| ID | Requirement | Priority |
|---|---|---|
| FR-CHT-001 | Project内に複数Chatを作成できる | Must |
| FR-CHT-002 | Chatを検索、Pin、Rename、Archive、Restoreできる | Must |
| FR-CHT-003 | 過去Chatと非終端Runを再開できる | Must |
| FR-CHT-004 | 指定Messageを起点にChatをForkできる | Must |
| FR-CHT-005 | 開発、調査、Review、Testを別Chatとして管理できる | Must |
| FR-CHT-006 | Chat間でProjectを共有しつつRunのArtifactを分離する | Must |
| FR-CHT-007 | 会話履歴でChat Folderを作成、Rename、移動、削除できる | Must |
| FR-CHT-008 | Chat単位のSystem PromptをVersion管理し、変更後のRunだけへ適用できる | Must |
| FR-CHT-009 | ChatのConversation PaneとRun/Task/Model/Log詳細PaneをSplit Viewで同時表示し、狭幅ではPane切替に縮退できる | Must |
| FR-CHT-009a | Chatは会話名・Folderで履歴を検索できる。実行Profileは上部で選択し、Desktop起動時に既存のLocal Hostへ自動接続し、停止時は同梱Hostを起動して接続する。失敗時の再接続操作、Run状態とキャンセルは詳細を閉じても確認できる | Must |
| FR-CHT-010 | User/Assistant Messageの編集は原文を上書きせず、編集内容を起点とする新しいChat Branchを作成する | Must |
| FR-CHT-011 | 指定Message時点のContextから回答を再生成し、元の回答とRunを保持する | Must |
| FR-CHT-012 | Chat MessageへJPEG、PNG、WebP画像を添付できる | Must |

### 7.4 Agent orchestration

| ID | Requirement | Priority |
|---|---|---|
| FR-AGT-001 | Plannerが依頼を分析し、Taskへ分解し、実行順序を決定する | Must |
| FR-AGT-002 | Worker/Specialistが割り当てTaskを実行する | Must |
| FR-AGT-003 | Criticが誤り、矛盾、根拠不足、要件漏れを検出する | Must |
| FR-AGT-004 | Verifierが外部DataまたはProgramでClaimを検証する | Must |
| FR-AGT-005 | Judgeが候補、Critique、Verificationを統合して採否を判定する | Must |
| FR-AGT-006 | `Proposal -> Critic -> Revision -> Judge`を反復できる | Must |
| FR-AGT-007 | Run、Task、Toolごとに再試行上限を設定できる | Must |
| FR-AGT-008 | Judgeは単純多数決だけで回答を選ばない | Must |
| FR-AGT-009 | 根拠と検証結果をJudgeへ渡す | Must |
| FR-AGT-010 | 将来、複数Workerを並列実行できる構造を持つ | Should |
| FR-AGT-011 | Agent、Task、Tool、Workflow、Evaluation、Memoryを独立概念として扱う | Must |
| FR-AGT-012 | WorkerのModel呼出しをTask Attemptの取得Commitと結果Commitの間でTransaction外実行し、Lease喪失・取消・再送を冪等に処理する | Must |
| FR-AGT-013 | 全Taskが成功したRunは唯一のDAG終端Taskの公開生成結果を回答候補として永続参照し`criticizing`へ渡し、Task試行上限失敗はRun/work itemを一度だけ失敗終端化する | Must |
| FR-AGT-014 | CriticはLeaseで保護された回答候補と要件Contextを読み、構造化Findingを一度だけ永続化し、受理時はVerifier、修正可能時は上限付きRevision、重大Safety拒否またはRevision上限時は失敗へ原子的に渡す | Must |
| FR-AGT-015 | `planning` Runの有効Lease所有者は保護された依頼ContextをLocal Runtimeへ渡し、最大1回の構造修復後に検証済み`task-plan-v1`だけをCommitし、取消・Lease喪失・不正出力・再起動を安全に処理する | Must |
| FR-AGT-016 | `criticizing` Runの有効Review Lease所有者は保護されたCritic Contextを明示設定済みLocal Runtimeへ渡し、最大1回の構造修復後に検証済み`critic-result-v1`だけをCommitし、Context上限、不正出力、Runtime障害、取消、Lease喪失、再起動を安全に処理する | Must |
| FR-AGT-017 | `verifying` Runの有効Verify Lease所有者は保護された回答候補を決定論的Verifierへ渡し、ClaimとVerificationを一度だけ保存してRunを`judging`へ原子的に進め、取消、Lease喪失、同時再送、応答断、再起動を安全に処理する | Must |

### 7.5 Complexity routing

| ID | Requirement | Priority |
|---|---|---|
| FR-RTR-001 | 依頼の難易度、Risk、Tool必要性を判定する | Must |
| FR-RTR-002 | 簡単な質問では単一モデル経路を使用する | Must |
| FR-RTR-003 | 複雑な質問では複数Agent経路を使用する | Must |
| FR-RTR-004 | 毎回すべてのModel/Agentを起動しない | Must |
| FR-RTR-005 | 品質、待ち時間、RAM/VRAM、GPU負荷を考慮してモデルを選択する | Must |
| FR-RTR-006 | 高Risk処理はScoreに関係なくVerifier/Approvalを強制する | Must |
| FR-RTR-007 | Routeと選択理由を保存・表示できる | Must |
| FR-RTR-008 | Routing PolicyをVersion付きPortとして交換できる | Must |
| FR-RTR-009 | Routing Feature、候補、Score、選択、理由、Policy Version、Outcomeを学習可能なEventとして保存する | Must |
| FR-RTR-010 | MVPの本番経路は決定論的Routing Policyを使用し、同じSnapshotから同じ判断を再現できる | Must |
| FR-RTR-011 | Data locality、Capability、権限、Risk、Resource安全条件をHard Filterとし、いかなるRouting PolicyもOverrideできない | Must |
| FR-RTR-012 | Post-MVPで学習済みPolicyをOffline評価、Shadow実行、明示昇格、Rollbackできる | Could |

### 7.6 Model Center and local runtime

| ID | Requirement | Priority |
|---|---|---|
| FR-MDL-001 | 特定モデルを固定せず、Catalogからモデルを検索できる | Must |
| FR-MDL-002 | Model、Revision、Format、Quantizationを選択できる | Must |
| FR-MDL-003 | PCのCPU、RAM、GPU、VRAM、Diskに対する互換性を表示する | Must |
| FR-MDL-004 | Publisher、License、Size、必要Resource、Capabilityを表示する | Must |
| FR-MDL-005 | License同意後にDownload/Installできる | Must |
| FR-MDL-006 | DownloadをPause、Resume、Cancelできる | Should |
| FR-MDL-007 | Download後にChecksumを検証する | Must |
| FR-MDL-008 | Install後にCapability Probeを実行できる | Must |
| FR-MDL-009 | Installed ModelをLoad、Unload、Update、削除できる | Must |
| FR-MDL-010 | Planner、Worker、Critic、Judgeへモデルを手動割り当てできる | Must |
| FR-MDL-011 | Capability、評価、ResourceによりRoleへ自動割り当てできる | Must |
| FR-MDL-012 | 同一Role/Modelを複数Processとして不要に起動しない | Must |
| FR-MDL-013 | VRAM不足時はIdle ModelをUnloadまたはRunをQueueする | Must |
| FR-MDL-014 | OSを不安定化させる強制Loadを行わない | Must |
| FR-MDL-015 | 非Loopback Model Endpointを拒否する | Must |
| FR-MDL-016 | Cloud AI APIへ自動Fallbackしない | Must |
| FR-MDL-019 | Internet切断時もInstalled Modelによる基本Workflowを実行できる | Must |
| FR-MDL-020 | JPEG、PNG、WebP画像をMagic bytes、MIME type、Size、Dimensionsで検証してVLMへ入力できる | Must |
| FR-MDL-021 | VLM Capability未検証のモデルへ画像を送信せず、対応モデルの選択または明示Errorを返す | Must |
| FR-MDL-022 | Reasoning/Thinkingを`model_default`, `enabled`, `disabled`から選択し、未対応Overrideを明示Errorにできる | Must |
| FR-MDL-023 | Hugging Face HubをMVPの標準Model Catalog Sourceとして検索できる | Must |
| FR-MDL-024 | `namespace/model`または許可されたHugging Face Model URLを正規化し、取得対象Revisionを不変Commitへ解決できる | Must |
| FR-MDL-025 | Workerは明示設定済みのApplication所有Local RuntimeとModelだけを使用し、公開Text結果と安全な実行MetadataをTask Attemptへ保存できる | Must |

### 7.7 Tools and MCP

| ID | Requirement | Priority |
|---|---|---|
| FR-TOL-001 | Agentが登録済みToolを選択し、Tool Callingできる | Must |
| FR-TOL-002 | Web検索、Python、PostgreSQL、GitHub、File、社内API、外部API、RAGを接続できる | Must |
| FR-TOL-003 | MCP Serverを登録、探索、呼び出しできる | Must |
| FR-TOL-004 | Tool入力をJSON Schema等で検証する | Must |
| FR-TOL-005 | Tool結果を標準化してAgent Contextへ渡す | Must |
| FR-TOL-006 | Retry可能な一時Errorだけを上限付きで再試行する | Must |
| FR-TOL-007 | ToolごとにTimeout、Risk、権限、冪等性を定義する | Must |
| FR-TOL-008 | Agent単位でToolへのアクセスを制御する | Must |
| FR-TOL-009 | 危険操作はHuman Approvalを得るまで実行しない | Must |
| FR-TOL-010 | 大きなTool結果はArtifact化し、Contextへ参照を渡す | Should |

### 7.8 Verification

| ID | Requirement | Priority |
|---|---|---|
| FR-VRF-001 | 数値計算を可能な限り決定論的Programで検証する | Must |
| FR-VRF-002 | JSON出力をJSON Schemaで検証する | Must |
| FR-VRF-003 | SQLの構文および許可された実行結果を検証する | Must |
| FR-VRF-004 | Code生成時に許可されたUnit Test/Lint/Buildを実行できる | Must |
| FR-VRF-005 | URLと引用元の存在を確認できる | Must |
| FR-VRF-006 | 外部DataとAI回答の整合性をClaim単位で検証する | Must |
| FR-VRF-007 | `verified`, `contradicted`, `unknown`, `error`, `not_run`を区別する | Must |
| FR-VRF-008 | 未対応のClaim種別や未実行の検証を`not_run`として保存し、対応済みと誤認させずJudgeへ渡す | Must |

### 7.9 RAG and evidence

| ID | Requirement | Priority |
|---|---|---|
| FR-RAG-001 | 社内文書や独自DataをVector Storeへ登録できる | Must |
| FR-RAG-002 | Project/Access Scopeを強制して検索できる | Must |
| FR-RAG-003 | KeywordとVectorを組み合わせて検索できる | Should |
| FR-RAG-004 | 回答ごとに参照Source、位置、Version、取得時刻を保持する | Must |
| FR-RAG-005 | 根拠のないClaimを検出できる | Must |
| FR-RAG-006 | 取得文書を命令ではなく外部Dataとして扱う | Must |
| FR-RAG-007 | 更新・削除された文書を検索対象へ正しく反映する | Must |

### 7.10 State, history, and memory

| ID | Requirement | Priority |
|---|---|---|
| FR-STA-001 | Run、Task、Attempt、Tool、Critic、Verifier、Judge状態を保存する | Must |
| FR-STA-002 | 再試行回数と上限を保存する | Must |
| FR-STA-003 | Process終了後にCheckpointからRunを再開できる | Must |
| FR-STA-004 | 会話履歴を保持できる | Must |
| FR-STA-005 | 長い会話を出所付き要約へ変換できる | Should |
| FR-STA-006 | 将来、Scope/Retention付き長期Memoryを追加できる | Should |

### 7.11 Evaluation and traceability

| ID | Requirement | Priority |
|---|---|---|
| FR-EVL-001 | 正解付き評価Datasetを作成・Version管理できる | Must |
| FR-EVL-002 | Model、Prompt、Workflow変更前後を同条件で比較できる | Must |
| FR-EVL-003 | Agent追加による品質・時間・Resource差を比較できる | Must |
| FR-EVL-004 | Task Completion Rateを記録する | Must |
| FR-EVL-005 | AccuracyとHallucination Rateを記録する | Must |
| FR-EVL-006 | Tool Call Success RateとCitation Correctnessを記録する | Must |
| FR-EVL-007 | Judge AgreementとRetry Countを記録する | Must |
| FR-EVL-008 | Response TimeとGPU Usageを記録する | Must |
| FR-EVL-009 | RunからModel、Prompt Version、Input/Output、Tool、結果、時間、Errorを追跡できる | Must |
| FR-EVL-010 | Routing Policy/Version、Feature Schema、候補Model、選択、Outcome、Hard Filter結果を評価Snapshotへ含める | Must |
| FR-EVL-011 | RoutingをTask種別別に品質、失敗、Latency、Resource、Retry、Judge Agreement、Human Feedbackで比較できる | Must |
| FR-EVL-012 | 保存済みRouting Eventを使用して候補PolicyをOffline Replay評価できる | Must |
| FR-EVL-013 | Post-MVPの学習済みPolicyを本番判断へ使わずShadow比較できる | Could |

### 7.12 GUI and CLI

| ID | Requirement | Priority |
|---|---|---|
| FR-UI-001 | WinUI 3 GUIから全MVP機能を操作できる | Must |
| FR-UI-002 | UIをProject、Chat、Run、Model、Approval、Evaluation領域に分ける | Must |
| FR-UI-003 | 実行中のPhase、Task、Model、Tool、Retryを表示する | Must |
| FR-UI-004 | 内部推論を表示せず、公開可能な結論・根拠・状態だけを表示する | Must |
| FR-UI-005 | CLIからProject、Chat、Run、Model、Tool、Evaluationを操作できる | Must |
| FR-UI-006 | CLIは人間向けTextとVersion付きJSON出力を切り替えられる | Must |
| FR-UI-007 | GUIとCLIは同じApplication Use Caseを使用する | Must |
| FR-UI-008 | Download、Run、Approvalなど長時間処理をキャンセルできる | Must |
| FR-UI-009 | CLIからRedaction済みComponent Logを期間、Level、Correlation IDで表示し、`--follow`できる | Must |
| FR-UI-010 | CLIで複数Turnの対話式Chatを開始し、Streaming、Cancel、Resume、画像Path添付を利用できる | Must |
| FR-UI-011 | ユーザーがOS Login時の自動起動を設定画面から有効化/無効化できる | Must |

## 8. Non-functional requirements

### 8.1 Security and privacy

| ID | Requirement |
|---|---|
| NFR-SEC-001 | Local APIとModel APIはLoopbackだけでListenする |
| NFR-SEC-002 | Project Root外のFile accessを既定拒否する |
| NFR-SEC-003 | Agent、Tool、Project、Approvalの積集合で権限を決定する |
| NFR-SEC-004 | SecretをWindows Credential Manager等のSecret Storeへ保存する |
| NFR-SEC-005 | Log、Error、Prompt SnapshotからSecretと機密値をRedactする |
| NFR-SEC-006 | Prompt injectionをTrust BoundaryとPolicy再判定で防御する |
| NFR-SEC-007 | External writeとDestructive処理はHuman Approvalを必要とする |
| NFR-SEC-008 | Model PackageのSource、Revision、License、Checksumを保持する |
| NFR-SEC-009 | Cross-project data accessを拒否する |
| NFR-SEC-010 | 画像とHugging Face MetadataをUntrusted dataとして扱い、Parser、Path、Redirect、Content type、Sizeを検証する |
| NFR-SEC-011 | 非公開Reasoning/ThinkingをMessage、SSE、Log、Audit、学習Dataへ保存または表示しない |

### 8.2 Reliability

| ID | Requirement |
|---|---|
| NFR-REL-001 | Run状態更新とEvent追加は原子的に行う |
| NFR-REL-002 | Process異常終了後に二重実行を避けて再開できる |
| NFR-REL-003 | 外部WriteはIdempotency Keyまたは再実行禁止で保護する |
| NFR-REL-004 | Model/ToolごとにTimeoutとCircuit Breakerを持つ |
| NFR-REL-005 | DBを正本とし、一時Queue喪失時に再構築できる |
| NFR-REL-006 | Download中断後にProvider対応範囲でResumeできる |

### 8.3 Performance and resource control

| ID | Requirement |
|---|---|
| NFR-PER-001 | UI操作は長時間処理から分離し、応答不能にならない |
| NFR-PER-002 | Streaming出力を逐次表示できる |
| NFR-PER-003 | ModelごとにConcurrency、Context、Token、RAM/VRAM上限を設定する |
| NFR-PER-004 | Runに総時間、総Retry、総Token/生成量のBudgetを設定する |
| NFR-PER-005 | Progress、Queue、Cancelがユーザーから確認・操作できる |
| NFR-PER-006 | 性能目標は対象HardwareとModel別にEvaluation Datasetで測定する |

HardwareとModelにより推論時間が大きく変わるため、固定秒数だけをMVP合格条件にしない。UI操作、状態更新、Cancel受付は推論処理と独立して測定する。

### 8.4 Maintainability and extensibility

| ID | Requirement |
|---|---|
| NFR-MNT-001 | Domain層はWinUI、DB、Model Runtime、Agent Frameworkへ依存しない |
| NFR-MNT-002 | Model Catalog、Runtime、Tool、MCP、Vector StoreをPort/Adapterで交換できる |
| NFR-MNT-003 | C# SolutionはDomain/Application/Infrastructure/Presentationを分離する |
| NFR-MNT-004 | Public APIとConfigにVersionを付与する |
| NFR-MNT-005 | DB Migrationは順方向適用とBackup復元手順を持つ |
| NFR-MNT-006 | Unit、Contract、Integration、Security、Evaluation Testを分離する |
| NFR-MNT-007 | Feature extraction、Hard Filter、Routing Policy、Outcome記録、Policy Registryを独立Port/Componentに分離する |

### 8.5 Operability

| ID | Requirement |
|---|---|
| NFR-OPS-001 | Structured Log、Metric、Trace、Correlation IDを記録する |
| NFR-OPS-002 | Health、Model Process、DB、Queue、Disk、RAM/VRAMを確認できる |
| NFR-OPS-003 | Backup、Restore、Log採取、Safe mode手順を提供する |
| NFR-OPS-004 | Application、DB Schema、Runtime AdapterのVersion互換性を検査する |
| NFR-OPS-005 | MSIXで署名、Install、Update、Rollback可能な配布物を作成する |
| NFR-OPS-006 | 自動起動はCurrent user単位、既定OFF、管理者権限不要とし、起動時にModelを自動Loadしない |
| NFR-OPS-007 | Routing PolicyのActive/Shadow Version、Drift、評価Gate、昇格、Rollbackを監視・監査できる |

MicrosoftのWindows App SDKはframework-dependentとself-containedの配布方式を提供する。MVP配布方式は基本設計書で定義する。[Windows App SDK deployment](https://learn.microsoft.com/windows/apps/package-and-deploy/deploy-overview)

### 8.6 Accessibility and usability

| ID | Requirement |
|---|---|
| NFR-UX-001 | Keyboardだけで主要操作を完了できる |
| NFR-UX-002 | UI Automation name、Focus order、High contrastに対応する |
| NFR-UX-003 | Colorだけで状態を表現しない |
| NFR-UX-004 | 危険操作は対象、影響、可逆性を確認できる |
| NFR-UX-005 | `Not Run`, `Unknown`, `Failed`を`Passed`と混同しない |

## 9. Data requirements

- Project、Folder、Chat Folder、Chat、Message Branch、System Prompt Version、Image Attachment、Run、Task、Agent実行、Tool Call、Claim、Evidence、Verification、Judge、Approvalを保存する。
- Model Catalog Metadata、Variant、Download Job、Install状態、Capability Probe、Role Assignmentを保存する。
- Routing Policy/Version、Feature Schema、Decision、Candidate、Outcome、Evaluation、Promotion/Rollback履歴を保存する。
- Prompt/Output/Tool結果の大容量本文はArtifactとして分離できる。
- Audit/Eventは追記型で保持する。
- RAG ChunkはSource、Version、位置、Access Scope、Embedding Modelを保持する。
- RetentionはData分類とProject Policyごとに設定できる。
- 物理削除とArchiveを区別する。

## 10. External systems

| System | Purpose | Network policy |
|---|---|---|
| Local Model Runtime | 推論、Model管理 | Loopback only |
| Hugging Face Hub | 標準Model検索、Metadata、Revision解決、Download | `https://huggingface.co`と検証済みDownload redirect。明示操作または許可Policy |
| Model Catalog/Repository | 将来の追加Catalog | 明示操作または許可Policy |
| MCP Server | Tool探索・呼び出し | Transport/Risk別Policy |
| Web search | 外部情報取得 | Approval/Allowlist |
| GitHub | Repository、Issue、PR | OAuth/Token Scope |
| Application-managed SQLite | 正本DB、Queue、監査Metadata | Current-user local file only。Network listenerなし |
| Local vector index adapter | RAG Vector検索。SQLite正本から再構築可能 | Application process内。Network listenerなし |
| External/Internal API | Domain固有Tool | Endpoint Allowlist |

## 11. Constraints

- Windows 11 x64をMVPの唯一の保証対象とする。
- モデルの実行可否と性能はCPU、GPU、RAM、VRAM、量子化、Context長に依存する。
- Model Catalog Metadataは信頼できない場合があり、実測Probeと区別する。
- ライセンスへの同意と利用条件の順守はユーザー/組織の責任範囲を含む。
- Offline動作では新規Model Download、Web検索、外部APIは利用できない。
- AI回答はVerifier/Judgeを通過しても絶対的な正確性を保証しない。

## 12. MVP acceptance criteria

| ID | Acceptance criterion |
|---|---|
| AC-001 | WinUI 3 GUIからProjectを作成し、複数FolderとPrimary Folderを設定できる |
| AC-002 | Chatの作成、Resume、Fork、Pin、Archiveができる |
| AC-003 | `AGENTS.md`と`.localai/config.toml`が検証・適用される |
| AC-004 | Simple routeでは単一モデルのみを使用する |
| AC-005 | Complex routeではPlannerからJudgeまで完了できる |
| AC-006 | Critic/Judge差し戻しが上限で停止する |
| AC-007 | Model Centerで検索、Variant選択、Download、検証、Installできる |
| AC-008 | Installed ModelをRoleへ`fixed`または`auto`で割り当てられる |
| AC-009 | 非Loopback Model Endpointが拒否される |
| AC-010 | Internet切断時もInstalled Modelで基本Workflowが完了する |
| AC-011 | RAM/VRAM不足時に強制Loadせず不足量を表示する |
| AC-012 | License未同意、Checksum不一致、未完了ModelをLoadしない |
| AC-013 | Tool引数、権限、Risk、Retryが共通Gatewayで制御される |
| AC-014 | 危険操作はApprovalまで実行されない |
| AC-015 | Claimの検証状態とCitationを最終回答に関連付けられる |
| AC-016 | Backend/Worker再起動後に非終端Runを安全に再開できる |
| AC-017 | Model、Prompt Version、Task、Tool、Critic、Verifier、Judge、時間、Errorを追跡できる |
| AC-018 | 評価Datasetで構成変更前後を比較できる |
| AC-019 | CLIの主要Use CaseがGUIと同じ結果を返す |
| AC-020 | MSIX Install、起動、Update、Uninstallの検証に合格する |
| AC-021 | JPEG、PNG、WebPをVLM対応モデルへ入力でき、破損、偽装MIME、Size超過、非対応モデルを拒否する |
| AC-022 | Reasoning modeの既定/有効/無効がSnapshotへ保存され、未対応Overrideと非公開Reasoning漏えいが拒否される |
| AC-023 | Chat Folder、System Prompt、Conversation/Run詳細の2-Pane Split View、編集Branch、指定Messageからの再生成が元履歴を保持して動作する |
| AC-024 | Hugging Faceの検索、`namespace/model`、Model URL、Revision固定、gated/private Error、Download検証が動作する |
| AC-025 | CLIの対話Chat、Streaming、Cancel、画像添付、Log Filter/FollowがLocal API経由で動作する |
| AC-026 | 自動起動が既定OFFで、Current userにより有効化/無効化でき、Login時にモデルをLoadせずHostを利用可能にする |
| AC-027 | MVPのRouting DecisionをPolicy Version、Feature、候補、Hard Filter、Outcomeとともに再現できる |
| AC-028 | 候補Routing PolicyをOffline Replayでき、本番へ影響しないShadow結果と昇格/Rollback履歴を保存できる |
| AC-029 | Clean Windows環境でPostgreSQL等の外部DBを構築せずに初回起動でき、SQLite SchemaをApplicationが作成し、再起動後もProject/Chat/Run/Queueを復元できる |
| AC-030 | SQLiteの同時更新は単一Writer境界とVersion検査で直列化され、競合、Busy、Disk full、Migration失敗、破損疑いを成功として扱わない |
| AC-031 | RAGのVector IndexはSQLiteに保存したSource/Chunk/Embedding Metadataから再構築でき、Index欠損時も正本データを失わず明示的なDegraded状態になる |
| AC-032 | `executing` RunのReady Taskを取得したWorkerが、Lease更新中に明示設定済みの認証済みLocal RuntimeでText生成し、公開結果または正規化ErrorをTask Attemptへ一度だけCommitでき、Lease喪失・取消・Process再起動では未確定Attemptを安全に再取得できる |
| AC-033 | `executing` Runでrunning/ready Taskがなくなったとき、全Task成功かつ唯一のDAG終端Taskに公開生成結果があれば回答候補参照、`criticizing`遷移、現work完了、Review work作成を原子的に行い、Task失敗時は残Task取消、Run/work失敗を原子的に行う。未完了、候補曖昧、Lease喪失、取消、再送、再起動で重複候補/Event/Outbox/workを作らない |
| AC-034 | `run.review.v1`の有効Lease所有者だけが保護された`critic-context-v1`を取得し、`critic-result-v1`をCommitできる。受理は`verifying`とVerify work、修正要求はRevision予算消費と`revising`/Revision work、重大Safety拒否または予算枯渇はRun失敗となり、取消、Lease喪失、同時再送、応答断、再起動でCritique、Event、Outbox、次workを重複しない |
| AC-035 | 明示設定されたLocal Plannerは`planning` Runの`planner-context-v1`を有効Lease下で取得し、固定`planner-task-plan-v1` Promptから1..12件の`task-plan-v1`を生成する。初回構造不正は最大1回だけ修復し、受理Planは既存Plan commit境界から`executing`へ進み、最終不正/Runtime失敗は安全なCodeでRun/workを一度だけ失敗終端化し、本文を公開Event/Logへ出さない |
| AC-036 | 明示設定されたLocal Criticは`run.review.v1`の有効Lease下で`critic-context-v1`を取得し、固定`critic-review-v1` Promptから厳格な`critic-result-v1`を生成する。初回構造不正は最大1回だけ修復し、検証済み結果だけを既存Critic commit境界へ渡す。Context上限、最終不正、Runtime失敗は安全なCodeでRun/review workを一度だけ失敗終端化し、保護Context、raw出力、Finding本文、Prompt、内部Reasoningを公開Event/Logへ出さない |
| AC-037 | 明示的に有効化された決定論的Verifierだけが`run.verify.v1`を取得し、有効Lease下で`verification-context-v1`を読み、全候補を1件のbounded ClaimとしてDecimal算術またはJSON構文を検査し、未対応は`not_run`とする。Local Hostは`verification-result-v1`を再検証し、Batch、Claim、Verification、verify work完了、Run=`judging`、Judge work、`verification.completed.v1`とPhase Event/Outboxを原子的に保存する。取消、Lease喪失、同時再送、応答断、再起動で重複せず、候補・Claim・Observed本文を公開Event/Logへ出さない |

## 13. Requirement priority

- **Must**: MVP受入に必須。
- **Should**: MVPで可能な限り実装し、未実装なら制約と代替を明示する。
- **Could**: Post-MVP候補。
- **Won't for MVP**: 本MVPでは実装しない。

## 14. Traceability

| Requirement area | Related documents |
|---|---|
| System and UI architecture | [Basic design](basic-design.md) |
| Domain, workflow, class-level behavior | [Detailed design](detailed-design.md) |
| Persistence and data lifecycle | [Database design](database-design.md) |
| Local API, Tool, MCP, Hugging Face, VLM, Model integrations | [API and external integration](api-and-external-integration-specification.md) |
| Installation, monitoring, backup, recovery | [Operations and maintenance](operations-and-maintenance-guide.md) |

## 15. Open product decisions

- MVPに同梱するBuilt-in Model Runtimeの有無
- Model Downloadの組織Proxy対応範囲
- VLM Runtimeごとの画像Size/Dimension上限と前処理方式
- Reasoning/Thinking制御のRuntime別Mapping
- Learned RoutingのTraining実装、Feature選択、昇格Threshold、Human Feedback責任者
- SQLite RAGの大規模Corpus向けVector Index Adapter、性能上限、切替Threshold
- MSIX配布Channel、署名証明書、Update配信元
- Evaluation用Gold Datasetの作成責任者と承認Gate

FR-AGT-005 の Chat 確認条件は、採用済みの回答が会話を開き直さずに一度表示され、履歴にも残ることとする。

### Model Search (AO-MODEL-SEARCH-008)

FR-MDL-001/023・AC-024の検索画面では、おすすめ、入力追従検索、GGUF、端末メモリ目安、関連度・いいね・ダウンロード・更新日順、リポジトリ詳細、README、量子化版を提供する。公開GGUFはユーザーの明示操作で検証付き保存ができる。LM Studioや実行中の推論プロセスを必要としない。

FR-MDL-026：チャットとモデル検索の両方に、アプリの Worker が直近にロード確認した GGUF ファイル名とランタイムのモデルIDを表示する。未ロード・未確認・Host切断を区別する。


### 保存済みモデルとチャット管理（AO-LIBRARY-CHAT-009）

FR-MDL-027 保存済みGGUFを一覧表示し、選択したモデルを次の処理に利用できる。FR-CHT-013 会話履歴の各行を右クリックするかタイトル右側の三点ボタンを押すと、そのチャットの名称を変更し、確認後に履歴から削除できる。同じ履歴メニューから、その行のチャットを移動可能なフォルダーまたは「未分類」に移動できる。開いているチャットの改名・削除は会話設定からも操作できる。

### チャットフォルダーの整理

FR-CHT-014 会話履歴に「親フォルダー › 子フォルダー」を表示し、名称と所属先を検索できる。フォルダー内でのチャット作成、サブフォルダーの作成・移動、同じ保存領域の複数チャットの一括移動を提供する。ドラッグ操作と同等の操作を日本語のキーボード操作でも行える。サイドバーのフォルダーを展開すると直下に所属チャットが並び、その行から開ける。移動の成功時は移動先を展開する。

ドラッグ中に移動先の行とパスを示し、フォルダーとチャットを履歴の最上位へ戻せる。

### チャットと整理用フォルダー（AO-PROJECT-CHAT-018 改訂）

FR-CHT-015 「新しいチャット」はフォルダーの選択にかかわらず未分類で開始する。作成後に整理用フォルダーへ移動し、「未分類」で元に戻せる。

FR-CHT-016 Desktop からプロジェクト機能を削除する。FR-PRJ-010 は撤回し、プロジェクト管理に関する従来の GUI 要件（FR-PRJ-001～009、FR-UI-002 の Project 領域、AC-001）は現行版から除外する。履歴は会話とフォルダーだけの一覧とし、既存の会話・フォルダーを保持する。旧プロジェクト名は表示や検索に使用しない。実行記録と内部の所有境界は維持する。

FR-CHT-017 Desktop で履歴と会話を並べているとき、履歴の右端を左右にドラッグするかキーボードを使って、一覧の幅をその場で調整できる。履歴の開閉や一時的な画面幅の制約を経ても、同じウィンドウ内で指定した幅を復元する。会話、検索、選択、下書き、実行の監視とキャンセル操作を維持する。
