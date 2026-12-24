# ADR-003: Provider-independent local model runtime adapter

- Status: Accepted
- Date: 2026-08-27
- Decision owner: Human and architecture
- Scope: MVP local inference boundary

## Context

The product requires local-only inference without fixing Domain or Application code to a model family or a desktop runtime product. The concrete built-in Runtime, GPU backend, and model packaging strategy remain environment-dependent.

## Decision

Application code targets a provider-independent `ILocalModelRuntime` port. The first infrastructure adapter uses an OpenAI-compatible HTTP shape over IPv4 or IPv6 loopback and treats the external local Runtime as a separately installed and configured dependency. The application does not bundle or silently install a model Runtime in this decision.

Every configured and redirected endpoint is validated as loopback before use. Cloud, LAN, DNS-based, proxy-routed, and automatic fallback endpoints are rejected. Runtime-specific request fields, streaming frames, usage, errors, structured-output support, image support, and Reasoning control are normalized inside the adapter.

The minimum future adapter contract covers health/capability negotiation, bounded chat generation, streaming public answer deltas, cancellation, deadlines, structured output, normalized usage, and safe error mapping. Provider-private Reasoning/Thinking is discarded at the adapter boundary and is never returned through public contracts, persistence, logs, or training data.

Model identity includes installation/revision/format/quantization plus Runtime/API version. A configured endpoint is not an eligible model until installation state, local capability probe, data classification, resource budget, and health checks pass. The Router never downloads or loads a model implicitly.

The first compatibility candidate is `llama.cpp llama-server` because its official server documentation exposes the loopback OpenAI-compatible model-list and streaming chat-completions routes used by this adapter. This records a target for evidence collection, not a support claim. An exact Runtime build and model must pass the operator-run compatibility harness and receive Human/architecture approval before Worker wiring or a supported-version declaration. The harness does not install, download, start, load, or configure the Runtime/model and emits only a bounded redacted report.

On 2026-08-28, pinned Windows CPU x64 `llama.cpp b10620` with Qwen2.5 0.5B Instruct Q4_K_M passed the basic model-list and public Text streaming harness. The [evidence record](../evidence/runtime-compatibility-b10620-qwen2-5-0-5b-2026-08-28.md) preserves artifact hashes, environment, sanitized arguments, the redacted report, and shutdown verification. This is basic compatibility evidence, not a general support, quality, performance, VLM, structured-output, Reasoning, concurrency, or lifecycle approval.

The same run exposed a material security boundary: the Runtime defaults to permissive CORS with no API key. The one-time unauthenticated validation process was stopped immediately after evidence collection.

On 2026-08-28, Human and architecture approved `ADR-003-RUNTIME-AUTH`. Every application-owned Runtime process receives a new cryptographically random 256-bit API key for that process lifecycle. The key is stored as one Base64url line in a uniquely named file under a current-user-only protected Runtime directory; the key value is never placed in a URL, command-line argument, public event, error, log, or diagnostics record. The Adapter reads only a protected bounded key file and sends `Authorization: Bearer` for Probe and Generation. A new process launch rotates the key, and normal shutdown deletes the exact lifecycle-owned key file after the owned process has exited.

The application starts `llama-server` only with explicit argument-list entries, an IPv4 loopback bind, API-key-file authentication, disabled Web UI and MCP proxy, no CORS credentials, a narrow method/header list, and an unreachable `.invalid` origin allowlist so browser origins receive no usable CORS grant. Backend requests send no `Origin`; CORS remains defense in depth and never replaces Bearer authentication. The owning Host or supervisor retains the exact child-process handle, drains but does not persist raw Runtime output, performs bounded shutdown, terminates the owned process tree if graceful exit is unavailable, and then removes its own key file. A process-start failure, failed health probe, cancellation, or partial startup must follow the same cleanup path. Worker generation wiring remains gated on automated authorization/lifecycle tests and a real authenticated compatibility rerun.

The first Worker generation consumer is limited to an explicitly enabled application-owned Supervisor, one explicitly configured Runtime Model ID, Text streaming, `model_default`, no JSON Schema, and bounded output/deadline settings. It never installs, downloads, selects a fallback model, or changes Runtime-specific Reasoning controls. Task/Prompt bodies and public output are excluded from Adapter logs; the Worker commits only the bounded public result or a normalized safe error through the authenticated Local Host workflow port.

