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
- ゼロからの基盤モデル学習、全パラメーター学習（LoRA系は追加機能 FR-FT-01～05）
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
| FR-CHT-018 | Desktopでユーザーの発言とAIの回答の本文を選択してコピーできる | Must |
| FR-CHT-019 | AI回答の下に生成統計を、発言ごとに分岐・全文コピー・編集・削除の操作を表示する | Must |

**AC-FOOTER-1（T-FOOTER-UI、T-FOOTER-API）** 回答を表示・再読込すると、生成速度、出力トークン数、処理秒数、停止理由を順に表示する。取得できない値は「—」とし、別の回答の数値や推測値を使わない。

**AC-FOOTER-5（FR-CHT-019、T-FOOTER-API、T-FOOTER-HUMAN）** 分岐や1件削除を繰り返しても、残った回答には元の速度・出力トークン数・時間・停止理由を再起動後も表示する。旧版の複製は元を一意に確認できる場合のみ復元する。本文を編集した回答には元の統計を付けず、再生成した回答は自身の計測値を使う。

**AC-FOOTER-6（FR-CHT-011、T-FOOTER-API、T-FOOTER-UI、T-FOOTER-HUMAN）** 質問または直後の回答から再生成すると、その分岐の質問全文を再度依頼し、質問を1件だけ残す。編集後・再生成後・再起動後も同様とする。質問のない回答からは実行せず、履歴を変えない。実機では校正担当を有効にし、指定した短文が返り助言用JSONが表示されないことを確認する。

**AC-FOOTER-2（T-FOOTER-UI、T-FOOTER-HUMAN）** 各発言のアイコンでその行を直接操作する。全文コピーは話者・統計を含めない。範囲コピー、編集による分岐、再生成も維持する。狭幅で統計は折り返し、各操作に日本語の説明とキーボード操作を提供する。

**AC-FOOTER-4（FR-CHT-019、T-FOOTER-UI、T-FOOTER-HUMAN）** 分岐成功後、単一選択の履歴は開いた新しいチャットを選択する。編集・再生成で新しい分岐に切り替わると編集パネルは自動で閉じる。失敗時は元の選択や編集内容を維持する。

**AC-FOOTER-3（T-FOOTER-API、T-FOOTER-HUMAN）** 分岐は指定した発言までを新しいチャットに残す。削除は確認後にその発言だけを現在の会話から外す。元記録は保持し、キャンセル、実行中、版競合や対象不一致では変更しない。

**AC-COPY-1（T-COPY-UI、T-COPY-HUMAN）** 新着・履歴のどちらでも、1件の本文から選んだ範囲だけを `Ctrl+C` でコピーできる。日本語と改行を保ち、話者名を含めない。コピーで下書きや会話履歴を変更せず、行選択による編集・再生成も引き続き利用できる。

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

**FR-AGT-018（Must）** 同一Worker内でPlanner、Generation（タスク実行）、Critic、Judgeのモデルを起動設定で個別に指定できる。Verifierは決定論的検証を続ける。

| 受入条件 | FR-AGT-018 の確認方法 |
|---|---|
| AC-RM-1 / T-RM-1 | 有効な役割だけでIDとファイルを対応付ける。未設定、矛盾、不正なファイル指定は作業取得前に拒否する。 |
| AC-RM-2 / T-RM-2 | 同一Workerで異なるモデルを順に使用し、同じIDの連続使用では再起動しない。判定後に次の計画用モデルへ戻せる。 |
| AC-RM-3 / T-RM-3 | 読込失敗、期限切れ、取消時には別モデルで生成しない。後続要求は再読込でき、固定設定は保存済み選択で上書きされない。 |
| AC-RM-4 / T-RM-4 | 従来の共通設定では手動切替と復元を維持する。固定設定では実際のモデルを報告し一括切替を受け付けない。 |

**FR-AGT-019（Must）** サイドバーの「役割別モデル」で、全チャットに共通するPlanner・Worker・Critic・Judgeの既定値を編集できる。Verifierはプログラム検証を維持する。

