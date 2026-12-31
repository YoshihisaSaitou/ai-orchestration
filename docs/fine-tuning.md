# ローカルモデル作成（063）

既存の推論環境から独立した任意機能。PCの利用者本人がモデルとデータの利用権、機密情報の除去、ローカル保存を確認する。チャットを自動収集しない。別PCやクラウドへの接続、基盤モデルの自動取得、外部実行の代行は範囲外。

## 段階と受入試験

|要件・受入・試験の共通番号|入力と期待結果|
|---|---|
|FR-FT-01 / AC-FT-01 / T-FT-01|手入力、UTF-8 JSONL・CSV、現在のチャットの公開質問と回答、テキスト文書の段落から編集可能な例を作れる。採用する回答だけ残し、修正・評価後に一括承認する。未承認、不正形式、空欄、重複質問、評価との混在は拒否する。|
|FR-FT-02 / AC-FT-02 / T-FT-02|ベースと条件を指定してCPU・CUDA LoRAまたはCUDA QLoRAを実行。進捗・取消・重複要求・依存欠落・再起動を確認。外部ダウンロード、任意コマンド、未検証のモデルコードを許可しない。|
|FR-FT-03 / AC-FT-03 / T-FT-03|対応する重みに差分を統合し、GGUFへ変換、必要時に量子化。成功時のみハッシュ付き新規版を一覧に登録。改変検出、旧版維持、担当への手動割当を確認。|
|FR-FT-04 / AC-FT-04 / T-FT-04|独立した評価例の回答部分の平均損失を学習前後で表示。小さいほど予測しやすい。量子化後の品質やタスクの成功を保証しない。過去のモデルに戻すには従来の選択画面で再選択。|
|FR-FT-05 / AC-FT-05 / T-FT-05|成功した親のアダプターを引き継ぎ、利用者評価に基づく修正例で追加学習できる。ベースの内容が違う場合は失敗。承認ごとに即時または日次処理で一度だけ実行し、新規承認がない日は何もしない。|

人による確認はキーボード、読み上げ、ハイコントラスト、200%表示、日本語の操作性、同じ入力での回答品質。実機ではCPUとCUDA、OOM、変換・量子化、llama.cppでの読み込みと担当切替、クリーン環境での更新・復元をそれぞれ区別して記録する。

## 使用手順とデータ契約

1. Host側で環境変数 AO_TRAIN_PYTHON に専用仮想環境の python.exe、AO_TRAIN_CONVERTER に llama.cpp の convert_hf_to_gguf.py、量子化時は AO_TRAIN_QUANTIZER に llama-quantize.exe の信頼できるローカル絶対パスを設定し再起動する。Python 3.12、torch、transformers、peft、accelerate、safetensors、変換ツール指定の依存を準備する。QLoRAはCUDA版torchとbitsandbytesが必要。学習はPyTorchで回答部分を直接最適化する。
2. %LOCALAPPDATA%/AiOrchestration/training/bases/識別名 にチャットテンプレート、tokenizer、config.json と safetensors を含む展開済みのローカルHFモデルを置く。識別名は英数字で開始、以降は英数字、_、- の計64文字以内。リンクを使わず、処理中の変更を禁止。GGUF変換に対応する小型モデルで始める。
3. 「モデル作成」でデータを編集する。JSONLは各行に {"prompt":"質問","answer":"模範回答"}、CSVは先頭行 prompt,answer 。文書は空行で区切った各段落の先頭行を問い、残りを回答とした下書き。学習と評価を分けて入力する。保存した教師データはチャット削除では消えない。
4. 作成要求 TrainingRequestV1 は name、baseModel、license、method（cpu、cuda、qlora）、epochs（1～10）、quantization（F16またはQ4_K_M）、train（1～1000組）、evaluation（1～100組）、approved、daily、parentId（任意）。各質問・回答は各4096文字以内、1組は最大1024トークン。初期値はCPU、1周、F16、即時、新規。親指定時は同一ベース、同一利用条件の成功版のみ。学習率0.0002、LoRA rank 8。評価例は最適化に使わない。
5. 受付と履歴の TrainingJobV1 はID、作成時刻、実行予定、設定、親、データSHA-256、状態、進捗、前後の損失、登録IDまたは失敗理由を返す。履歴は新しい順に直近100件。ライブラリは利用者単位で共通。教師本文・パス・子プロセス出力は履歴APIとログに出さない。既存の認証、同じキーで同一要求の再送、異なる要求の409、検証エラー400を適用する。