The first Planner consumer reuses that authenticated application-owned Runtime and remains prompt-constrained because structured-output capability is not yet approved for the adapter. It requests JSON-only `task-plan-v1`, applies strict local parsing and the existing Host DAG/policy validation, and permits at most one repair generation within one total deadline. Planner and Task generation may share the owned Runtime only when their explicitly configured Model IDs match. This is orchestration-contract support, not real-model structured-output quality approval.

The first Critic consumer follows the same prompt-constrained boundary: it reads lease-protected `critic-context-v1`, separates the request, candidate, and per-Task requirements into bounded messages, requests JSON-only `critic-result-v1`, applies the existing decision/finding validation, and permits at most one structural repair within one total deadline. Invalid output, oversized context, and normalized Runtime failure use a distinct durable generation-failure path and are never represented as a safety rejection. One Worker process may share the owned Runtime only when every enabled Planner, Task, and Critic Model ID matches; a dedicated Critic Worker process may use a different explicit model. This is orchestration-contract evidence, not real-model Critic quality approval.

For the application-owned llama.cpp runtime, the adapter validates the Critic's logical messages and size limits before serializing them. Some GGUF chat templates require alternating user and assistant turns. For initial and repair requests, consecutive Critic messages from the same user or assistant role are serialized as a single turn, with their complete texts in order separated by blank lines. System instructions retain their own role. The schema, deadline, validation and publication rules apply to both requests.

### Fixed role assignments (FR-AGT-018)

A Worker may now use different explicit model IDs for Planner, Generation, Critic and Judge in sequence. The matching-ID restriction above applies to reuse of a live session. Switching identities requires stopping the owned child, rotating credentials, and probing the replacement on the same loopback port. There is at most one live model per Worker. Explicit per-role files take precedence over saved interactive selections.

The Desktop switch (FR-AGT-022) retains inactive selections. When off, a single installed model (FR-AGT-025) can be applied to every enabled AI role in a Run. The default leaves the prior launch or shared model policy in effect. The Host expands the assignment without altering the shared runtime selection. Previously assigned Runs keep their original settings. An explicit Desktop assignment (FR-AGT-019) overrides the corresponding launch assignment for a Run. Only an installed library identity may be supplied. The Worker verifies the files locally and applies the same one-session and authentication rules. On return to an unassigned role, the launch or shared selection remains authoritative.

For FR-AGT-027 the Worker reports only the base file names of effective role defaults in the existing status channel. The launch assignments and successful shared selection remain authoritative across temporary Run-specific loads. Neither a live session nor historical usage identifies a default. No changes to selection persistence or runtime execution are required.

FR-AGT-024 resolves a chat override or the current shared settings in the Host at Run creation. The Worker consumes the frozen assignment through the existing lease contract. Chat overrides do not change the shared runtime selection.

FR-AGT-023 independently controls whether the Planner, Critic and Judge execute. A skipped agent never invokes the runtime. Worker generation and deterministic verification remain required. Selection is frozen for each Run independently of the model switch.

## Consequences

The managed llama.cpp adapter includes a per-request `reasoning_budget_tokens` limit for the Judge's structured generation. This reserves part of the existing total token budget for the score object on thinking models. The model retains its default reasoning mode. Private tokens are discarded at the adapter boundary.

Managed Planner and Critic requests bound private reasoning to reduce the wait for a validated chat reply. The Planner uses at most 32 reasoning tokens per generation and the Critic uses at most 64. Each limit is also capped at half the configured output limit, rounded down. These limits apply to the initial generation and its structural repair. Both attempts still share a deadline, and their public outputs must satisfy the full role schemas and Host validation.

- Domain and Application remain independent of a concrete Runtime SDK and model family.
- Users must install or select a supported local Runtime until a later ADR approves a bundled implementation.
- Loopback is necessary but not sufficient: application-owned Runtime processes require per-launch Bearer authentication, restrictive CORS, current-user ACLs, and lifecycle ownership.
- Mock adapters may verify orchestration contracts but are not real-model quality, compatibility, or performance evidence.
- Responses-style APIs, native Runtime APIs, WSL2 bridging, built-in Runtime packaging, and Runtime-specific Reasoning/VLM mappings require separate compatibility evidence or a later ADR.

### User-defined agents (FR-AGT-030)

Each enabled agent runs once per generation attempt on the same local adapter, sequentially before the answer. The worker default or the selected installation uses the existing session gate and deadline. Only bounded text advice is passed as untrusted data to the answer model. No new runtime, permissions or fallback are introduced.