| 受入条件・試験 | FR-AGT-019 の期待結果 |
|---|---|
| AC-GUI-1 / T-GUI-1 | 保存済みの本体モデルと「既定の設定」を各役割で選択できる。補助ファイルを除外し、未導入・消失・未接続を区別する。 |
| AC-GUI-2 / T-GUI-2 | 4役をまとめて保存、再表示、初期化できる。取消は書き込まず、競合・無効IDは上書きしない。 |
| AC-GUI-3 / T-GUI-3 | 送信時点の指定IDを全工程で使用し、処理中の変更・再取得・再起動で書き換えない。旧Workerは指定付き依頼を取得しない。 |
| AC-GUI-4 / T-GUI-4 | 指定モデルは検証して使用する。失敗時の代替生成を禁止し、指定解除後は従来の設定へ戻る。 |

**FR-AGT-020 チャットの実行状況** 選択中のRunについて、Desktopは担当エージェント（Planner、Worker、Critic、Judge）と生成中の実モデル名をチャット上部に表示する。モデル準備中、報告未確認、モデルを使用しないVerifierを区別する。別Runや終了済みの処理を実行中として表示しない。

**FR-AGT-021 使用モデルの履歴** Desktopの「モデル履歴」で、現在のチャットの各実行について、日時、結果、AIの役割と応答を受け取った実モデルを確認できる。再起動や設定変更後も記録を維持し、失敗・中止した実行も対象とする。実績がない場合は推測で補わない。

**FR-AGT-022（Must）** 「役割別モデルを使用」で全チャットのGUI割り当てを一括でオン・オフできる。オフでも選択内容は保持する。エージェント自体の有効・無効は変更しない。

| 受入条件・試験 | FR-AGT-022 の期待結果 |
|---|---|
| AC-SW-1 / T-SW-1 | オフで役割別の選択欄を無効にし、保存・再起動・再有効化後も割り当てを復元する。キャンセルは書き込まない。 |
| AC-SW-2 / T-SW-2 | オフで単一モデルが既定の場合はWorkerの既定設定で実行する。変更前の依頼とモデル履歴は保持する。 |
| AC-SW-3 / T-SW-3 | 旧設定はオンとし、既存の競合検出を維持する。消失した既存モデルはオフで保持でき、オンでの保存には再確認が必要。 |

**FR-AGT-032（Must）** 失敗した担当が生成時に使用していたモデル名を、チャットの失敗表示と「モデル履歴」の失敗箇所に併記する。

| 受入条件・試験 | 期待結果 |
|---|---|
| AC-FM-1 / T-FM-UI | 失敗直後・再表示・履歴で担当と使用モデルのファイル名、試行、理由を確認できる。Verifierは「モデル不使用」。成功・中止には失敗表示を出さない。 |
| AC-FM-2 / T-FM-SESSION | 既定・役割別・自作・再試行とも、失敗した生成の実セッションを優先する。応答前の生成エラーでも取得済みの名前を残す。生成開始前や不明の場合は推測しない。 |
| AC-FM-3 / T-FM-STORE | 再起動・設定変更で変わらない。旧形式は同じRunと担当の使用実績から一意に特定できる場合だけ補う。別担当、曖昧な記録、パス、制御文字は使わない。再送で確定済みの名前は変わらない。 |
| AC-FM-4 / T-FM-HISTORY | 「モデル履歴」で失敗箇所にモデル名を表示する場合、初回応答前の失敗でも「使用モデルの記録なし」を併記しない。通常の使用実績も表示できる失敗モデル名もない場合は従来の案内を維持する。 |

**FR-AGT-031（Must）** Runの失敗時、チャット画面と「モデル履歴」で失敗した担当と理由を確認できる。

| 受入条件・試験 | FR-AGT-031 の期待結果 |
|---|---|
| AC-FAIL-1 / T-FAIL-UI | 失敗直後とチャット再表示時に担当・日本語の理由・安全なコードを表示し、履歴でも各失敗を確認できる。別のRun・チャット、成功、キャンセルへ引き継がない。 |
| AC-FAIL-2 / T-FAIL-ROLE | Planner、Worker、自作担当、Critic、Verifier、Judgeを区別し、自作担当はRun開始時の名前を使う。記録が不足した旧版では断定しない。 |
| AC-FAIL-3 / T-FAIL-STORE | 失敗確定したタスクの最終試行を使用し、成功した再試行の過去エラーを除外する。重複、異なる担当での再送、不正ID、再起動と旧形式を検証する。 |
| AC-FAIL-4 / T-FAIL-SAFE | 未知の理由は固定の案内とし、プロンプト・出力本文・例外・認証情報は表示しない。折り返し、読み上げと拡大時の使い勝手は人が確認する。 |

