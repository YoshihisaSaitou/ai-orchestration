# AI Orchestration Application Operations and Maintenance Guide

## 1. Document information

| Item | Value |
|---|---|
| Document | Operations and maintenance guide |
| Target | Windows 11 local installation |
| Application | C#/.NET + WinUI 3 |
| Distribution | Signed self-contained MSIX x64 |
| Status | MVP operational baseline |

## 2. Purpose

本書は、開発環境構築、Application導入、初期設定、起動/停止、Model管理、監視、Backup/Restore、Update、障害対応、Log採取、削除を安全に実施する手順を定義する。

## 3. Roles and responsibility

| Role | Responsibility |
|---|---|
| End user | Project/Model選択、Approval、日常利用、問題報告 |
| Local administrator | Install、Storage、Runtime、Driver、Backup、Recovery |
| Developer | Build、Migration、Test、Adapter compatibility |
| Release manager | Version、署名、MSIX、Release note、Rollback package |
| Security reviewer | Permission、Tool、Secret、Prompt injection、Audit review |

単一ユーザー環境では同一人物が複数Roleを持てるが、Release署名Keyと日常利用Credentialは分離する。

## 4. Environment baseline

### 4.1 Development machine

| Item | Requirement |
|---|---|
| OS | Windows 11 x64, supported update level |
| IDE | Visual Studio 2026 |
| Workload | WinUI application development |
| SDK | .NET 10 SDK or project-pinned later LTS |
| Windows SDK | Project-pinned supported version |
| Version control | Git |
| Database | Application-bundled SQLite + Microsoft.Data.Sqlite |
| Model runtime | Project-approved local runtime implementation |
| Shell | PowerShell 7 recommended |