## セットアップ例

Python 3.12 と信頼できる llama.cpp ソース一式（変換スクリプト、conversion、gguf-py を含む）、同版の量子化ツールを用意する。次は PowerShell での例。実際の配置に合わせてパスを変更する。ライブラリ取得はオンラインの準備作業で、アプリは行わない。

```powershell
$envDir = Join-Path $env:LOCALAPPDATA 'AiOrchestration\training\venv'
py -3.12 -m venv $envDir
$env:AO_TRAIN_PYTHON = Join-Path $envDir 'Scripts\python.exe'
$env:AO_TRAIN_CONVERTER = 'D:\llama.cpp\convert_hf_to_gguf.py'
$env:AO_TRAIN_QUANTIZER = 'D:\llama-bin\llama-quantize.exe'
& $env:AO_TRAIN_PYTHON -m pip install -r 'D:\llama.cpp\requirements\requirements-convert_hf_to_gguf.txt' peft accelerate safetensors
& $env:AO_TRAIN_PYTHON -E -s $env:AO_TRAIN_CONVERTER --help
```

この設定は同じシェルから起動したプロセスに適用される。既に起動しているHostには反映されない。日常利用ではユーザー環境変数に同じ3項目を指定する。CPU向け構成ではQLoRAを選ばない。モデル名はベース識別名と同じ文字規則。学習元とライセンスは利用者が照合する。

テキスト文書（.txt）の例を示す。ファイル取り込みは1ファイル4 MiB以下。質問と回答はテンプレートに合わせて整え、評価には別の質問を用意する。

```text
請求書の再発行はどこから依頼できますか。
管理画面の「請求履歴」で対象月を選び、「再発行」を押してください。

営業時間を教えてください。
平日の午前9時から午後5時までです。
```

学習の完了後は「モデル検索」のダウンロード済み一覧を更新し、local/作成名 を選択する。「この版から追加学習」は継続元だけを選ぶ。前回の例を再度使う場合は明示的に残す。今回使わない例は承認前に入力欄から削除する。

## CPU動作試験

上の環境変数を設定し、AIOrchestrationWindowsApp で以下を実行する。小型のランダム重みと架空の例を使い、一時DBで学習・変換・登録・再検証を行う。通常のテストでは環境変数がない場合にこの試験をスキップする。

```powershell
$env:AO_TEST_TRAIN_BASE = Join-Path $env:TEMP ("ao-tiny-" + [guid]::NewGuid())
& $env:AO_TRAIN_PYTHON -I tests/training/create_tiny_base.py $env:AO_TEST_TRAIN_BASE
dotnet test tests/AiOrchestration.Integration.Tests --filter "FullyQualifiedName~TrainingTests"
```

検証構成はPython 3.12.14、CPU torch 2.8.0、transformers 4.57.6、peft 0.18.1、accelerate 1.16.0、sentencepiece 0.2.3、llama.cpp b10715。変換元の推奨依存バージョンと異なる組み合わせを含む。この試験の合格は実用モデル・GPUの互換性や品質を保証しない。

## 遷移と復旧

HostだけがSQLiteとモデル登録を更新。ジョブごとの非公開領域 training/jobs/ID に承認時点の入力を固定し、再読込時にハッシュを検証。モデルとともに機密データとして保護・バックアップする。ディスクには元の重み、統合版、変換版、必要なら量子化版と作業余裕が必要。自動削除しない。

|遷移|条件と永続化|
|---|---|
|新規 → queued|検証済み入力を書き終えてから登録。日次は次のUTC 00時以降、Host稼働時に処理する。|
|queued → running|予定時刻、ID順に単一実行。短い条件付き更新で競合を防止。|
|queued / running → cancelled|確定前のみ。実行中のプロセスツリーを停止。再送や終了後の取消では既存状態を維持。|
|running → publishing → succeeded|評価と変換を終え、登録IDを確定してから同一ボリュームでディレクトリを一括公開。公開中の取消は不可。担当変更は手動。|
|running / publishing → failed|エラー・期限（24時間）・中断時は理由を記録。再起動時は公開済みで整合するものだけ成功に復旧。待機中は維持。失敗は条件を見直し新しい要求で再実行。|

公開前に異常終了した作業ファイルはモデル一覧に出さない。プロセス異常終了後は残存プロセスと空き容量を確認する。学習環境の不足は既存推論の障害にしない。