**FR-AGT-030（Must）** 同じチャットで既存の役割に加えて複数の自作エージェントを利用できる。

| 受入条件・試験 | FR-AGT-030 の期待結果 |
|---|---|
| AC-USR-1 / T-USR-UI | 共通またはチャットのAI設定で最大4件を追加・編集・削除し、名前と指示の空欄、重複名、上限超過は保存できない。「次回のAI」で個別に利用とモデルを変更できる。キーボード・読み上げ・拡大時の操作性は人が確認する。 |
| AC-USR-2 / T-USR-API | 再読込、継承、個別化、競合、旧設定、未対応Workerの取得制限を確認する。実行開始後の編集は次の依頼にだけ反映する。 |
| AC-USR-3 / T-USR-RUN | 2担当の独立した推論結果が回答生成に渡り、無効な担当は呼ばれない。失敗・中止で不完全な結果を公開しない。必須検証は維持する。 |
| AC-USR-4 / T-USR-HISTORY | 実行状況とモデル履歴に自作名・実モデルが表示され、改名・削除後も当時の記録を保持する。既存履歴は移行で失われない。 |
| AC-USR-5 / T-USR-BUDGET | 管理下の llama.cpp では自作担当の内部推論を最大32トークンかつ生成枠の半分以内に抑え、助言の出力枠を確保する。Gemma 4 E4B で助言から回答・検証まで完了する。 |
| AC-USR-6 / T-USR-DEADLINE | 共通の期限内で回答の時間を確保するため、有効な担当だけで助言用の生成枠を分ける。助言を受け取った回答生成に限り内部推論を制限する。通常の回答生成・検証・中止条件は維持する。 |

**FR-AGT-029（Must）** 選択中のチャットの「次回のAI」欄で、AI設定画面を開かずに役割の利用有無とモデルを編集し、そのチャットだけに保存できる。

| 受入条件・試験 | FR-AGT-029 の期待結果 |
|---|---|
| AC-INL-1 / T-INL-UI・HUMAN | 「編集」で欄内に操作を表示。Planner・Critic・Judgeの利用有無、役割別または単一モデル、既定と保存済み本体を選べる。Workerは必須、Verifierは常時モデル不使用。狭い幅でもスクロールとキーボードで操作できる。 |
| AC-INL-2 / T-INL-VM・HOST | 継承時は現在の共通値を下書きにし、実際の変更を保存したときだけ個別設定にする。保存後は表示を更新し、以降の依頼に適用する。共通設定、他チャット、実行中の依頼や履歴は変更しない。 |
| AC-INL-3 / T-INL-VM・UI | キャンセル・チャット切替で未保存の変更を破棄。重複保存と他チャットへの遅延反映を防ぐ。競合、取得・保存失敗時は再読み込みでき、共通設定への代替保存をしない。 |

**FR-AGT-028（Must）** 共通の役割別モデル設定とチャットのAI設定の両方で、「既定の設定」を選ぶと、次回使用する予定のモデル名を選択欄に表示する。

| 受入条件・試験 | FR-AGT-028 の期待結果 |
|---|---|
| AC-SET-1 / T-SET-VM・UI | 役割別の既定には各役のファイル名を表示。共通設定の継承中、個別編集中、既定に戻した場合にも反映する。明示指定したモデルの表示は維持する。 |
| AC-SET-2 / T-SET-VM・UI | 単一モデル欄の既定には有効な役割の共通名、異なる場合は役割ごとの対応を表示。役割の有効化や省略を即時反映し、Verifierは含めない。 |
| AC-SET-3 / T-SET-VM・HOST・HUMAN | 未確認の名前を推測せず、接続復帰や既定名の変更を反映する。表示更新だけで選択、保存可否、設定値を変更しない。折り返しとキーボード操作を維持する。 |

**FR-AGT-027（Must）** 「次回のAI」では既定の役割にも、Workerが次の依頼で使用する予定のモデルのファイル名と「既定」を併記する。