MicrosoftのWinUI 3 quick startは必要Workload、Developer Mode、.NET SDK要件を案内している。[WinUI 3 setup](https://learn.microsoft.com/windows/apps/get-started/start-here?tabs=stable)

### 4.2 End-user machine

- Windows 11 x64
- Application/SQLite/Model用の十分なDisk
- 選択Modelに必要なRAM/VRAM
- GPU使用時は対応Driver
- Application packageに同梱されたSQLite（外部Database ServerのInstall不要）
- 選択したLocal Model Runtime
- Model検索/DownloadやExternal Tool利用時だけNetwork

ApplicationはHardware Profilerで具体的な不足量を表示する。固定のVRAM最低値だけで全モデル互換を保証しない。

## 5. Directory layout

標準Logical layout:

```text
%LOCALAPPDATA%\AiOrchestration\
├── config\
│   ├── appsettings.local.json
│   └── endpoint.json
├── logs\
├── data\
│   ├── ai-orchestration.db
│   ├── ai-orchestration.db-wal
│   └── ai-orchestration.db-shm
├── artifacts\
├── downloads\
│   ├── partial\
│   └── quarantine\
├── diagnostics\
├── backups\
└── runtime\
```

Model Directoryは容量の大きい別Driveを選択できる。Model fileをApplication package、Project Repository、OneDrive等の意図しない同期Folderへ既定保存しない。

Path要件:

- Current userだけにWrite権限を付与する。
- Artifact/Model DirectoryをProject Rootと混同しない。
- Junction/Symlinkを使用する場合はApplicationのPath検査を通す。
- Backup先はSourceと異なるPhysical diskまたは管理された外部媒体を推奨する。

## 6. Development environment setup

### 6.1 Prerequisite verification

PowerShellでVersionを確認する。

```powershell
dotnet --info
git --version
```

Visual Studio InstallerでWinUI application development workloadが導入されていることを確認する。Repositoryの`global.json`と異なるSDKだけが存在する場合は、指定SDKを追加する。

### 6.2 Repository restore and build

Repository Rootで実行する想定Command:

```powershell
dotnet restore --locked-mode
dotnet build -c Debug --no-restore
dotnet test -c Debug --no-build
```

実際のSolution名と追加GateはRepositoryの`AGENTS.md`/READMEを正とする。Lock file不一致を自動更新で隠さず、依存更新としてReviewする。

### 6.3 Local database

1. 外部Database ServerをInstallしない。
2. Application packageへ固定VersionのSQLite native libraryとMicrosoft.Data.Sqliteが含まれることを確認する。
3. First runで`%LOCALAPPDATA%\AiOrchestration\data`をCurrent-user ACLで作成する。
4. ApplicationがSQLite fileとSchemaを原子的に作成する。
5. `journal_mode=WAL`, `foreign_keys=ON`, `synchronous=FULL`, bounded `busy_timeout`を検証する。
6. `quick_check`、Schema version、Read/write smoke testを実行する。
7. RAG Vector Indexが未作成の場合はSQLite正本から作成し、完了までDegradedと表示する。

DB pathをCommand line、Log、public errorへ記録しない。SQLite CLIや任意SQL ToolでApplication DBを直接操作せず、Diagnostics/Migration/BackupのApplication commandだけを使用する。

### 6.4 Developer Mode and debugging

- WinUI 3 AppのDeploy/Debugに必要なDeveloper Modeを有効にする。
- Desktop、Host、Workerの複数Process起動Profileを用意する。
- Visual Studioの`Debug | x64`では`Desktop (Unpackaged Debug)`を使用する。この構成はWindows App SDKと.NETをself-containedで出力し、MSIX用Deployment Managerを起動しない。`Desktop (Package - Release only)`は`Release | x64`のMSIX配置確認に限定し、Debug構成では選択しない。
- Debug成果物の`WindowsPackageType`は`None`、`WindowsAppSDKSelfContained`と`SelfContained`は`true`でなければならない。`Desktop (Unpackaged Debug)`で`DeploymentInitializeOptions`またはDeployment ManagerのCOM例外が出た場合は、古いMSIX構成のDesktopプロセスを終了してClean/Rebuildし、選択中の構成と起動Profileを再確認する。
- DebugでもProduction Model/External write Credentialを使用しない。
- Model Tool/External APIはTest account、Mock、Read-only credentialを優先する。

## 7. Application installation

### 7.1 Pre-install checks

- OS/architectureが対象内である。
- MSIX署名Chainを検証できる。
- Application/SQLite/Model用Diskが十分である。
- 既存VersionとDB Schemaの互換性がある。
- Backup先が利用可能である。
- Package内SQLite/Data Provider/Vector AdapterがRelease manifestの対応Version/Hashと一致する。

### 7.2 MSIX installation

1. Release note、Version、Publisher、Hashを確認する。
2. 署名済みMSIXをWindows標準UIまたは管理された配布ToolでInstallする。
3. Start Menu entryからApplicationを起動する。
4. First-run checkの結果を確認する。
5. Database connection/Migrationを完了する。
6. Model Runtimeを選択または検出する。
7. Model Directory、Artifact Directory、Log retentionを設定する。
8. Diagnostics smoke testを実行する。

MSIXはWindowsのPackage identity、Install/Uninstall、Update管理を提供する。[MSIX overview](https://learn.microsoft.com/windows/msix/overview)

### 7.3 First-run wizard

| Step | Check/action |
|---|---|
| Environment | OS、CPU、RAM、GPU、VRAM、Disk |
| Database | SQLite file/ACL、Schema、WAL、integrity、Vector Index state |
| Storage | Model、Artifact、Backup directory |
| Runtime | Local Runtime detection、Loopback、API capability |
| Network | Offline/default-deny、Proxy、Catalog permission |
| Security | Project Root policy、Approval mode、Secret Store |
| Model | Hugging Face検索/Repository URL、Download、Install、VLM/Reasoning Capability |
| Startup | OSログイン時自動起動を既定OFFで選択。Model自動Loadなし |
| Verification | Local inference smoke test、DB write/read、Event stream |

Wizard中にCloud AI API keyを必須にしない。

## 8. Startup and shutdown

### 8.1 Normal startup

1. DesktopのSingle-instance lockを取得する。
2. Desktopを開くとLocal Hostに自動接続する。停止中なら同梱のHostがバックグラウンドで起動し、接続後に会話履歴が表示される。失敗時は画面のエラーを確認し、「接続」で再試行する。
3. DB connectionとSchema versionを検査する。
4. Workerを起動し、Expired lease/Paused Runを検出する。
5. Local Model RuntimeのHealth/CapabilitiesをProbeする。
6. UIに`Ready`または`Degraded`を表示する。

Runtime未起動でも、Project/Chat/設定/履歴閲覧はDegraded modeで利用可能にする。

### 8.2 OS login auto-start

- 自動起動はMSIXのユーザー単位Startup Taskを使用し、Install直後は`disabled`とする。
- UserがSettingsで有効化したときだけOS状態を照会してEnableする。管理者権限、Registry Run Key、Startup Folderへの独自Shortcutを要求しない。
- Windows側で無効化/拒否された場合は`disabled_by_user`, `disabled_by_policy`, `unavailable`を表示し、Applicationが繰り返し再Enableしない。
- 自動起動ではSingle-instance確認、Hostの軽量起動、DB/Schema Health、Tray/Background表示までとする。Model Load、Hugging Face通信、Download、Run開始/再開、Tool実行を行わない。
- Enable/Disable後はSettings再読込と次回ログインで動作を検証する。Task Manager/Windows Settingsからの変更もApplication表示へ反映する。

Startup Taskの状態とユーザー制御はMicrosoftの[`StartupTask` API](https://learn.microsoft.com/uwp/api/windows.applicationmodel.startuptask)を基準とし、Manifest宣言だけで自動的にEnableされたとみなさない。

### 8.3 Normal shutdown

1. 新規Run受付を停止する。
2. 実行中Runに完了待機、Pause、Cancelの選択を提示する。
3. Tool/Model StreamingをCancelまたは安全なCheckpointへ移行する。
4. Outbox/EventをFlushする。
5. Idle ModelをPolicyに従ってUnloadする。
6. Worker、Host、Desktopの順で停止する。

Processを強制終了する前に、外部Writeの結果不明状態がないか確認する。

### 8.4 Safe mode

次の場合にSafe modeで起動する。

- DB Migration未完了/失敗
- Application/Schema Version非互換
- 連続Crash検出
- Config破損
- Artifact/Model Directory Access異常

Safe modeではDB write、Run開始、Model Install、Tool実行を禁止し、Backup、Diagnostics、Config修復、Migration再試行だけを許可する。

## 9. Routine operations

### 9.1 Daily checks

- Application/Host/WorkerのHealth
- Nonterminal Runと長時間`running` Task
- Pending/expired Approval
- Model Runtime Processと異常終了回数
- DB/Model/Artifact/Log Disk空き容量
- Outbox/Work queue backlog
- 期限を超えた`in_progress` Idempotency recordとReconciliation待ち
- Backupの最終成功時刻
- Security/Permission deniedの急増

### 9.2 Weekly checks

- SQLite DB/WAL size、page/freelist growth、WAL checkpoint、busy/locked頻度
- Audit/Run/Artifact retention job
- Model Directoryの未参照/partial/quarantine file
- Catalog/Runtime AdapterのCompatibility notice
- Evaluation regressionの変化
- Routing Policy別のTask class Metric、Fallback/Override、Outcome未記録、Drift
- VLM画像Validation failure、Reasoning mode unsupportedの急増
- Windows/GPU Driver/Runtime更新予定
- Restore testの最新結果

### 9.3 Monthly checks

- Backupから隔離環境へのRestore test
- MSIX署名証明書の有効期限
- Secret/tokenの棚卸し・Rotation
- Project Folder accessと不要Project Archive
- Model License/Source/Revisionの棚卸し
- Hugging Face Token/Access、Gated model権限、許可Redirect/Proxy設定の棚卸し
- Active/Shadow Routing Policy、Feature Schema、Promotion/Rollback履歴の棚卸し
- SQLite/Data Provider/Vector Adapter update計画
- Security dependency scanとSBOM更新

## 10. Monitoring

### 10.1 Health states

| State | Meaning |
|---|---|
| Healthy | 必須Component利用可能 |
| Degraded | 一部Runtime/Tool unavailable、閲覧等は利用可能 |
| Unhealthy | DB/Schema/Host等の必須Component unavailable |
| Maintenance | Migration/Backup/Restore/Update中 |

### 10.2 Metrics

| Category | Metrics |
|---|---|
| Run | completion、failure、cancel、duration、retry |
| Queue | depth、oldest age、lease expiry |
| Model | load time、TTFT、tokens/s、context、OOM、fallback |
| Hardware | RAM、VRAM、GPU utilization、Disk |
| Tool | success、timeout、denied、approval latency |
| DB | open/query latency、size、WAL、busy/locked、checkpoint、integrity status |
| RAG | ingestion failures、search latency、index size |
| Evaluation | completion、accuracy、hallucination、citation correctness |
| Routing | policy version、task class quality、fallback/override、regret、shadow agreement、outcome lag |
| VLM | image validation failure、format/dimensions、VLM unavailable、decode time |
| Startup/CLI | auto-start result/duration、CLI reconnect/cancel、log stream disconnect |

### 10.3 Initial alert guidance

Hardware/Model差が大きいため、固定閾値は運用開始後のBaselineで調整する。初期Guardrail:

- Disk freeが10%未満またはModel Download必要量未満: Warning/Install block
- DB connection failure: Critical
- Dueかつ未処理/未最終失敗のOutbox oldest ageが5分超: Warning
- Outbox `failed_at`増加または最終失敗Messageが1件以上: Warning、原因確認と明示的Reconciliation
- Work lease expiryが連続3回: Warning
- Model Process crashが10分で3回: Circuit open/Warning
- Checksum mismatch: Critical、対象File quarantine
- Non-Loopback Model endpoint検出: Critical、connection block
- Backupが設定周期の2倍以上未成功: Warning
- Routing Safety Gate violation: Critical、対象PolicyのPromotion block/rollback
- Routing Outcome未記録が完了Runの1%超または15分超: Warning
- 画像Validation failureの急増: Warning。攻撃/壊れた入力/Decoder regressionを切り分ける

## 11. Logs and diagnostics

### 11.1 Log files

ComponentごとにStructured JSON logを分ける。

```text
logs\desktop-YYYYMMDD.jsonl
logs\host-YYYYMMDD.jsonl
logs\orchestrator-YYYYMMDD.jsonl
logs\tool-worker-YYYYMMDD.jsonl
logs\model-runtime-YYYYMMDD.jsonl
logs\routing-YYYYMMDD.jsonl
```

### 11.2 Required fields

`timestamp`, `level`, `component`, `event_id`, `correlation_id`, `run_id`, `task_id`, `tool_call_id`, `routing_decision_id`, `policy_version`, `message`, `error_code`, `duration_ms`。

### 11.3 Prohibited fields

- Secret/API key/password/session token
- Unredacted environment variables
- Credential-bearing URL
- Non-policy-approved Prompt/Output全文
- Restricted File content
- Raw approval capability token
- Provider内部Reasoning/Thinking content
- System Prompt本文、画像Bytes/EXIF、Hugging Face Token/署名URL

### 11.4 Diagnostics bundle

GUIまたはCLIからSupport bundleを作成できるようにする。内容:

- Application/OS/.NET/Windows App SDK Version
- SQLite/Data Provider/Schema/Vector Adapter Version
- Runtime/Adapter VersionとCapability
- Redacted Config
- Recent structured logs
- Health/metric snapshot
- Relevant correlation IDs
- Model manifest（Model file本体を除く）
- Migration history

作成前に含有項目を表示し、UserがReview/除外できるようにする。Bundleを自動送信しない。

### 11.5 CLI log and interactive chat operation

```powershell
localai logs --since 1h
localai logs --correlation <correlation-id> --follow
localai logs --level warning --component host --limit 100 --json
localai chat interactive --project <project-id> --reasoning model_default
```

- `logs`/`--follow`はLocal HostのRedaction済みLog APIを使用し、Fileを直接Tailしない。
- `--level`は指定Level以上、`--correlation`と`--component`は完全一致とする。`--since`はUTC ISO 8601または`s/m/h/d`付き相対期間、`--limit`は1-200とし、無制限Queryを行わない。
- Support時はTime windowとCorrelation IDを優先し、無制限期間のLogを共有しない。
- Interactive Chatでは`Ctrl+C`で現在RunをCancelする。CLI終了後も確定済みChat履歴はHost/DBに残る。
- 画像は`--image <path>`で指定できるが、CLIが直接Runtimeへ送らずHostのImage validationを必ず通す。

## 12. Model operations

### 12.1 Install

1. Model CenterでHugging Faceを検索するか、Repository ID/URLを直接入力する。
2. Canonical Repository ID、Source、Publisher、Requested Revision、Resolved Commit、License、Gated/Private状態を確認する。
3. Variant/Quantizationを選択する。
4. RAM/VRAM/Disk互換性を確認する。
5. 必要なLicenseへ同意する。
6. Downloadを開始する。
7. Size/Checksum検証を待つ。
8. Capability Probe結果を確認する。
9. Roleへ`fixed`または`auto`で割り当てる。
10. Smoke evaluationを実行する。

Gated/Private repositoryはHugging Face側の利用条件/Access承認が完了していることを確認し、TokenをWindows Credential Manager等のSecret Storeへ登録する。TokenをCLI引数、URL、設定File、Support bundleへ貼り付けない。HTTP、Hugging Face以外の直接URL、未許可RedirectはInstallしない。

### 12.2 Load/unload

- Runtime Monitorで現在のRAM/VRAMを確認する。
- Run実行中Modelは原則Unloadしない。
- Idle TTLまたは明示操作でUnloadする。
- OOM発生時はContext/Concurrency/Quantizationを下げる。
- 同じModel/Variantの重複Processを避ける。

### 12.3 Update

- Updateは新Revision/Variantを別Installationとして導入する。
- 既存Modelを上書きしない。
- Capability ProbeとEvaluationを実行する。
- Role Assignmentを新Installationへ切り替える。
- 問題があれば旧Assignmentへ戻す。
- 旧Model削除は参照Run/Evaluation/Roleを確認してから行う。

### 12.4 Remove

- Load中、Run使用中、Role参照中を検査する。
- Model fileの対象PathとSizeを表示する。
- 明示確認後にRuntime登録解除とFile削除を行う。
- Provenance、License、Evaluation MetadataはRetention期間保持する。
- 削除失敗時にDBだけを`removed`へしない。

### 12.5 VLM and image input

1. Installationの`image_input` Capabilityが`verified`であることを確認する。
2. Model Profileの許可形式、最大枚数/Bytes/Dimensions/Pixel/Frameを確認する。
3. JPEG、PNG、静止WebPの代表画像でSmoke testし、画像なしのText入力もRegression確認する。
4. 拡張子偽装、破損、過大画像、Animated WebPが推論前に拒否されることを確認する。
5. Original/Normalized ArtifactのRetentionとDisk使用量を確認する。

Decode crash/timeoutが増加した場合は新規画像受付を停止または上限を縮小し、該当ArtifactをQuarantineする。未検証画像を別Decoder/外部Serviceへ自動送信しない。

### 12.6 Reasoning/Thinking control

- Runtime Adapterごとの`model_default/enabled/disabled`対応MatrixとProbe結果を確認する。
- Unsupported modeは明示Errorであり、Model既定へ黙ってFallbackさせない。
- Debug/Trace levelを上げても内部Reasoning/Thinking contentがUI、API、DB、Log、CLI、Support bundleへ出ないことをReleaseごとに検証する。
- 品質比較ではReasoning mode、Model/Runtime build、Prompt/Policy VersionをSnapshotする。

### 12.7 Routing policy lifecycle

MVPは`DeterministicRoutingPolicyV1`等の承認済みVersionを本番Activeにする。次を日常運用する。

1. Active Policy/Feature Schema VersionとArtifact/Config hashを確認する。
2. Decision/Outcomeの結合率、Task class別品質、Latency、GPU/RAM、Retry/Fallback/Override、安全Gateを監視する。
3. 設定変更も既存Policyを上書きせず新Versionとして登録し、固定DatasetでReplayする。
4. Promotion前にBaseline比較、Safety violation 0件、Approval、Rollback先を確認する。
5. 劣化時は旧承認済みVersionへRollbackし、影響Run/期間/原因を記録する。

Post-MVPの学習済みPolicyは、承認済み/Redaction済みDataset、Offline replay、Shadow実行、Task class別Gate、Human approvalをすべて通過してからPromotionする。Shadow Decisionは本番処理を変更しない。学習/自動最適化はHard Filter、Tool Permission、Data locality、Approval Policyを変更できない。

## 13. Database operations

### 13.1 Normal maintenance

- SQLite DB/WAL/SHM fileの存在、ACL、Size、空きDiskを確認する。
- Local Host single-writer queue、long-running transaction、busy/locked発生を確認する。
- WAL checkpoint状態、page count、freelist count、`quick_check`を確認する。
- Table/Index/Vector Index sizeと正本Hash整合性を監視する。
- Migration historyとApplication buildを整合させる。
- Application DBへの外部Tool直接接続を禁止する。

### 13.2 Migration

1. ApplicationをMaintenance modeへする。
2. Nonterminal RunをPause/Checkpointする。
3. Backupを作成・検証する。
4. 対象Versionと空き容量を確認する。
5. Local Hostを停止し、Application Migration serviceだけでMigrationを適用する。
6. Schema validationとRead/write smoke testを行う。
7. Worker/Hostを再起動する。
8. Health、Queue、代表Runを確認する。
9. Maintenance modeを解除する。

失敗時に同じMigrationを無条件反復しない。Error code、DB状態、Migrationの冪等性を確認する。

### 13.3 Vector index rebuild

- Embedding ProfileごとにDimensionとIndexを確認する。
- 新Embedding Modelは新Profileとして作成する。
- Backfill完了前は新ProfileをActiveにしない。
- Recall/Latency Evaluation後にRole/RAG設定を切り替える。
- 旧Profile削除はActive Run/Evaluation参照を確認する。

## 14. Backup

### 14.1 Backup policy

| Type | Frequency | Retention |
|---|---|---|
| SQLite online snapshot | Daily | 7 daily + configurable weekly |
| Config/manifest | On change + daily | Same as DB |
| Artifact incremental | Daily | Data policy |
| Pre-update/pre-migration | Every change | Until update accepted |
| Model files | Optional | Re-download cost/licenseによる |

### 14.2 Backup procedure

1. Backup destinationの空き容量とAccessを確認する。
2. ApplicationからBackup jobを開始する。
3. DB snapshot/logical backupを取得する。
4. 同時点のArtifact manifestを固定する。
5. Manifest参照ArtifactをCopyする。
6. Config、Schema/Application Version manifestを保存する。
7. Checksumを生成する。
8. Backup setを別媒体へ複製する。
9. Verify jobを実行する。
10. 成功/失敗とCorrelation IDを記録する。

Secret本体を平文Backupへ含めない。Secret StoreのRecoveryは別手順で管理する。

### 14.3 Backup failure

- Source Dataを削除しない。
- Partial Backupを`valid`としてMarkしない。
- Disk、Permission、DB、Artifact hashを確認する。
- 同じDestinationで再試行する前に空き容量を確認する。
- 規定期間を超えた失敗はWarning/CriticalへEscalateする。

## 15. Restore

### 15.1 Preconditions

- Restore対象BackupのChecksumが有効。
- Application、SQLite/Data Provider、Schema、Vector Adapter Versionが対応。
- Restore先は空または退避済み。
- 現在DataのBackupがある。
- Model/Artifact Directoryの対象Pathを確認済み。

### 15.2 Restore procedure

1. Applicationを停止しMaintenance modeを設定する。
2. 現在DB/Artifactを新しいBackupとして退避する。
3. Backup manifestとChecksumを検証する。
4. SQLite Online Backup snapshotをTemporary locationへRestoreし、Application停止中にDB fileを原子的に切り替える。
5. `integrity_check`、Schema/Vector Adapter/Migration historyを検証する。
6. ArtifactをTemporary locationへRestoreしHashを検証する。
7. AtomicにArtifact locationを切り替える。
8. Model manifestとLocal filesをReconcileする。
9. Project Folderの存在と権限を検証する。
10. HostをSafe modeで起動する。
11. Read/write、RAG、Event、Representative RunをSmoke testする。
12. 問題がなければ通常Modeへ切り替える。

### 15.3 Restore acceptance

- Project/Chat/Run countがManifestと整合する。
- Latest Run/Event sequenceが整合する。
- Artifact hash mismatchがない。
- RAG Index/Profileが利用可能。
- Role Assignmentが存在するInstallationだけを参照する。
- Nonterminal Runが二重実行されない。
- Audit historyが必要期間存在する。

## 16. Application update and rollback

### 16.1 Update

1. Release signature/hash/noteを確認する。
2. Adapter/DB/Runtime互換性を確認する。
3. Nonterminal Runを完了またはPauseする。
4. Pre-update Backupを作成する。
5. MSIX Updateを適用する。
6. Migrationを適用する。
7. Health、Runtime、Representative Projectを確認する。
8. Evaluation smoke suiteを実行する。
9. Update acceptedを記録する。

### 16.2 Rollback

- Application binaryだけのRollbackはDB Schema互換性がある場合に限定する。
- 非互換Migration後はPre-update Backup Restoreを正式手段とする。
- Model/Runtime Updateは旧Installation/AdapterへAssignmentを戻す。
- Rollback後にQueue/Lease/External write reconciliationを行う。
- Rollback理由、Version、Data loss有無を記録する。

## 17. Incident response runbooks

### 17.1 Application does not start

1. Windows Event/Application logsを確認する。
2. MSIX package/signature状態を確認する。
3. Endpoint fileが古いProcessを指していないか確認する。
4. Safe mode起動を試す。
5. DB/Config/Storage Accessを個別確認する。
6. Diagnostics bundleを作成する。

古いEndpoint fileを削除する前に、記載Process IDとCurrent Hostが存在しないことを確認する。

### 17.2 Database unavailable

1. 新規Run受付を停止する。
2. Local Host single-writer processとDB file/ACLを確認する。
3. Disk、WAL/SHM、Schema compatibility、別ProcessによるFile lockを確認する。
4. Application LogでBusy/Full/I/O/Corrupt/Migration errorを確認する。
5. 一時的なLockなら原因Processを安全に停止し、上限付きで再試行する。
6. Corruption疑いなら現在Fileを上書きせず書き込みを停止し、`integrity_check`とRestore判断を行う。
7. 復旧後にWAL、Lease、Outbox、Vector IndexをReconcileする。
8. `in_progress` Idempotency recordは対応Aggregate/Event/Correlation IDを照合し、結果確定前に削除または再実行しない。

### 17.3 Model cannot load / OOM

1. Runtime MonitorでRAM/VRAMとLoad済みModelを確認する。
2. Idle ModelをUnloadする。
3. Context長とConcurrencyを下げる。
4. GPU offload設定を調整する。
5. 小さいQuantization/Modelを選択する。
6. Capability Probeを再実行する。
7. 連続Crash時はCircuit breakerを開いたままにする。

強制Loadを繰り返してOSを不安定化させない。

### 17.4 Model runtime unavailable

1. Runtime ProcessとLoopback Endpointを確認する。
2. 非Loopback設定なら接続を修正する。
3. API Version/Adapter compatibilityを確認する。
4. Runtimeを一度だけ正常再起動する。
5. 連続失敗時はDegraded modeとし、別Installed Runtime/Adapterを選択する。

OpenAI互換Adapterの診断では、Base URLがIP literalの`127.0.0.1`または`::1`で、userinfo/query/fragmentがなく、Proxy/Redirectを使っていないことを最初に確認する。`MODEL_ENDPOINT_REDIRECT_REJECTED`や非Loopback拒否をDNS名やProxy許可で回避しない。`MODEL_TIMEOUT`/`MODEL_RUNTIME_UNAVAILABLE`はWorker側の承認済みRetry policyへ戻し、Adapter内で独自RetryやCloud fallbackを追加しない。`MODEL_INVALID_OUTPUT`ではRaw responseを通常Logへ出さず、Runtime/API version、Model IDのHash、安全なCorrelation ID、Frame/回答Sizeだけで切り分ける。Mock transport合格は実Runtime互換性、品質、性能の証拠にしない。

#### 17.4.1 Operator-run Runtime compatibility check

初回候補は`llama.cpp llama-server`とする。[公式server README](https://github.com/ggml-org/llama.cpp/blob/master/tools/server/README.md)がLoopback既定、`GET /v1/models`、Streaming `POST /v1/chat/completions`を記載しており、現在のAdapter境界と一致するためである。ただし、候補選定だけではSupported Runtimeに昇格しない。正確なRuntime build、起動引数、Model file/hash、OS/CPU/GPUを固定した実測とHuman/architecture承認が必要である。

1. Operatorが承認済みの`llama-server` BuildとModelを別途Installする。初回候補の手動検証後、Application所有起動はSupervisorが`127.0.0.1`、Current-user保護`--api-key-file`、到達不能`.invalid` CORS Origin、限定Method/Header、CORS credentials/Web UI/MCP proxy無効を強制する。ApplicationはRuntime/ModelのInstallまたはDownloadを暗黙実行しない。
2. Runtime自身のModel一覧で実際のModel IDを確認する。Secret、Token、Prompt、個人Dataを引数に使わない。
3. Repository rootからCLIをBuildし、終了Codeを保持するビルド済みDLLを直接実行する。

   ```powershell
   dotnet build .\AIOrchestrationWindowsApp\src\AiOrchestration.Runtime.Compatibility\AiOrchestration.Runtime.Compatibility.csproj -c Release
   dotnet .\AIOrchestrationWindowsApp\src\AiOrchestration.Runtime.Compatibility\bin\Release\net10.0\AiOrchestration.Runtime.Compatibility.dll --endpoint http://127.0.0.1:8080/v1/ --model <model-id> --api-key-file <protected-key-file> --timeout-seconds 60
   ```

4. Process終了Code 0かつJSONの`schema_version=runtime-compatibility-v1`、`status=pass`、`health=healthy`、`public_character_count > 0`を確認する。`usage`と`runtime_version`はRuntimeが安全な値を返さない場合`null`でよい。
5. EvidenceにはRuntimeの正確なBuild/commit、Model source/revision/file hash/quantization、起動引数からSecretを除いた値、Hardware/OS、CLI commit、JSON report、開始/終了時刻を保存する。Model ID原文と生成本文はReportに含めず、必要な場合もアクセス制限された別Evidenceで扱う。
6. 終了Code`2`は引数/Endpoint設定、`3`はRuntime/Model unavailableまたはtimeout、`4`はAPI/Stream非互換、`130`は中断として扱う。失敗時にLAN/Cloud/DNS/Proxy/Redirectへ迂回しない。
7. このPassはText、Model既定Reasoning、基本StreamingだけのEvidenceである。品質/Latency/Memory、VLM、Structured Output、Reasoning overrideは別Suiteと承認が完了するまで`Not Run`または`unsupported`を維持する。

2026-08-28の初回実測では、Windows CPU x64 `llama.cpp b10620`と`Qwen2.5-0.5B-Instruct Q4_K_M`の組合せが基本Probe/StreamingをPassした。正確なArtifact Hash、環境、設定、Redaction済みReport、単発Timing、停止確認は[Runtime compatibility evidence](evidence/runtime-compatibility-b10620-qwen2-5-0-5b-2026-08-28.md)を正本とする。この結果だけでSupported Runtimeへ昇格させない。

同実測でRuntimeはCORS allow-allかつAPI keyなしをSecurity Riskとして警告し、検証ServerはRun直後に停止した。2026-08-28にHuman/architectureは、Process lifecycleごとの256-bit Key、Current-user保護Key file、Adapter Bearer認証、OriginなしBackend通信、到達不能`.invalid` CORS allowlist、Key/Log/Process ACL、Rotation、所有Process停止を承認した。認証済み自動・実Runtime TestがPassするまで常駐Support/Worker wiringへ昇格しない。

認証またはLifecycle障害の切り分けでは、Key値を表示せず、Key fileの存在/Current-user ACL/Size、Runtimeの正確なProcess ownership、Loopback listener、401/403の安全なCode、CORS Response header、停止後のProcess/listener/Key file不在だけを記録する。停止時は他Processを名前で一括終了せず、Supervisorが保持する正確なProcess handle/treeだけを対象にする。Crashで古いKey fileが残っても新規起動は再利用せず、新しいKeyを生成し、旧Processが不在であることを確認してから対象Fileだけを除去する。

#### 17.4.2 Explicit Worker generation and Verifier configuration

Task Worker生成、Planner生成、Critic生成、Judge生成はすべて既定OFFである。Operatorが承認済みRuntime/Model fileを用意した場合だけ、Worker Processへ次の.NET Configuration Key（Environment variableでは`:`を`__`へ置換）を明示する。

| Key | Required/default | Constraint |
|---|---|---|
| `OrchestrationWorker:Generation:Enabled` | `false` | `true`の場合にタスクの回答を生成する |
| `OrchestrationWorker:Generation:ModelId` | Enabled時必須 | 1..200文字、Control characterなし |
| `OrchestrationWorker:Generation:MaxOutputTokens` | `2048` | 1..8192 |
| `OrchestrationWorker:Generation:TimeoutSeconds` | `300` | 1..300。助言と回答生成の合計。明示した値を優先 |
| `OrchestrationWorker:Planner:Enabled` | `false` | `true`の場合だけ`planning` RunでPlannerを呼ぶ |
| `OrchestrationWorker:Planner:ModelId` | Enabled時必須 | 1..200文字、Control characterなし |
| `OrchestrationWorker:Planner:MaxOutputTokens` | `4096` | 1..8192 |
| `OrchestrationWorker:Planner:TimeoutSeconds` | `120` | 初回と最大1回の修復を含む1..300秒の総Deadline |
| `OrchestrationWorker:Critic:Enabled` | `false` | `true`の場合だけ`run.review.v1`を取得してCriticを呼ぶ |
| `OrchestrationWorker:Critic:ModelId` | Enabled時必須 | 1..200文字、Control characterなし |
| `OrchestrationWorker:Critic:MaxOutputTokens` | `2048` | 1..8192 |
| `OrchestrationWorker:Critic:TimeoutSeconds` | `120` | 初回と最大1回の修復を含む1..300秒の総Deadline |
| `OrchestrationWorker:Verifier:Enabled` | `false` | `true`の場合だけ決定論的Verifierが`run.verify.v1`を取得する。Model Runtime、Network、任意Commandは開始しない |
| `OrchestrationWorker:Runtime:ExecutablePath` | Enabled時必須 | 承認済み`llama-server`の絶対File path |
| `OrchestrationWorker:Judge:Enabled` | `false` | Judgeを有効化 |
| `OrchestrationWorker:Judge:ModelId` | Enabled時必須 | 1..200文字、Control characterなし |
| `OrchestrationWorker:<役割>:ModelPath` | 任意 | Planner、Generation、Critic、Judgeに指定できる検証済みローカルGGUFの絶対パス |
| `OrchestrationWorker:Runtime:ModelPath` | 個別パスのないIDに必須 | 共通の検証済みModelの絶対File path |
| `OrchestrationWorker:Runtime:CredentialDirectoryPath` | Current-user LOCALAPPDATA既定 | Current-user保護Key file directory |
| `OrchestrationWorker:Runtime:Port` | `18080` | 1024..65535、IPv4 loopback bindのみ |
| `OrchestrationWorker:Runtime:ContextSize` | `2048` | Supervisor検証範囲内 |
| `OrchestrationWorker:Runtime:Threads` | `4` | 出力処理、1～1024 |
| `OrchestrationWorker:Runtime:BatchThreads` | 利用可能な論理 CPU 数、最大8 | 入力処理、明示値は1～1024 |
| `OrchestrationWorker:Runtime:DisableBatchPolling` | `true` | `false` で入力処理の待機方法をランタイムの既定に戻す |
| `OrchestrationWorker:Runtime:StartupTimeoutSeconds` | `30` | 1..300 |
| `OrchestrationWorker:Runtime:ShutdownGraceSeconds` | `2` | 0..30 |

#### 「Runは失敗です」と表示されたとき（FR-AGT-031）

失敗箇所に、その担当が使用したモデルのファイル名も表示します（FR-AGT-032）。例えば「自作・校正　使用モデル　model.gguf」とあれば、校正担当がそのファイルで生成したときの失敗です。生成前に止まった場合や古い記録で候補を絞れない場合は「モデル名不明」、AIを使わず検証するVerifierは「モデル不使用」と表示します。

最初の応答を受け取る前に失敗した場合でも、失敗箇所にモデル名が表示されていれば、「モデル履歴」に「使用モデルの記録なし」は表示されません。

送信欄の上で、失敗した担当、理由とエラーコードを確認できます。以前の実行はチャットの「モデル履歴」を開き、失敗した日時の項目を確認します。例えば「自作・校正」で MODEL_TIMEOUT が出た場合は、処理が制限時間内に終わらなかったことを示します。依頼や担当への指示を短くするか、担当を減らして再送してください。MODEL_INVALID_OUTPUT は利用できる出力を得られなかったことを示します。更新前の実行などで担当を区別できない場合はその旨を表示します。

#### 実行後に使用モデルを確認する（FR-AGT-021）

会話を選び、チャット名の横の「モデル履歴」を開きます。実行日時と結果ごとに、各役割で応答のあったモデルを確認できます。同じ役割で同じモデルを複数回使った場合は1件にまとめます。既存の履歴はモデル設定を変更しても変わりません。更新前の実行や、読み込み失敗・通信断・キャンセルなどで記録できなかった処理にはモデル名が出ません。実行中の最新情報は履歴を開き直すと更新されます。初回起動前にDBをバックアップし、旧版に戻す際は移行前のバックアップを使ってください。

#### 発言下の統計と操作（FR-CHT-019）

回答の下に、回答を作ったWorkerの平均速度、出力トークン数、処理時間、停止理由が並びます。電球から計測範囲を確認できます。「—」は計測情報がない項目です。分岐やメッセージ削除の後も、残った回答には元の統計が表示されます。回答の本文を編集すると元の統計は引き継がれません。旧版の複製で元の回答を特定できない場合は「—」のままです。移行022の前に既存の手順でDBをバックアップし、Local Hostを更新してください。

発言下のアイコンは左から「ここから分岐」「本文をコピー」「編集」「削除」です。分岐はその発言までを別のチャットで開き、履歴の選択も新しいチャットに移ります。編集または再生成が受け付けられると編集パネルが閉じ、新しい分岐で処理が始まります。削除は確認した1件だけを現在の会話から外し、元の記録は残します。実行中は完了を待ってから会話を変更してください。旧Hostに接続している場合はDesktopとLocal Hostの両方を更新してください。

「ここから再生成」は、質問の行でも回答の行でも、その質問を残して新しい回答を作ります。質問を編集した後は編集後の文面を使います。直前に質問がない回答では実行できません。質問を入力して新たに送信してください。更新前の回答は自動で書き換わりません。

#### チャットの本文をコピーする（FR-CHT-018）

デスクトップアプリで、自分の発言またはAIの回答のうち、コピーしたい部分をドラッグして選択し、`Ctrl+C` を押します。履歴から開いたチャットでも同じ操作ができます。

#### チャット中の担当AIを確認する（FR-AGT-020）

チャット上部のProfileの下に、担当する役割と生成中のモデルのファイル名が表示されます。「モデル準備中」は切替や読み込みの段階です。「モデル未確認」は待機中や通信途絶などで現在のモデルを確認できない状態です。Verifierはプログラムによる検証です。短い処理は更新の間に終わることがあります。実行終了後はWorker全体の「利用中モデル」に戻ります。表示には更新版のDesktop・Host・Workerを使用してください。

#### チャットで次回のAI設定を確認する（FR-AGT-026、FR-AGT-027）

チャットを選ぶと、タイトルの下に「次回のAI」として共通設定か個別設定か、使用する役割とモデル、省略する役割が表示されます。既定の場合も「モデル名（既定）」の形で、役割別の起動設定または選択中の共通モデルが表示されます。「既定（モデル名未確認）」の場合はHost・Workerが更新版で起動しているか確認してください。接続やモデル変更の反映には数秒かかります。Verifierはモデルを使わずに検証します。長い一覧はスクロールできます。ほかの画面で変更した場合や取得に失敗した場合は右側の更新ボタンで読み直せます。処理中の担当は実行表示、過去の実績は「モデル履歴」で確認してください。

#### 自作エージェントを追加する（FR-AGT-030）

1. 全体で使う場合は共通のAI設定を開きます。今のチャットだけで使う場合はチャットのAI設定を開き、共通設定の継承を外します。
2. 「自作エージェント」の「追加」を押し、名前と指示を入力します。例えば「校正担当」に「文章の曖昧な箇所を指摘してください」、「読者代表」に「初心者が迷う点を挙げてください」と設定し、両方にチェックを入れて保存します。最大4件です。指示はローカルの設定履歴に残るため、秘密情報は入力しないでください。
3. 「次回のAI」で確認します。「編集」で利用する担当やモデルを変更できます。単一モデルは自作担当にも適用されます。名前・指示の変更や削除はAI設定から行います。
4. 送信すると、各担当が順番に助言し、Workerがまとめて回答します。助言の原文は表示しません。実行中の表示とモデル履歴で実際の担当とモデルを確認できます。

Gemmaなどで内部推論が生成枠を使い切る問題を抑えるため、更新版Workerは自作担当の助言とその後の回答に出力枠を確保します。複数の担当で助言用の枠を分けるため、担当ごとに一つの観点を指定すると効果的です。更新前に失敗した依頼は自動で再実行されません。更新後に改めて送信してください。

担当を増やすと処理時間と入力が増え、期限やコンテキスト上限に達する場合があります。その場合は担当数や依頼の長さを減らしてください。移行020の適用前に既存のバックアップ手順に従い、Desktop・Host・Workerは揃えて更新してください。未対応Workerは自作担当を含む実行を取得できません。

#### 「次回のAI」で役割とモデルを変更する（FR-AGT-029）

チャットを選んで「次回のAI」の右にある「編集」を押します。計画（Planner）、批評（Critic）、最終判定（Judge）のチェックを外すと、その処理を省略できます。「役割別モデル」をオンにすると役割ごとに、オフにすると有効なAIで使うモデルを一つ選べます。回答生成（Worker）と検証（Verifier）は必須です。

「保存」後に送る依頼から、このチャットだけに反映されます。共通設定を継承中でも、その値をもとに個別設定が作られます。共通設定に戻す場合は「AI設定」で「共通設定を使う」をオンにして保存してください。「キャンセル」、チャット切替、「再読み込み」で未保存の変更は破棄されます。競合したときは再読み込みしてから選び直してください。

#### AI設定で既定のモデルを確認する（FR-AGT-028）

チャットの「AI設定」とサイドバーの「役割別モデル」では、「既定の設定」の下に次回使用する予定のファイル名が表示されます。「役割別モデルを使用」がオフでも、既定のモデルが役割ごとに異なる場合は、使用する役割とモデル名をまとめて確認できます。「モデル名未確認」と出た場合はHostとWorkerの接続を確認してください。表示されたモデル名は、既定のまま保存しても固定されません。

#### チャット別にAIを選ぶ（FR-AGT-024）

チャットを開き、見出しの「AI設定」で「共通設定を使う」をオフにする。利用する役割をチェックし、役割ごとに指定するときは「役割別モデルを使用」をオンにし、1つのモデルを使うときはオフにして選ぶ。「保存」後、そのチャットの次の依頼から適用される。個別の設定を解除するには「共通設定を使う」をオンにして保存する。左側の「役割別モデル」は継承中の全チャットの共通設定を変更する。更新前にDBをバックアップし、Desktop・Host・Workerを同じ版に更新する。

#### 使用するAIの役割を選ぶ（FR-AGT-023）

更新前にDBをバックアップし、Desktop・Host・Workerを同じ更新版にします。「役割別モデル」で計画（Planner）・批評（Critic）・最終判定（Judge）のチェックを外すと、そのAI処理を省略します。「保存」後の新しい依頼に反映されます。回答生成（Worker）とプログラム検証（Verifier）は常に実行経路に残ります。役割別モデルの一括スイッチをオフにしても、役割のチェックは変更できます。

Plannerを外すと依頼を分割せずに回答します。Criticを外すと批評を行いません。Judgeを外すと検証後のAIによる採否判定を省略します。検証対象外の通常の文章も公開されます。矛盾や検証エラーでは公開しません。実行後は「モデル履歴」で省略設定と実際の使用モデルを確認できます。

#### 画面で役割別モデルを設定する（FR-AGT-019）

1. Desktop、同梱Host、Workerを同じ更新版で起動する。既存DBの更新前にバックアップを取る。
2. サイドバーの「モデル検索」で必要なGGUF本体を保存する。「役割別モデル」を開き、「役割別モデルを使用」をオンにして、計画・回答生成・批評・最終判定の各欄でモデルを選ぶ。同じモデルを複数の役割に指定できる。
3. 「保存」を押す。共通設定を継承中のチャットで、次の依頼から有効になる。実際の読込はその役割の実行時に行う。「利用中モデル」は現在ロード中のモデルを示す。指定しても停止中のWorkerや無効な役割は起動しない。
4. 「既定の設定」はWorkerの起動設定または従来の共通選択を使用する。「すべて既定に戻す」の後に保存すると全指定を解除できる。保存せず閉じると変更を破棄する。

有効なすべてのAIで同じモデルを使うには「役割別モデルを使用」をオフにし、「使用するモデル」で保存済みのモデルを選んで保存します（FR-AGT-025）。「既定の設定」を選ぶと従来の起動設定または共通モデルに戻ります。役割のチェックはそのまま有効です。選択内容は残るので、再びオンにして保存すると同じ割り当てを使えます。処理中の依頼と履歴は変わりません。初期値はオンです。

保存の競合時は再読込して選び直す。ファイル消失時は再導入するか別のモデルへ変更する。指定済みの依頼が進まない場合は更新版Workerの起動を確認する。Verifierはモデルを使わない。

#### 役割別モデルの設定例（FR-AGT-018）

既存のRuntime設定（ExecutablePath、Port等）に次の例を組み合わせる。ファイルは事前に用意し、実際のパスに置き換える。起動プロファイルの環境変数はJSONより優先されるため、同じキーを変更するか `dotnet run --no-launch-profile` を使う。

```json
{
  "OrchestrationWorker": {
    "Planner":    { "Enabled": true, "ModelId": "plan", "ModelPath": "D:\\Models\\plan.gguf" },
    "Generation": { "Enabled": true, "ModelId": "write", "ModelPath": "D:\\Models\\write.gguf" },
    "Critic":     { "Enabled": true, "ModelId": "review", "ModelPath": "D:\\Models\\review.gguf" },
    "Verifier":   { "Enabled": true },
    "Judge":      { "Enabled": true, "ModelId": "review" }
  }
}
```

同じIDの役割はファイルを共有する。この例ではJudgeもreview.ggufを使う。別のIDには別のファイルを指定する。個別パスのないIDにはRuntimeの共通パスが適用される。有効な役割に個別パスを1つでも指定すると固定割当となり、保存済みの一括選択は読み書きせず、画面からの一括切替は使えない。元に戻すには個別パスを削除し、全役割のIDを統一し、共通パスを指定してWorkerを再起動する。

最初のモデルの認証済みProbeが成功してからWorker Queueを開始する。以降は必要時に旧モデルを解放してから次を読み込む。切替に時間がかかる場合は起動と生成の両方の期限、空きメモリ、ファイルを確認する。切替失敗時は代替モデルを使わない。VerifierだけのEnabledではSupervisorを起動せず、Model/Network/Command設定を要求しない。設定不正、Process開始失敗、Probe timeoutではworkを取得せずWorkerを終了Code 1で停止し、Key値・Prompt・出力・Pathを標準Errorへ出さない。Critic=falseのWorkerは`run.review.v1`、Verifier=falseのWorkerは`run.verify.v1`を取得しない。それぞれだけを有効化した専用Processは対応workだけを取得できる。

### 17.5 Run stuck

1. Run/Task state、Lease、last event、deadlineを確認する。
2. Model/Tool Callが実行中か確認する。
3. External writeの結果不明状態を確認する。
4. `accepted`のまま有効Leaseがない場合は、Queue backlog、`available_at`、attempt上限、Worker認証/接続を確認する。
5. Lease expiredなら同じwork itemを別Workerが再取得できることと、既存`routing` Event/Outboxが重複しないことを確認してRecovery policyを適用する。
6. `planning`で停止している場合はPlanner Enabled/Runtime health/Lease、`planner-context-v1`、最大1回の修復、Plan validation拒否を区別し、Plan行やTask行を手動作成しない。`PLANNER_INVALID_OUTPUT`, `PLANNER_RUNTIME_FAILED`, `PLANNER_REASONING_MODE_UNSUPPORTED`で失敗済みならPrompt/出力本文ではなく安全なCodeとRun Eventで切り分ける。
7. `executing`でTask attemptがない場合はPlan commit後Response断または後続未実装境界を確認し、同じCanonical Plan hashだけがReplayされ、Plan/Task/Event/Outbox件数が増えないことを確認する。
8. running Task Attemptがある場合はRun work LeaseとAttempt Lease/Ownerを照合する。両方が失効していれば同じAttempt ID/numberを再取得し、新しいAttemptや重複Eventを作らないことを確認する。
9. failed Attempt後にTaskが`ready`なら`attempt_count < max_attempts`、Taskが`failed`なら上限到達であることを確認する。成功TaskのDependentは全Dependency成功後だけ`ready`になる。
10. Terminal応答断では同じ`task-result-v1`または`task-generation-result-v1` Canonical hashと現在/直前Task versionだけを再送し、Task/Attempt/Event/Outbox/Dependency解放件数が増えないことを確認する。生成結果本文やPromptを通常Logへ出さず、公開出力Hash、Template Version、安全なModel ID/Hash、Usageだけで照合する。
11. `PLAN_CAPABILITY_UNAVAILABLE`または`PLAN_SAFETY_POLICY_UNAVAILABLE`をTaskの低権限化やRisk書換えで回避せず、対応Registry/Approval実装またはHuman判断へ送る。
12. Owner不一致/失効後のLease更新を手動で上書きせず、`WORK_LEASE_LOST`を正常なOwnership喪失として扱う。
13. Safeな場合のみRetryする。
14. 非冪等Toolの二重実行可能性があればHuman reviewへ送る。
15. Model生成中はRun work LeaseとAttempt Leaseが同じ期限へ更新されることを確認する。生成成功・失敗・Cancellation・例外後に孤立したLease更新が残らず、`WORK_LEASE_LOST`またはRun取消後に旧WorkerがTerminal commitしていないことを確認する。Plannerの初回・修復User Messageは各32768文字以下であり、上限超過の依頼はRuntimeを呼ばず安全なPlanner失敗になることを確認する。
16. Task取得がnullで全Task成功なら、DAG終端Taskが1件で、その最新成功Attemptが公開生成結果を持つことを確認する。複数終端や本文なしを手動選択・DB更新で回避しない。
17. Outcome commit後は、成功時にexecute work=`completed`、Run=`criticizing`、Candidate参照1件、review work 1件、`answer.candidate.created.v1`から`run.phase.changed.v1`の順になっていることを確認する。失敗時はRun/work=`failed`、残Task取消、Candidate/review workなしを確認する。
18. Outcome応答断は`app_run_task_outcomes`の同じCanonical hash/保存ResponseだけをReplayし、Candidate、Review work、Event、Outbox件数が増えないことを確認する。
19. `criticizing`で停止している場合はCritic Enabled/Runtime health、`run.review.v1`のstate/Lease/attempt、Candidate source/hash、Run version、Context合計上限、最大1回の修復を確認し、Candidate本文やraw出力、Finding instructionを通常Logへ出さない。`CRITIC_CONTEXT_TOO_LARGE`, `CRITIC_INVALID_OUTPUT`, `CRITIC_RUNTIME_FAILED`で失敗済みなら安全なCodeとRun Eventだけで切り分ける。
20. Critic Contextは有効Review Lease所有者だけが取得し、元Request/Candidate/Task要件がEvent/Outbox/SSEへ混入していないことを確認する。
21. Critic commit後は`critic.review.recorded.v1`がPhase/Failure Eventより先であることを確認する。Acceptedは`verifying`とverify work、修正要求はrevision count増加と`revising`/revision work、重大Safety拒否または予算枯渇はRun failedかつ次workなしでなければならない。
22. Critic応答断または同時再送は`app_critic_reviews.review_hash/response_json`だけからReplayし、Review row、次work、Event、Outbox、revision countを増やさない。取消/Lease喪失後に手動DB更新でCommitを通さない。
23. `MODEL_RUNTIME_NOT_CONFIGURED`ではModelを自動Download/Installせず、明示設定済みSupervisor/Model IDを確認する。`MODEL_REASONING_MODE_UNSUPPORTED`は`model_default`へ黙って変更しない。
24. `task-generation-result-v1`成功時は公開出力が1..32768文字、`worker-task-text-v1`、非負Usage、Hash一致であることを確認し、本文をEvent/Outbox/SSE/診断Bundleへ複製しない。
25. `verifying`で停止している場合はVerifier Enabled、`run.verify.v1`のstate/Lease/attempt、Candidate/source accepted Review/hash、Run versionを確認し、Candidate/Claim/Observed本文を通常Logへ出さない。
26. Verifier commit後はBatch、Claim、Verificationが各1件、verify work=`completed`、Run=`judging`、judge work 1件、`verification.completed.v1`からPhase Eventの順であることを確認する。未対応候補は`not_run`のままとし、手動DB更新や別Tool実行で`verified`へ変えない。
27. Verifier応答断または同時再送は`app_verification_batches.verification_hash/response_json`からReplayし、Batch、Claim、Verification、Judge work、Event、Outboxを増やさない。取消/Lease喪失後にCommitを通さない。

### 17.5 Outbox delivery does not progress

1. `processed_at is null and failed_at is null`のDue Message、最古`available_at`、`attempt_count`、安全な`last_error`を確認する。
2. Local HostのOutbox dispatcherが1つだけ稼働し、SQLite Busy/Full/I/O/Corrupt errorで停止していないことを確認する。
3. 一時失敗は1秒、5秒の上限付きBackoff後に最大3回まで進み、成功時だけ`processed_at`が設定されることを確認する。
4. `failed_at`が設定されたMessageは自動再試行せず、原因、Aggregate/Event正本、同じMessage IDの重複影響を確認する。
5. 通知後Commit前のCrashは同じMessage IDを再配送し得るため、Consumerの冪等性を確認してから明示的にReconcileする。
6. Process内ChannelはWake-upだけであるため、欠落やcoalescingをDurable Event欠落と判定せず、SQLite正本を照合する。

### 17.6 Tool permission denied

1. User、Project、Agent、Tool、Approvalの各Policyを確認する。
2. Path/EndpointがScope内か確認する。
3. Approval期限/Scopeを確認する。
4. 必要以上にPolicyを緩和せず、Task固有Grantを検討する。
5. DenialがPrompt injection由来か確認する。

### 17.7 Checksum mismatch

1. ModelをLoad対象から除外する。
2. FileをQuarantineする。
3. Expected/actual checksum、Source、Redirect、Revisionを記録する。
4. Catalog/Provider情報を再取得する。
5. TrustできるSourceから再Downloadする。
6. 同一Sourceで再発する場合はProviderを無効化して調査する。

### 17.8 Disk full

1. 新規Model Download、Ingestion、Artifact生成を停止する。
2. Model/Artifact/Log/DBの使用量を分類する。
3. Retention対象をPreviewする。
4. User確認後にTerminal download partial、期限切れLog/Artifactを削除する。
5. DB/Model fileを手動で直接削除しない。
6. 空き容量確保後にDB integrityとRun状態を確認する。

### 17.9 Hugging Face access/download failure

1. Canonical Repository ID、Requested Revision、Resolved Commitを確認する。
2. Gated/Privateの場合はWeb上のAccess承認とToken参照の有効性を確認する。
3. Proxy、HTTPS、許可Redirect Host、Rate limitを確認する。
4. 401/403、License未同意、Checksum mismatchを自動Retryしない。
5. Token/署名URLをLogへ出さず、Correlation IDとRedacted Error codeで調査する。

### 17.10 Image or VLM failure

1. Media type、Magic、Bytes、Dimensions、Frame、Validation error codeを確認する。
2. Model Installationの`image_input` Probeと上限を確認する。
3. 同じ安全なTest imageでAdapter/Runtimeを切り分ける。
4. Decoder crash/timeoutは該当入力をQuarantineし、連続失敗時は画像受付Circuitを開く。
5. 画像を外部Serviceへ送信して回避しない。

### 17.11 Routing policy degradation

1. Active/Shadow Policy、Feature Schema、Deployment時刻、影響Task classを確認する。
2. Hard Filter/Safety violation、Fallback、Outcome欠損、Data driftを確認する。
3. Active Policyを直近の承認済みVersionへRollbackする。
4. 影響期間のDecision/Outcomeを保持し、Offline replayで再現する。
5. 学習DatasetやMetric定義に問題がある場合はPromotionを停止し、仕様/評価責任者へEscalateする。
6. `ROUTING_POLICY_UNAVAILABLE`ではGlobal active Deploymentが0件または複数でないか、Policy/Feature Schemaのstatus/type/versionがBuilt-in Adapterと一致するか確認し、Runを手動で先へ進めない。
7. Built-in v1で`missing_features_conservative_complex`が増加した場合は安全側Fallbackとして扱い、0へ書き換えず、Feature Extractor未実装/失敗の原因を調査する。
8. Decision commit後の応答断では同じwork item/Worker/Run/直前versionで再送し、Decision/Candidate/Event/Outbox件数が増えないことを確認する。
9. Lease喪失、Run取消、Policy不整合、候補なしではDecisionが部分作成されていないことを確認する。Model/Toolを手動起動して回避しない。

### 17.12 Auto-start failure or unwanted startup

1. Application SettingsとWindowsのStartup Apps状態を比較する。
2. `disabled_by_user/policy/unavailable`を無理に上書きしない。
3. 自動起動時にModel Load/Download/Runが発生していないかAudit/Logで確認する。
4. 問題時はApplication SettingsからDisableし、次回ログインで停止を確認する。

## 18. Security maintenance

- Secret/tokenを定期Rotationする。
- Local API/DB/Model RuntimeのBind addressを検査する。
- MCP command/endpoint allowlistをReviewする。
- Tool Grantと永続Approvalを棚卸しする。
- Model Source/License/Checksumを保持する。
- Hugging Face TokenをSecret StoreでRotationし、許可Redirect/Proxy/DomainをReviewする。
- 画像Decoder/Codec、Magic/MIME/Dimensions上限をSecurity Regressionで検証する。
- Provider内部ReasoningがLog/API/DB/CLIに出ないことを検査する。
- Routing Training DatasetのConsent、Redaction、Provenance、Feature Schema、Promotion approvalを監査する。
- Dependency/Runtime/Driver vulnerability情報を確認する。
- Prompt injection test corpusをRegression実行する。
- Support bundleを外部送信する前にUserが内容を確認する。

## 19. Capacity planning

容量は次で見積もる。

```text
required_disk =
  application_and_runtime
  + installed_model_files
  + model_download_temporary_space
  + database_and_indexes
  + rag_source_and_embeddings
  + artifacts
  + logs
  + local_backup_working_space
  + safety_margin
```

Model Download中はFinal sizeに加えてTemporary/verification spaceが必要になる。Install開始前に推定値を再計算する。

RAM/VRAM計画:

- Model weight/quantization
- Context/KV cache
- Concurrency
- GPU offload ratio
- Desktop/Host/DB/OS reserve
- Safety margin

Applicationは推定値と実測Peakを分けて保存する。

## 20. Decommission and uninstall

### 20.1 Before uninstall

1. 必要Project/Chat/EvaluationをExport/Backupする。
2. Nonterminal RunとExternal writeを完了/Cancelする。
3. Model/Artifact/Backup Directoryの扱いを選択する。
4. Secret/tokenをRevokeする。
5. MCP/External integrationを停止する。

### 20.2 Application uninstall

- MSIXをWindows標準手順でUninstallする。
- User DataとModel fileを自動削除しない。
- Uninstall後に残存Data一覧と削除手順を提示する。
- SQLite DB/WAL/SHMはUser Dataとして保持し、明示的なData deletion承認なしに削除しない。

### 20.3 Data destruction

Physical deletionは対象Project、DB、Artifact、Model、Backupを個別に列挙し、明示承認後に実施する。広いRootや未解決Pathを再帰削除対象にしない。削除結果とRecovery可否を記録する。

## 21. Operational acceptance checklist

- Clean Windows environmentへMSIXをInstallできる
- First-run checkが不足Componentを明確に表示する
- Local Host/ModelがLoopbackだけでListenし、SQLiteはNetwork listenerを持たない
- Offlineで基本Runが完了する
- Model Download/Install/Probe/Removeが安全に行える
- Hugging Face検索/Repository URLから不変Commitを解決し、Gated/License/Checksum/Redirectを安全に扱える
- JPEG/PNG/WebPを検証してVLMへ入力し、不正/過大/非対応画像を推論前に拒否できる
- Reasoning modeのON/OFF/Model defaultが機能し、内部Reasoningが外部へ露出しない
- Chat Folder、System Prompt、Split View、編集Branch、途中再生成の履歴が保持される
- Chat画面でLocal Hostに接続し、左の履歴をフォルダーと会話名で検索して開く。新規Chatとフォルダー管理も左側から操作する。実行Profileを上部で選んで送信し、実行の詳細はRun Inspectorを開いて確認する。
- CLI ChatのStreaming/Cancel/画像と、Redaction済みLog表示/追跡が機能する
- OSログイン時自動起動をEnable/Disableでき、自動起動だけでModel/Network/Runを開始しない
- Routing Policy Version、Decision/Outcome、Replay、Promotion/Rollbackが追跡できる
- 学習済みPolicyはPost-MVPのOffline/Shadow/Safety/Human Gateなしに本番化されない
- OOMでOSを不安定化させず代替Actionを表示する
- Daily Backupが成功し、Restore testを完了する
- Application Update/DB Migration/Rollback手順が検証済み
- Support bundleにSecretが含まれない
- Safe modeで破損/非互換状態を診断できる
- MSIX Uninstall後のUser Data扱いが明示される

## 22. Related documents

- [Requirements specification](requirements-specification.md)
- [Basic design](basic-design.md)
- [Detailed design](detailed-design.md)
- [Database design](database-design.md)
- [API and external integration](api-and-external-integration-specification.md)

全役割を使用する実モデル Chat の起動プロファイルでは Verifier と Judge を有効にする。`verifying` と `judging` の後に `completed` と assistant 本文を確認する。失敗・取消では本文を公開しない。

標準 3B の形式エラー調査では役割、finish reason、判定コードを区別する。採用は Host の採点・安全・検証ゲートに従う。開いた Chat に assistant 本文が表示され、Host に同じ Run の回答が1件あることを確認する。

### モデル検索と公開GGUFの保存

Desktopを起動して自動接続を待ち、サイドバーで「モデル検索」を開く。検索、並び替え、GGUF・メモリ目安の絞り込み、詳細のREADMEとライセンスの確認ができる。配布版を選び、利用条件を確認してダウンロードする。保存先は `%LOCALAPPDATA%\AiOrchestration\models` 配下で、成功時に具体的な場所を表示する。取得中はキャンセル可能。通信失敗は検索0件と区別して表示する。限定公開モデルにはアクセス権が必要。端末のメモリ目安はモデル実行の保証ではない。

チャット上部とモデル検索の「利用中モデル」で、WorkerがロードしたGGUFとモデルIDを確認できる。未確認が続く場合、Host・Orchestrator Worker・Desktopが同じ更新版かを確認する。配信先を制限するネットワークでは Hugging Face の [公式配信先一覧](https://huggingface.co/docs/hub/models-downloading) のHTTPSダウンロード経路を確認する。


### 保存済みモデルとチャット管理（AO-LIBRARY-CHAT-009）

「モデル検索」の「ダウンロード済みモデル」でモデルを選び「このモデルを利用」を押す。起動設定のモデルにも戻せる。切り替え結果と上部の利用中モデルを確認する。会話履歴で対象の行を右クリックするか、タイトル右側の「…」を押す。「タイトルを変更」で新しい名前を保存するか、「チャットを削除」で対象名を確認して「削除」を押す。「フォルダーへ移動」を選び、移動先を選択して「移動」を押す。フォルダーから外すには「未分類」を選ぶ。改名と削除は開いている会話の「会話設定」からも操作できる。削除は履歴から取り除き、実行の記録は保持する。

ファイル名などでmmprojと識別されるGGUFは画像用の補助ファイルです。保存済み一覧で補助ファイルと表示される場合は、同じ配布元の本体GGUFを検索して保存し、本体を選択してください。

### チャットフォルダーの整理

「新しいチャット」で未分類の会話を始める。プロジェクト機能の削除後も以前の会話とフォルダーは同じ一覧から開ける。検索には会話名かフォルダー名を使う。旧データで移動先が制限される場合は、対象の会話を選んで「新しいフォルダー」を使う。旧Hostで作成できない場合はHostを更新して再接続する。

左の会話履歴でフォルダーを展開し、直下に表示されるチャット名を選んで開く。未分類のチャットは履歴の最上位に表示される。フォルダーの操作からチャットやサブフォルダーを作成する。「複数選択」で履歴の会話を選び、移動先フォルダーへドラッグするか「選択を移動」で場所を選ぶ。フォルダー自体の親もドラッグまたは移動先の選択で変更できる。所属先は検索結果の会話名の下で確認できる。検索中に「新しいフォルダー」や上部の「…」の「選択した場所に作成」を使うときは、作成先にしたい場所の会話を1件選ぶ。ほかの画面で整理した内容は「履歴を更新」で反映できる。

フォルダー名またはチャット名をつかみ、移動先の行に枠が出たら離す。折りたたんだフォルダーの上で少し待つと中が開く。移動先が画面外なら一覧の上端か下端にポインターを寄せる。最上位に戻すには、ドラッグ中に一覧上部に出る「最上位に移動」へドロップする。Esc で中止できる。

### チャット履歴の幅を変える

履歴と会話を並べて表示し、履歴の右端にポインターを合わせて左右にドラッグする。キーボードでは Tab で「チャット履歴の幅」に移動し、← / → で調整する。ウィンドウが狭く履歴が会話に重なる場合は、ウィンドウを広げると調整できる。履歴を開き直しても指定した幅を保ち、アプリを再起動すると初期幅に戻る。

## ローカル RAG（ao-rag-036）

チャットを開き「ナレッジ」でローカルモデルを選択する。ファイルまたはフォルダーを追加し、チェックした資料を「検索テスト」で確認して AUTO または STRICT を選ぶ。更新は同じ相対名で再登録し、不要な資料は「登録解除」で除外する。元ファイルは変化しない。過去の回答と引用は残る。Degraded は「索引を再構築」、上限超過は資料を絞って再試行する。モデル切替時は対象を新プロファイルで再登録する。詳細は [ADR-006](adr/adr-006-local-rag.md)。

### モデルの準備と確認

1. Debug ではビルド時にリポジトリ内の `llama-b10715-bin-win-cpu-x64/llama-server.exe` があれば同梱 Host がその場所を参照する。配布環境では Host を起動する環境の `Rag__ExecutablePath` に信頼できるローカル llama-server.exe の絶対パスを設定して Host を再起動する。未指定時は Host 自身の `OrchestrationWorker__Runtime__ExecutablePath` も参照する。
2. 「モデル検索」から利用条件を確認して埋め込み用 GGUF を保存する。ナレッジの一覧にある GGUF は候補であり、対応確認済みとは限らない。BGE-M3 は比較候補。開発用の Qwen2.5 0.5B は接続試験に限って使う。取得済みのモデルと登録資料はローカルで処理する。
3. 「新しいチャット」→「ナレッジ」から登録する。選択したフォルダーの中身を事前に確認し、秘密情報のある場所は登録しない。自動監視は行わない。登録名が同じ資料は更新されるので、別資料は異なる名前にする。失敗や取消後は「一覧を更新」で確定済みの資料を確認する。再起動後は OFF に戻る。
4. 検索テストでは「バックアップ」などを入力し、内容と行番号を確認する。STRICT では原文の抜粋が必要で、要約や出典番号のない出力は根拠不足になる。原文一致は内容の正しさや質問への適合を保証しない。AUTO の参考資料表示では原文も確認する。通常のチャットと同じく回答生成には Worker が必要。

## PDF・Office 文書の登録（ao-rag-documents-037）

「ナレッジ」の「ファイル追加」「フォルダー追加」で .pdf、.docx、.xlsx、.pptx を登録できます。文書は各16 MiB、従来のテキストは各1 MiB、選択全体は16 MiB・256件までです。検索テストでページ、段落、シートと行、スライドを確認してください。登録したのは選択時点のコピーです。同じ相対名で再登録すると更新されます。

暗号化された文書は権限を確認して保護のないコピーを用意してください。旧形式 .doc、.xls、.ppt やマクロ有効形式は標準の .docx、.xlsx、.pptx に変換してください。Excel は保存済みの値を使います。日付や通貨などは書式適用前の値になることがあり、計算結果が保存されていない数式は省略します。非表示のシート・行、非表示のスライド、発表者ノート、コメント、画像内の文字は対象外です。複雑な段組の PDF は抽出順を確認してください。フォルダー取込で失敗した資料は理由を確認し、そのファイルを再登録してください。

## 画像 PDF の文字認識（ao-rag-ocr-038）

「ナレッジ」で PDF を追加すると、文字を直接取り出せない画像ページに自動で OCR を実行します。日本語の認識を優先し、日本語がなければ Windows に導入済みの別の認識言語を使います。利用できない場合や日本語の認識が不正確な場合は、Windows の言語設定で日本語の光学式文字認識（OCR）を追加して再試行してください。処理中は中止できます。

「検索テスト」で「ページ 2（OCR）」などの表示と原文を照合してください。傾き、低解像度、縦書き、手書き、表組みでは誤読や読み落としがあります。STRICT の一致判定も認識済みの文字列が基準です。文字層のあるページ内の画像は追加認識しません。以前に登録した混在 PDF を認識し直す場合は同じ内容の再登録では版が変わらないため、別名で追加して結果を確認してください。

## 画像ファイルの文字認識（ao-rag-images-039）

「ナレッジ」から「ファイル追加」または「フォルダー追加」で JPEG（.jpg、.jpeg）、PNG、静止 WebP を選び、「検索テスト」で画像名と「画像（OCR）」の本文を確認します。OCR のみでは写真の説明や図の解釈は行いません。フォルダーに含まれる画像も登録されるため、選択前に内容を確認してください。

画像は各 16 MiB、縦横それぞれ 8,192 ピクセル以内、総画素数 33,554,432 以内です。合計 16 MiB・256 件、抽出本文は各 1 MiB までです。アニメーションは対象外です。WebP を読めない環境では静止 PNG または JPEG に変換してください。誤読がある場合は向き、明るさ、解像度、日本語の Windows OCR を確認してください。

## 写真・図の AI 解析（ao-rag-vision-040）

「モデル検索」で本体と対応する mmproj を含む「画像解析用」の配布版を選び、容量・ライセンスを確認して保存します。候補例は ggml-org/SmolVLM-500M-Instruct-GGUF の Q8_0 です。表示は動作保証を意味しません。説明の言語はモデルに依存します。SmolVLM では英語の説明になるため、検索テストでは英語のキーワードも試してください。Host は既存の Rag__ExecutablePath の llama-server.exe を使用します。暗黙のダウンロードや外部 AI への切替はありません。

「ナレッジ」で埋め込みモデルと「画像の登録方法」を選び、写真や図をファイルまたはフォルダーで追加します。初期値は OCR のみです。AI 解析を指定すると、文字のない写真も登録でき、検索テストに「画像（AI解析・未確認）」と表示されます。同じ相対名で再登録すれば旧画像も更新できます。OCR のみで再登録すると説明が外れるため、登録方法を確認してください。AI の説明は AUTO の参考情報です。STRICT は説明を使いません。図の矢印・数値・色などは原画像と照合してください。エラー時はモデルの組、画像対応、空き RAM を確認してください。

## 文書内の写真・図の AI 解析（ao-rag-document-vision-041）

「ナレッジ」で「画像の登録方法」を「OCR ＋ AI解析」に切り替えて PDF・Word・Excel・PowerPoint を追加します。既存の文書は同じ相対名で再登録してください。「検索テスト」で「画像（AI解析・未確認）」と元のページ・段落・シート・スライドを確認できます。会話で説明を使う場合は AUTO を選びます。STRICT は本文と OCR のみ参照します。初期値の「OCR のみ」では従来どおり本文と画像 PDF の文字を登録します。

PDF の画像領域と画像のないページに描かれた図、Office 本文の埋め込み JPEG・PNG・静止 WebP が対象です。外部リンク、Office の編集可能なグラフ・SmartArt・図形だけで作った図やヘッダー等は対象外です。必要な図は PNG にして本文に挿入してください。1 文書 64 配置までです。処理中は中止できます。AI は配置や数値を誤ることがあるため元資料と照合してください。

## 資料を参照した回答が遅い場合（042）

Worker の回答生成は既定300秒。環境変数に120秒などの明示設定が残っている場合はその値が使われる。変更は Worker の再起動で反映する。Planner、Critic、画像解析や埋め込みの期限は別に管理する。

STRICT で用語を一つ指定すると、長い検索候補からその前後を抜粋して回答に使う。引用の表示と照合は区間全文を基準とする。同じ語が何度も登場して必要な説明が抜粋の外にあるときは、引用符を外して具体的に質問する。速度は同じ端末、資料、質問、参照方法、モデル、担当設定で、入力トークン数と処理時間、回答と出典の一致を併せて比較する。

## 一文を引用するとき（043）
STRICT で一つの用語をかぎ括弧で囲み「一文を引用してください」と指定すると、短い候補が一つに絞れる場合に処理量を減らす。改行や複数の説明がある場合などは従来の抜粋に戻る。前後の文脈が必要な場合は、一文に限定せずに質問する。反映には Worker を再起動する。モデルが候補を支持しない場合や判定形式が不正な場合は、根拠不足と表示する。

## 回答の引用符（044）
更新版 Host で新たに生成した STRICT の回答には、用語を囲む原文のかぎ括弧が残る。過去の回答は書き換えない。同じ資料で再度質問すれば、再登録せずに新しい表示を確認できる。

## 一文引用の入力処理（045）
更新版 Worker では、STRICT の一文引用で校正などの担当と回答担当が同じモデルを使う場合、共通の入力を処理する時間を短縮できる。再起動直後、モデルの切替時や端末の負荷によって時間は変動する。追加の設定や資料の再登録は不要。助言付きの一文引用は判定結果も短縮する。確認時は再起動後の初回と連続実行を区別する。

## 入力処理と一文引用の高速化（046）
Worker の入力処理は既定で CPU のポーリングを無効にする。出力処理とスレッド数は変更しない。使用中の llama-server が --poll-batch に対応しない場合や端末との相性で遅くなる場合は OrchestrationWorker__Runtime__DisableBatchPolling=false を指定して Worker を再起動する。助言付き一文引用の校正では、担当の確認点を短い語句に絞る。

## 共通入力の再計算の削減（047）
同じモデルで助言と回答を続けて生成するとき、共通の質問の処理を短縮できる。資料の再登録は不要。Worker はコンテキストが4096以下、同時処理が1件で、起動時の空きメモリがモデル容量の1.25倍に2 GiBを加えた量以上の場合に、テキスト生成で --swa-full を指定する。空き容量が不明または不足する場合は従来のキャッシュ設定を使う。モデルや負荷によっては追加のメモリが必要になる。未対応の llama-server を使う場合やメモリ消費を抑える場合は OrchestrationWorker__Runtime__EnableFullSwaCache=false を指定して Worker を再起動する。

## 日本語検索と文の区切り（048）
モデル検索で Qwen/Qwen3-Embedding-0.6B-GGUF のライセンスと必要な容量を確認し、Q8_0 を選んで保存する。ナレッジで「日本語対応・検索専用」のモデルを選び、ファイルを追加して参照する資料にチェックを入れ、会話に適用する。回答担当のモデルを変える必要はない。
既存資料と比較するには別名で登録する。同じ名前でモデルを変えて登録すると資料は更新される。従来の資料は自動変換しない。同内容・同モデル・同じ画像設定の再送や「索引を再構築」だけでは区切りは変わらない。元の資料に戻すには元のモデルと保存してある旧資料を選ぶ。

## 検索候補の再評価（049）
新規検索では、関連語が同じ文にある区間と、かぎ括弧などで指定した語句が一致する区間を優先する。資料の再登録やモデルの追加は不要。ナレッジの「検索テスト」で候補の順序を確認できる。順位の変化で新しい回答の出典番号が変わることがある。過去の回答や出典はそのまま残る。

## 一文引用の生成短縮（050）
助言担当が有効で、一文をそのまま引用する候補が一つのときに判定を短縮する。Worker の更新だけで適用でき、資料の再登録やモデル変更は不要。比較時は同じ資料、質問、担当、モデルを使い、初回と再質問の所要時間、引用文、出典、検索順位を確認する。

## 担当交代後の入力計算の再利用（051）
同じモデルで助言と回答を繰り返す場合、2回目以降の入力処理が短くなることがある。管理下のテキスト生成全体が対象。047 の条件に加え、さらに256 MiBの空きがあるときに複数の入力を扱う設定を使う。起動引数が未対応の場合や以前の方式に戻す場合は `OrchestrationWorker__Runtime__EnableMultiPromptCache=false` で Worker を再起動する。プロセス終了でキャッシュは失われる。比較時は初回と再質問を分けて測定する。

## 初回の一文引用に向けた待機時の準備（052）
初回の一文引用を短縮するため、Worker が起動後に最初の待機に入った場合、固定指示を一度だけローカルで処理する。最長10秒の間CPUを使用する場合がある。`OrchestrationWorker__Generation__EnableQuoteWarmup=false` で無効にして Worker を再起動できる。起動直後に処理が入る場合、モデル変更、空きメモリ不足、キャッシュ消失時は効果が得られないことがある。測定時は事前処理の有無と起動後最初の質問の生成時間を区別する。

## 初回生成時の入力処理の並列化（053）
テキスト生成の入力処理には既定で論理 CPU を最大8個使う。CPU 負荷が高い場合や以前の設定に戻す場合は `OrchestrationWorker__Runtime__BatchThreads=4` を指定し Worker を再起動する。性能は端末と他の処理の負荷に依存する。設定の比較には同じ資料、担当、モデルを使い、Worker の再起動後に待機時の準備を終えてから最初の質問を送る。

## 一文引用の固定入力の順序（054）
初回の比較は 053 と同じ手順で行う。固定の受入条件の計算を質問前に移すため、総入力トークン数と実際に新たに計算した数を区別する。起動直後に仕事がある場合や条件が異なる場合は、再利用できる範囲が小さくなる。再索引や設定変更は不要。
生成対応 Worker の空取得後の待機を1秒から250ミリ秒に短縮する。待機時のローカル API への問い合わせは最大でおおむね毎秒4回に増える。以前の間隔に戻すには `OrchestrationWorker__Generation__FastQueuePolling=false` を指定し Worker を再起動する。障害時の待機は変わらない。
有効な自作担当が1人のとき、初回の一文引用で同じモデルが読み直す情報を減らす。設定変更や再登録は不要。比較時には担当数、起動後の準備、CPU 負荷と実際に計算した入力数を記録する。
自作担当のモデル履歴の送信と次の生成は並行できる。送信が遅い場合は処理中の履歴表示が遅れることがある。設定変更や資料の再登録は不要。初回と再質問では引用全文・出典に加えて両担当の使用モデルも確認する。

## 一文引用の担当ラベルの短縮（057）
Worker の更新だけで有効になり、再索引や設定の変更は不要。固定入力の準備を終えた後、起動後最初の質問と再質問について生成時間と Run 全体を分けて測る。端末の負荷やモデルによって効果は異なる。

## 大容量の資料登録と検索（058）
ナレッジで容量を選び、ファイルまたはフォルダーを追加する。上限は [ADR-006](adr/adr-006-local-rag.md) を参照。登録中は閉じてチャットを続けられる。同じ会話でナレッジを開いて進捗を確認し、完了後に資料を選んで適用する。残り時間は現在の処理段階の概算。中断や終了後は同じ名前・同じ埋め込みモデルで再選択する。読み取り・OCR・図の解析は再実行し、保存済みの埋め込みを再利用する。未確定の区間は再計算する。容量不足時は他のアプリを閉じるか分割する。更新に先立ち SQLite オンラインバックアップを取得し、旧版へ戻す際は移行前のバックアップを使う。

## 定義文の検索と一文引用（061）

Host と Worker の両方を更新する。資料の再登録は不要。定義を尋ねる一文引用では、同じ用語を含む点検記録が上位にあっても定義文を一つに絞れる場合がある。比較の際は検索順位と実際の回答、引用元、入力・出力トークン数、生成時間、完了時間を分けて確認する。

## ローカルモデル作成（063）

更新前にSQLite Online Backupで退避し、学習ジョブを停止する。復旧時はDB、学習ディレクトリ、登録済みモデルを同じ世代で復元し、ハッシュと履歴を照合する。ダウングレードは旧バックアップから復元する。
詳細と受入条件は[モデル作成仕様](fine-tuning.md)に従う。

## Web検索の利用と確認（FR-WEB-001）

1. API キーやアカウントの登録は不要。インターネットに接続して利用する。以前に登録した検索用の資格情報は読み取らず、変更も削除もしない。
2. 「役割別モデル」の共通設定で「Web検索」を保存する。個別には「AI設定」で「共通設定を使う」を外して保存する。「次回のAI」の編集からも変更できる。入力欄のチェックは一時変更で、設定再読込時に戻る。
3. オンのときは今回の質問を DuckDuckGo に送り、アクセス制限や本人確認を検出した場合だけ同じ質問を Firecrawl に自動送信する。検索結果のサイトにも直接接続する。個人情報や機密情報を入力しない。再生成時は再検索する。アプリの回数制限や課金はない。[Firecrawl のIPごとの無料枠](https://docs.firecrawl.dev/rate-limits) が上限に達した場合に限り、同じ質問を [Exa の無料検索](https://exa.ai/docs/reference/exa-mcp) に自動送信する。Web検索した回答の見出しに、実際に結果を取得した検索先を「Web検索（DuckDuckGo）」などと表示する。切替時は参照先欄にも切替先を表示する。Exa も制限された場合は時間をおくか、Web検索をオフにして送信する。JavaScript が必要なページやリンク切れなどで本文が得られない場合は質問を変える。登録資料限定モードではオフにする。
4. T-WEB-04 では無害な時事質問で出典の本文・更新日を直接照合する。オフ時の無通信、設定再読込、キーボード、読み上げ、ハイコントラスト、200% 表示、接続断からの復帰を確認する。
5. 回答末尾の「Web検索の参照先」で下線のある URL をクリックするか、Tab で選んで Enter を押すと既定ブラウザで開く。移動後はブラウザの設定が適用される。開けない場合は既定ブラウザの設定を確認し、再度選択する。T-WEB-05 では複数の出典と過去の回答を使い、リンク先、コピー、読み上げ、拡大表示を確認する。
6. T-WEB-06 では Desktop・Host に加え、常駐中の AiOrchestration.Orchestrator.Worker の実行元も確認する。Web 非対応の旧版が残ると、参照先は表示されても本文を回答に使えない。実行中の処理がないことを確認し、同じモデル設定で Web 対応 Worker を1つだけ起動する。既存の回答は自動で書き換えない。Web検索を有効にして再生成し、本文の数値・時点と引用番号を参照先と照合する。

## Host 起動時のログ復元（AO-HOST-LOG-STARTUP-065）

通常の起動では過去ログの削除や移動は不要。保持枠に満たない場合や破損行が続く場合は、先頭まで読むことがある。T-LOG-03 では履歴の多い環境で起動から接続までを計測し、`localai logs --since 1h --follow` で再起動前後の記録と追従を確認する。

初回のログ照会には直近の履歴を復元する時間が加わる。Host の起動時間は、プロセス開始から接続先公開までと、最初の正常応答までを分けて計測する。PC の負荷によって変動するため、同一条件の複数回で比較する。通常運用中の優先度や他のアプリの設定は変えない。

T-LOG-07 の計測は Desktop から開始する。Host の停止中と稼働中を区別し、ウィンドウ表示・接続・操作可能になるまでの時間を記録する。Host を先に起動して正常応答を待つ従来の直列計測と区別する。

Debug 版の起動計測時だけ AO_STARTUP_TIMING=1 を指定して標準出力を取得する。desktop_connected_ms は Desktop プロセス開始から履歴反映・初回接続コマンド完了までのミリ秒数。初回接続に失敗した場合は出力しない。接続先公開、TCP 接続、ウィンドウの応答とは別に集計する。

初回は未起動の発行先から Desktop のみを起動し、既存データを使う。前の Host を停止してから測定し、Host 起動まで、Host 起動から接続先公開まで、TCP 接続とウィンドウ応答まで、履歴反映までを分けて記録する。初回と同じ発行先での再起動を混ぜない。OS の再起動直後の測定とは区別する。

起動直後の正常応答が時間切れの場合は自動で一度再確認する。再確認にも失敗した場合は「接続」で再試行する。TCP 接続が成立しても履歴が取得できず接続失敗となった回は成功に数えない。

ローカル発行後、AIOrchestrationWindowsApp で PowerShell 7 から `./New-LocalDesktop.ps1 -PublishedDirectory ./artifacts/FirstLaunch -DestinationName FastDesktop` を実行し、`artifacts/FastDesktop/AiOrchestration.Desktop.exe` を起動する。配布元には信頼できる未変更の自己完結型発行物を使う。更新時には別名の新規フォルダーを使い、共有した DLL をその場で書き換えない。コピーに失敗した場合は不完全な出力を使わない。通常の発行方法と MSIX は引き続き利用できる。

ローカルの高速起動版では AiOrchestration.Start.exe を開く。Desktop を直接開く方法も引き続き使用できる。起動計測はランチャーの開始を含める。未使用の配布先を毎回用意し、両プロセスを停止した状態で連続3回以上測る。ウィンドウ応答と接続、履歴を含む接続完了、負荷、失敗を記録し、最長時間も確認する。

ランチャーから起動した標準設定の非表示 Host はコンソール出力や設定ファイルの変更監視を使わない。保護ログは従来どおり利用できる。起動時に読み取る設定を変更したときは Host を再起動する。

Debug の起動調査では AO_STARTUP_TIMING=1 と毎回新しい AO_HOST_TIMING_ID（ハイフンなし32桁の GUID）を起動プロセスだけに設定する。公開後の `%TEMP%/ao-host-start-<GUID>.txt` に工程名と経過ミリ秒だけを新規出力する。Host の生成からプログラム開始までの時間も分けて確認する。runtime はプロセス生成から計測開始までの時間、その他の値は計測開始からの経過時間を示す。たとえばログ復元は logsEnd と logsStart の差、経路確定は routes と mapped の差で求める。並行区間を二重に加算しない。高負荷時も試行を除外しない。