On managed llama.cpp, private reasoning can exhaust the adviser's 256-token allowance before it returns any text. For each adviser request set `reasoning_budget_tokens` to the lesser of 32 and half its output allowance rounded down. Keep the advice free-form, preserve the overall deadline and reject empty output. The advisers share at most 256 tokens, with at most 128 per enabled adviser, so that extra calls leave time for the answer. When the writer receives advice, cap its private reasoning at 64 tokens or half its configured output allowance rounded down, whichever is smaller. Its overall output limit and the shared deadline do not change. Requests without advice retain their normal generation settings.

## Rejected alternatives

- Binding Domain code to one Runtime SDK: prevents replacement and complicates testing.
- Cloud fallback: violates the local-only requirement.
- Treating an arbitrary localhost service as trusted: loopback location does not prove capability, identity, or safe behavior.
- Passing the API key directly through `--api-key` or an environment variable: exposes the secret through process inspection, inherited environments, or diagnostics more readily than a protected lifecycle-owned file.
- Relying on CORS without authentication: non-browser local processes are not constrained by CORS.

## 写真・図の AI 解析（ao-rag-vision-040）

2026-12-16　RAG の画像登録に限り、管理下の llama.cpp の画像対応を検査する。保存済み GGUF 本体と対応する mmproj をハッシュ検証し、既存の認証・ループバック制限付きプロセスで使用する。CPU、同時 1 件、コンテキスト 4096、画像上限 1024 トークン、公開出力最大 384 トークン、温度 0、処理期限 180 秒。空き RAM は重み合計の 1.25 倍に 2 GiB を加えた量以上が必要。稼働確認後に /props の modalities.vision を検査する。非対応なら画像を送信しない。入力はメモリ上の正規化済み JPEG 1 枚と固定の説明依頼に限定し、公開本文だけを採用する。推論プロセスは短時間の連続処理で再利用し、遊休時、異常時、取消時、Host 終了時に解放する。外部 URL、ツール実行、外部サーバーへのフォールバックは認めない。

## 文書内の写真・図の AI 解析（ao-rag-document-vision-041）

2026-12-16　040 のローカル限定・画像能力の確認・メモリ制約を文書から切り出した各画像にも適用する。同時 1 件、処理期限は推論 1 回ごとに 180 秒。説明の再利用は同一の文書登録中に限定し、原本・外部リンク・ファイル名をモデルへ送らない。

## STRICT の短い一文引用（043）
[ADR-006](adr-006-local-rag.md) の一意な候補に限り、対象時は出力上限を助言48、判定32トークンとし、設定上限が小さければそちらを優先する。管理下の llama.cpp では両方の reasoning_budget_tokens を0とし、判定だけ temperature 0、supports 真偽値一つの固定 JSON スキーマを指定する。model_default、既存の構造化ロールは維持し、外部互換接続には専用パラメーターを追加しない。判定フラグはモデルに送信しない。

## 一文引用の入力処理（045）
043 の一文引用では助言の生成上限を48から24トークンに変更する。担当数から求める割当と設定上限を優先し、判定の上限は32のままとする。同じローカル推論先の標準のプロンプトキャッシュを活用する。キャッシュが無効でも各要求だけで完結させる。接続設定、保存先、外部互換接続の通信形式を変更しない。助言付き一文引用の判定スキーマは JSON の boolean とする。管理下の llama.cpp に限り、既に内部推論の予算が0であるこの助言・判定ではテンプレートの enable_thinking も false とする。助言は引き続き自由文とし、担当なしの判定では従来のオブジェクトを使う。

## 入力処理と一文引用の高速化（046）
OrchestrationWorker:Runtime:DisableBatchPolling の既定は true。管理下のテキスト生成 Worker の起動引数に --poll-batch 0 を追加する。false ならこの引数を省略して従来のランタイム設定を使う。出力側の --poll は指定しない。既存の Threads と BatchThreads の指定を保持し、埋め込み、画像解析と外部互換接続には適用しない。045 の助言上限24は16トークンに更新し、設定上限が小さければそちらを優先する。

## 共通入力の再計算の削減（047）
管理下の Worker では OrchestrationWorker:Runtime:EnableFullSwaCache を既定で true とする。テキスト生成の起動ごとに、設定が有効、単一スロット、コンテキスト長4096以下、利用可能な物理メモリがモデルファイルのバイト数とその4分の1（端数切り捨て）と2 GiBの合計以上のときだけ --swa-full を追加する。既存の起動可否判定に対し1 GiBの余裕を持たせる目安であり、消費上限の保証ではない。メモリ情報が不明な場合は引数を省略する。既存の起動制限、異常時の処理、スレッド数は変えない。埋め込み・画像解析・外部互換接続は対象外。