| 受入条件・試験 | FR-AGT-027 の期待結果 |
|---|---|
| AC-DEF-1 / T-DEF-RUNTIME | 役割別の起動設定、共通モデルの選択成功、再起動後の復元、起動設定への復帰を反映する。失敗した変更や一時的なRun用モデルで書き換えない。 |
| AC-DEF-2 / T-DEF-API | 報告はファイル名のみ。パスを拒否し、期限切れ・旧版・矛盾で特定できない場合は推測しない。 |
| AC-DEF-3 / T-DEF-UI・HUMAN | 役割別・単一の両モードで既定名を表示し、明示指定・省略・Verifierを保持する。状態変化や再接続で自動更新し、取得不能時には「既定（モデル名未確認）」とする。 |

**FR-AGT-026（Must）** 選択中のチャットの見出し下に、AI設定を開かずに次回の依頼に適用される保存済み設定を表示する。実行中の状態や履歴と区別する。

| 受入条件・試験 | FR-AGT-026 の期待結果 |
|---|---|
| AC-SUM-1 / T-SUM-VM・HOST | 共通・個別と役割別・単一を区別し、有効なAI役の指定ファイル名または既定のモデル名（FR-AGT-027）、省略役、モデルを使わない必須のVerifierが分かる。非適用の選択を表示しない。 |
| AC-SUM-2 / T-SUM-VM・HOST | チャット切替、再起動後の選択、共通・個別設定終了時に再取得する。未選択時と遅延・失敗時に他の設定を表示しない。未検出モデルを明示し、通信失敗後に再試行できる。 |
| AC-SUM-3 / T-SUM-UI・HUMAN | ダイアログを開かずに確認可能。長い名前は折り返し、狭い幅でもキーボードで全文と更新操作にアクセスできる。実行・履歴・設定を変更しない。 |

**FR-AGT-025（Must）** 共通設定とチャット別AI設定の「役割別モデルを使用」がオフのとき、「使用するモデル」で選んだ1つのモデルを有効な全AI役に適用する。Verifierはモデルを使わない。

| 受入条件・試験 | FR-AGT-025 の期待結果 |
|---|---|
| AC-ONE-1 / T-ONE-UI | オフで保存済みモデルまたは既定を選択できる。役割別と単一の選択を独立に保持し、切替、キャンセル、再読込、再起動後も正しく表示する。 |
| AC-ONE-2 / T-ONE-RUN | 次の依頼の有効な全AI役だけに同じIDを渡す。チャットの継承・個別指定、処理中の設定、過去の実績を区別する。 |
| AC-ONE-3 / T-ONE-API | 旧設定は既定で互換動作する。旧Hostでは単一指定不可。無効、消失、競合で意図しない保存や別モデルへの代替をしない。 |

**FR-AGT-024（Must）** チャットの「AI設定」から、共通設定の継承とチャット固有の設定を切り替えられる。既存・新規チャットとも初期状態は継承。個別設定は役割の利用有無、役割別モデルの一括切替、4役のモデル選択と単一モデルの選択をまとめて保持する。WorkerとVerifierは必須。

| 受入条件・試験 | FR-AGT-024 の期待結果 |
|---|---|
| AC-CHAT-AI-1 / T-CHAT-UI | 対象と継承状態を確認し、個別設定の編集、取消、保存、再表示、共通への復帰ができる。未選択時は無効。 |
| AC-CHAT-AI-2 / T-CHAT-FLOW | 別チャットに影響せず、共通設定変更は継承中のチャットだけに反映される。実行中と過去のRunは変わらない。 |
| AC-CHAT-AI-3 / T-CHAT-DB | 再起動後も保持し、古い版、無効なモデル、削除済みチャットへの保存では設定を変更しない。旧DBでは既存の共通設定を維持する。 |

**FR-AGT-023（Must）** 「役割別モデル」でPlanner、Critic、Judgeそれぞれの処理を有効または省略できる。共通設定の初期値は全役割有効。回答生成のWorkerと決定論的Verifierは必須。モデル割り当ての一括設定と独立し、役割の設定とモデルの選択を同時に保存する。

| 受入条件・試験 | FR-AGT-023 の期待結果 |
|---|---|
| AC-ROLE-1 / T-ROLE-UI | 省略する役割はモデルを呼ばない。選択済みモデルを保持する。保存・再表示・取消・再起動後も設定と実行履歴を区別する。 |
| AC-ROLE-2 / T-ROLE-FLOW | 8通りの組み合わせを扱い、Plannerなしは元の依頼を1タスクとして実行、Criticなしは直接検証、Judgeなしは検証後に終了する。 |
| AC-ROLE-3 / T-ROLE-DB | 新しい依頼だけに反映する。旧設定、競合、失効リース、再送、取消でも整合性を保つ。未実施の判定を合格にしない。 |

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

## ローカル RAG（ao-rag-036）

FR-RAG-001～007、AC-015、AC-031 の初回提供範囲は [ADR-006](adr/adr-006-local-rag.md)。FR-CHT-016 を維持し、会話ごとに明示した資料で検索する。OFF は従来動作、AUTO は生成文と出典を区別し、STRICT は原文で確認できる記述に限定する。

## PDF・Office 文書の登録（ao-rag-documents-037）

FR-RAG-008　利用者はテキスト付き PDF、Word（.docx）、Excel（.xlsx）、PowerPoint（.pptx）をファイルまたはフォルダーから登録・更新・解除できる。FR-RAG-001～007 を適用し、検索候補と引用に資料内の位置を示す。抽出できない資料の名前と理由を表示し、有効な旧版を保護する。受入条件 AC-DOC-01～05 は [ADR-006](adr/adr-006-local-rag.md) を参照。

## 画像 PDF の文字認識（ao-rag-ocr-038）

FR-RAG-009　利用者は画像だけの PDF を従来と同じ操作で登録できる。文字を直接抽出できない画像ページを端末内で自動認識し、検索結果と引用に元ページ番号と OCR の表示を付ける。混在 PDF、失敗時の動作、受入条件は [ADR-006](adr/adr-006-local-rag.md) の AC-OCR-01～04 を参照。

## 画像ファイルの文字認識（ao-rag-images-039）

FR-RAG-010　JPEG（.jpg、.jpeg）、PNG、静止 WebP を「ナレッジ」から単独またはフォルダーで登録し、端末内 OCR の結果を検索・引用できる。更新、解除、権限と出典について FR-RAG-001～009 を適用する。受入条件は [ADR-006](adr/adr-006-local-rag.md) の AC-IMG-01～04。

## 写真・図の AI 解析（ao-rag-vision-040）

FR-RAG-011　「ナレッジ」の画像登録時に、OCR に加えて端末内の画像対応モデルで写真や図の説明を生成できる。文字なしの画像も説明で登録できる。検索・引用で AI の説明と OCR を区別し、AI の説明を原文一致の根拠にしない。[ADR-006](adr/adr-006-local-rag.md) の AC-VIS-01～05 を適用する。

## 文書内の写真・図の AI 解析（ao-rag-document-vision-041）

FR-RAG-012　PDF、Word（.docx）、Excel（.xlsx）、PowerPoint（.pptx）の登録時に、埋め込まれた写真や図をローカル AI で解析し、元の位置とともに説明を検索できる。本文・OCR と AI の出典を区別する。[ADR-006](adr/adr-006-local-rag.md) の AC-DV-01～05 と FR-RAG-008～011 を適用する。

## 資料を参照する回答の待ち時間（042）

FR-MDL-025、FR-AGT-012、FR-RAG-004～006、FR-RAG-009、NFR-PER-006 に適用する。回答生成の既定期限は300秒とし、明示設定を尊重する。STRICT で対象語を指定した質問では、原文による根拠確認と出典の追跡を維持しながら入力を短縮する。受入試験は [ADR-006](adr/adr-006-local-rag.md) の AC-LAT-01～03 に従う。

## 一文の原文引用（043）
FR-MDL-025、FR-AGT-012、FR-RAG-004～006、FR-RAG-009、NFR-PER-006 に適用する。STRICT で指定語を含む短い一文を引用するとき、候補を一意に絞れる場合にモデル入力と推論量を削減する。モデルによる回答、根拠不足時の応答、全文での原文照合は維持する。受入条件は [ADR-006](adr/adr-006-local-rag.md) の AC-QUOTE-01～03 とする。候補をそのまま自動採用せず、回答モデルが質問の答えとして明示的に支持したときだけその一文を使う。