管理下の一文引用では、判定に加えて自由文の助言にも temperature 0 を指定する。助言上限16、判定上限32、推論予算、真偽値とオブジェクトの使い分けは従来どおり。

## 日本語検索と文の区切り（048）
公式 Qwen/Qwen3-Embedding-0.6B-GGUF を候補に追加する。保存には既存の明示的な版・ライセンス選択、固定コミットとハッシュの検証を適用する。導入済みの当該リポジトリだけを完全一致（大文字小文字を区別しない）で判別し、last pooling、1024次元、L2正規化を使う。文書は原文のまま、質問は [公式の検索形式](https://huggingface.co/Qwen/Qwen3-Embedding-0.6B) に合わせて `Instruct: Given a web search query, retrieve relevant passages that answer the query\nQuery: `（改行はLF）を前置する。既存の last プロファイルと文書のベクトル表現を維持する。別モデルへの切替時に指示を引き継がない。取得・読込・次元の失敗時に別のモデルへ自動切替しない。

## 一文引用の生成短縮（050）
管理下の llama.cpp で助言付き一文引用の最終判定だけ、JSON スキーマ指定に代えて固定の `grammar`（`root ::= "true" | "false"`）を指定する。可変データを文法に含めない。助言は自由文、助言なしの判定は従来の supports オブジェクトとする。外部互換接続には文法指定を追加しない。047 の温度、推論設定、上限、共通期限を維持する。失敗時には無制約で再試行しない。

## 担当交代後の入力計算の再利用（051）
Worker の `OrchestrationWorker:Runtime:EnableMultiPromptCache` は既定で有効。047 の `--swa-full` を使い、同じ空きメモリ計測値がその下限に256 MiBを加えた値以上の場合に限り、`--slot-prompt-similarity 1` と `--cache-ram 256` を一緒に指定する。b10715 のプロンプトキャッシュに入力の一致部分の再利用を任せる。256 MiB はキャッシュの設定値でプロセス全体の上限ではない。条件外や無効時は047の起動引数を保つ。埋め込み、画像解析、外部互換接続の設定は変えない。認証、同時実行数、モデルと生成要求は維持する。

## 初回の一文引用に向けた待機時の準備（052）
管理下のテキスト生成で051のキャッシュ設定が実際に適用され、生成が有効かつ読み込み済みモデルIDが生成用と一致する場合だけ、既定で事前処理を許可する。`OrchestrationWorker:Generation:EnableQuoteWarmup` で解除できる。認証済みの同一ランタイムを使い、最大出力1トークン、温度0、推論予算0、enable_thinking=false、期限10秒で一度だけ送る。応答は破棄し、役割実績や利用者の出力に含めない。新規モデル起動、外部接続、権限変更は行わない。

## 初回生成時の入力処理の並列化（053）
管理下のテキスト生成 Worker に限り、`OrchestrationWorker:Runtime:BatchThreads` が未指定なら `Environment.ProcessorCount` を1～8の範囲に収めて `--threads-batch` に渡す。開発用起動プロファイルでも固定値を指定しない。明示値は自動上限で丸めず、従来の1～1024の範囲で検証する。`Threads` の既定4、ポーリング、メモリ条件、同時実行数、認証と期限を維持する。埋め込みと画像解析の起動引数や外部互換接続には適用しない。

## 一文引用の固定入力の順序（054）
052 の待機時に使う既定の直接回答の種別と受入条件を、空の質問の前に並べる。実行時は実際の種別と条件を使い、完全に一致する先頭部分のみをランタイムが再利用できる。助言の形式は自由文のまま、上限、期限、キャンセル、キャッシュの条件と失敗時の扱いを維持する。
空取得時の待機短縮は Worker のキュー処理に限定する。モデルの CPU 待機設定、入力並列数、出力上限、担当切替の扱いは維持する。
担当名を含む先頭部分の再利用は実際の依頼中だけに限定する。待機時の固定入力には担当名を含めない。判定用の出典の表現を短縮しても、助言・資料の信頼境界、真偽値文法、終了理由、期限と失敗時の扱いは変えない。
自作担当から最初の応答を受けた時点で、実際のセッション情報を確定して履歴送信を開始する。送信の完了待ちは次の履歴送信またはリース処理の終了まで延期できる。生成の排他制御、入力、起動時の準備と出力検査は変えない。

## 一文引用の担当ラベルの短縮（057）
待機時の固定指示にも実行時と同じ `Tip:` と `Check:` を使う。事前処理に利用者の質問、担当設定や資料は含めない。起動引数、準備の条件、再利用範囲、生成上限、文法および検証条件は変えない。