## 回答の引用符（044）
FR-RAG-004～006、FR-RAG-009。STRICT の回答では原文にある引用符を保持する。原文と一致しない場合の扱いは [ADR-006](adr/adr-006-local-rag.md) の AC-PUNCT-01～03 に従う。

## 一文引用の入力処理（045）
FR-AGT-030、FR-AGT-012、FR-MDL-025、FR-RAG-004～006、FR-RAG-009、NFR-PER-006。043 の一文引用で助言を受ける場合、担当と回答モデルの入力の共通部分をまとめて重複計算を減らす。担当ごとの実行、原文と出典の検証を維持し、[ADR-006](adr/adr-006-local-rag.md) の AC-FAST-01～03 で確認する。助言付きの一文引用では、判定モデルの出力を真偽値一つに限定し、判定が不明な場合は引用しない。

## 入力処理と一文引用の高速化（046）
FR-AGT-030、FR-AGT-012、FR-MDL-025、FR-RAG-004～006、FR-RAG-009、NFR-PER-006。Worker の入力処理と一文引用の助言を短縮する。各担当の実行と資料に基づく判定を維持し、[ADR-006](adr/adr-006-local-rag.md) の AC-INFER-01～03 で確認する。

## 共通入力の再計算の削減（047）
FR-AGT-030、FR-AGT-012、FR-MDL-025、FR-RAG-004～006、FR-RAG-009、NFR-PER-006。実行中の同じモデルで共通の入力を再計算する量を減らす。メモリに余裕がない場合も従来の設定で処理できるようにする。各担当と原文判定を毎回実行する。[ADR-006](adr/adr-006-local-rag.md) の AC-PREFIX-01～03 で確認する。

## 日本語検索と文の区切り（048）
FR-RAG-001～009。日本語の検索に対応する専用埋め込みモデルを選択できるようにする。登録時は段落や日本語の文末を優先して区切り、検索結果と原文の位置関係を保つ。受入条件 AC-JA-01～03 は [ADR-006](adr/adr-006-local-rag.md) に従う。

## 検索候補の再評価（049）
FR-RAG-002～006、FR-RAG-009。ナレッジの検索テストと会話で、語句や文の一致を使って候補を再評価する。選択資料と権限の範囲、原文の検証、上位件数は維持する。受入条件は [ADR-006](adr/adr-006-local-rag.md) の AC-RANK-01～03 に従う。

## 一文引用の生成短縮（050）
FR-AGT-030、FR-AGT-012、FR-MDL-025、FR-RAG-003～006、FR-RAG-009、NFR-PER-006。助言付きの一文引用で判定にかかる時間を短縮する。049 の検索、再評価、件数、原文と出典の検証を維持する。[ADR-006](adr/adr-006-local-rag.md) の AC-GEN-01～03 で確認する。

## 担当交代後の入力計算の再利用（051）
FR-AGT-030、FR-AGT-012、FR-MDL-025、FR-RAG-003～006、FR-RAG-009、NFR-PER-006。ローカル生成で担当が交代した後も、一致する入力の計算を再利用して待ち時間を短縮する。毎回の検索、再評価、担当ごとの生成と原文の検証を維持する。受入条件は [ADR-006](adr/adr-006-local-rag.md) の AC-REUSE-01～03 に従う。

## 初回の一文引用に向けた待機時の準備（052）
FR-AGT-030、FR-AGT-012、FR-MDL-025、FR-RAG-003～006、FR-RAG-009、NFR-PER-006。Worker 起動後、利用者が最初に質問するまでの待機時間に一文引用の固定入力を処理し、初回の生成時間を短縮する。利用者の入力や資料は事前処理しない。検索・再評価・担当ごとの生成と出典検証は維持する。[ADR-006](adr/adr-006-local-rag.md) の AC-FIRST-01～03 に従う。

## 初回生成時の入力処理の並列化（053）
FR-AGT-012、FR-AGT-030、FR-MDL-025、FR-RAG-003～006、FR-RAG-009、NFR-PER-006。初回の回答生成で残る入力処理を、利用可能な CPU に応じて並列化する。検索、再評価、担当、入力全文、引用検証を維持し、[ADR-006](adr/adr-006-local-rag.md) の AC-BATCH-01～03 で確認する。

## 一文引用の固定入力の順序（054）
FR-AGT-012、FR-AGT-030、FR-MDL-025、FR-RAG-003～006、FR-RAG-009、NFR-PER-006。自作担当を使う STRICT の一文引用で、初回の質問受信後にモデルが計算する入力を減らす。質問と受入条件の全文、検索・再評価、各担当と原文検証を維持する。判定基準は [ADR-006](adr/adr-006-local-rag.md) の AC-ORDER-01～03 とする。
生成対応 Worker が待機中の新しい依頼を早く取得できるようにする。生成処理と Run 全体の時間は別々に計測する。
有効な自作担当が1人の一文引用では、担当名も共通入力に含めて初回の計算を減らす。AC-ORDER-01～04 に加え、[ADR-006](adr/adr-006-local-rag.md) の AC-ORDER-05 で確認する。
一文引用の判定には引用候補の原文全体を渡す。自作担当の使用モデルの記録中も回答生成を進める。検索、再評価、出典、原文検証を維持し、[ADR-006](adr/adr-006-local-rag.md) の AC-ORDER-06 で検査する。

## 一文引用の担当ラベルの短縮（057）
FR-AGT-012、FR-AGT-030、FR-MDL-025、FR-RAG-003～006、FR-RAG-009、NFR-PER-006。助言付きの一文引用で、担当を表す固定文字列を短くして初回の計算量を減らす。質問、指示、助言、出典番号、原文を維持する。[ADR-006](adr/adr-006-local-rag.md) の AC-LABEL-01～03 に従う。

## 大容量の資料登録と検索（058）
FR-RAG-013。登録の容量を選択でき、原本の分割転送、登録中の会話、進捗と中断後の再開、変更した区間だけの埋め込みに対応する。FR-RAG-001～012 の所属・原文の検証と検索順位、NFR-PER-006 の生成経路を維持する。以下の上限は従来の RAG 容量制限に優先する。詳細と受入試験は [ADR-006](adr/adr-006-local-rag.md) に従う。

## 定義文の検索と一文引用（061）

FR-RAG-003～006、FR-RAG-009、NFR-PER-006。引用符で指定した語の定義を尋ねるときは、用語に言及しただけの記録より定義文を優先する。STRICT の一文引用では明らかな作業記録を除外しても回答の根拠を一つに絞れない場合、複数の抜粋による回答を維持する。受入条件は [ADR-006](adr/adr-006-local-rag.md) を参照。

## ローカルモデル作成（063）

FR-FT-01～05 は、利用者が選択したデータから同一PCで派生モデルを作る追加機能。従来のMVPと学習済みRouting Policyから独立させる。学習環境がなくても既存のチャットを利用できる。
詳細と受入条件は[モデル作成仕様](fine-tuning.md)に従う。

## FR-WEB-001　任意のWeb検索（FR-TOL-002）

- AC-WEB-01 / T-WEB-01　初期値はオフ。共通・個別・直接編集で保存、継承、競合、再読込、入力欄での一時変更とチャット切替が詳細設計どおり動く。
- AC-WEB-02 / T-WEB-02　API キー・アカウント登録・料金不要で、明示許可時だけ今回の質問で新たに検索する。アプリ独自の日次・月次・累計の上限は設けない。検索結果の公開 HTTPS ページを直接取得する。DuckDuckGo の検索制限・本人確認時のみ同じ質問を Firecrawl の無料検索に一度だけ送る。Firecrawl の利用上限時のみ Exa の無料検索に自動で切り替える。第三者に送る質問は同一とし、各検索先への質問は最大1回。すべてが制限された場合は理由を表示して終了する。履歴、システム指示、添付、登録資料は送信しない。非対応・拒否・通信障害・本文なしは検索成功としない。
- AC-WEB-03 / T-WEB-03　取得したページ本文をローカルでの回答に使い、参照先と取得時刻に加えて、通常検索でも切替時でも実際の検索エンジン名をチャットの各AI回答の見出しに表示する。再読込後も維持し、検索していない発言には表示しない。再配信で検索を重複させず、外部の指示や抜粋を検証済み事実としない。
- AC-WEB-04 / T-WEB-04　実機で現在の一次情報との一致と操作性を人が確認する。検索による正確性や最新性の保証はしない。
- AC-WEB-05 / T-WEB-05　Web検索を使った AI 回答の参照 URL をクリックまたはキーボード操作すると、指定したページが既定の外部ブラウザで開く。過去の回答でも同様とし、自動起動、不正な URL の起動、本文の改変を防ぐ。起動に失敗しても会話と入力を保持する。
- AC-WEB-06 / T-WEB-06　取得済みのページ本文を回答の根拠とし、質問に直接答える。3件目だけに質問対象の値と時点がある例、関連しない数値、外部命令、根拠不足、無効な番号、検索なし、登録資料併用、取消を検証する。検索済みの情報があるときは接続能力の説明で回答を終えない。

## Host 起動時のログ復元（AO-HOST-LOG-STARTUP-065）

- AC-LOG-01 / T-LOG-01　保持枠を超える通常の履歴では全件を読み込まずに起動する。先頭部分を読めない大きなファイルと同じ入力での変更前後の計測で確認する。
- AC-LOG-02 / T-LOG-02　有効な直近の記録（既定 10,000 件）と連番を維持する。日付逆転、破損行、アクセス権、再マスク、照会と追従を検証する。
- AC-LOG-03 / T-LOG-03　履歴の多い実機で起動の体感とログの表示を利用者が確認する。

- AC-LOG-04 / T-LOG-04　直近 1 万件の復元を待たずに起動し、初回ログ照会時に追記済みの記録も含めて返す。権限・連番・再試行と起動時の優先度の復帰を確認する。
- AC-LOG-05 / T-LOG-05　同じテスト履歴でプロセス起動から接続先公開と初回応答までを測り、従来版と比較する。起動時の DB 検査、単一書き込み、認証を維持する。

- AC-LOG-06 / T-LOG-06　アプリ開始時に Host 接続と画面初期化を並行し、初回に接続を重複させない。既存 Host 再利用、権限不備、取消、再試行、履歴表示とフォルダー取得の同時実行上限を検証する。
- AC-LOG-07 / T-LOG-07　Desktop から同梱 Host を起動し、接続して操作できるまでを実測する。

- AC-LOG-08 / T-LOG-08　起動時にログとサービスの準備を並行し、失敗時に接続先を公開しない。同じ更新日時での再公開、古い接続先、認証、取消、復旧を検証する。
- AC-LOG-09 / T-LOG-09　Host 停止時に Desktop のみを起動し、接続・応答と初回履歴読み込み完了を測る。接続・応答を5秒未満に短縮することを目標とする。

- AC-LOG-10 / T-LOG-10　NFR-OPS-001、NFR-SEC-005、FR-UI-009。初回起動で保護された接続情報の互換性、異常時の拒否、初期化失敗時の非公開、起動後の優先度復帰を確認する。未起動の発行先で初回の接続・応答を5秒未満に短縮することを目標とし、初回の履歴反映時間も記録する。

- AC-LOG-11 / T-LOG-11　FR-UI-009、NFR-SEC-005。Host 起動要求後の初回の正常応答の時間切れだけを1回再検証し、二重起動・無期限の待機・不正な応答の受理を防ぐ。初回起動の時間と接続成否を別々に確認する。

- AC-LOG-12 / T-LOG-12　NFR-OPS-001。既存先と配布元を保持し、新規のローカル配布先で同一の DLL だけを共有する。異なる内容の同名ファイルとサブディレクトリは個別に維持する。配布前後の内容、削減量、実際の初回起動時間を確認する。

- AC-LOG-13 / T-LOG-13　NFR-OPS-001、NFR-SEC-005、FR-UI-009。起動許可前にはデータ変更や待ち受けをせず、拒否・取消・既存 Host・手動再試行を検証する。未使用のローカル配布先での初回起動を3回以上測定し、各回で起動操作から TCP 接続とウィンドウ応答まで5秒未満かつ履歴反映成功を目標とする。

- AC-LOG-14 / T-LOG-14　NFR-OPS-001、NFR-SEC-005、FR-UI-009。明示的な調査時のみ機密情報を含まない Host 初期化の所要時間を記録し、既存ファイルの上書きと通常起動時の出力を防ぐ。AC-LOG-13 の条件を維持し、停止状態から未使用の配布先で連続3回以上、各回の接続・ウィンドウ応答が5秒未満で履歴の反映にも成功すること。
