# Runtime compatibility evidence: llama.cpp b10620 / Qwen2.5 0.5B

- Evidence date: 2026-08-28 (Asia/Tokyo)
- Scope: AO-CAPABILITY-EXPANSION-003, `IMP-CAP-RUNTIME-COMPAT-REAL-019`, `IMP-CAP-RUNTIME-AUTH-020`
- Result: Basic Text Probe/Streaming and authenticated managed lifecycle compatibility **Pass**
- Support status: Authenticated Supervisor boundary verified; Worker generation wiring remains a later slice

## Environment

| Item | Observed value |
|---|---|
| OS registry identity | Windows 10 Home, DisplayVersion 25H2, build 26200.9278 |
| CPU | 11th Gen Intel Core i7-1185G7 at 3.00 GHz, 8 logical processors |
| Physical memory | 31.8 GiB total, 14.5 GiB available before installation |
| Storage | 387.2 GiB free before installation |
| GPU selection | NVIDIA CLI not detected; Windows CPU x64 Runtime selected |

## Pinned artifacts

### Runtime

- Project: [ggml-org/llama.cpp](https://github.com/ggml-org/llama.cpp)
- Release tag: `b10620`
- Executable identity: `0.2.0-dev`, build `10620`, commit `81191affa`
- Compiler identity: Clang 20.1.8 for Windows x86_64
- Asset: `llama-b10620-bin-win-cpu-x64.zip`
- Size: 18,068,074 bytes
- SHA-256: `f47d037afaceb5f6569eb048dabd2b272fd80a9003edf6819afc9f68160eec25`
- Official provenance: [GitHub attestation](https://github.com/ggml-org/llama.cpp/attestations/42810281)
- Installed location: `%LOCALAPPDATA%\AIOrchestration\compatibility\runtimes\llama.cpp\b10620`
- License file: `LICENSE-llama.cpp`

### Model

- Repository: [Qwen/Qwen2.5-0.5B-Instruct-GGUF](https://huggingface.co/Qwen/Qwen2.5-0.5B-Instruct-GGUF)
- File: `qwen2.5-0.5b-instruct-q4_k_m.gguf`
- Quantization: `Q4_K_M`
- Size: 491,400,032 bytes
- SHA-256: `74a4da8c9fdbcd15bd1f6d01d621410d31c6fc00986f5eb687824e7b93d7a9db`
- License: Apache-2.0; the repository license file is stored beside the model
- Installed location: `%LOCALAPPDATA%\AIOrchestration\compatibility\models\Qwen2.5-0.5B-Instruct-GGUF`

Both downloaded artifact hashes matched the published values before extraction or execution.

## Runtime configuration

The one-time compatibility process used these non-secret settings:

```text
--alias qwen2.5-0.5b-instruct-q4_k_m
--host 127.0.0.1
--port 8080
--ctx-size 2048
--threads 4
--threads-batch 4
--parallel 1
--no-webui
--no-ui-mcp-proxy
```

The process loaded one model and listened only on `127.0.0.1:8080`. Web UI, MCP proxy, metrics, and mutable properties were not enabled.

## Compatibility report

The checked `AiOrchestration.Runtime.Compatibility` build invoked the production OpenAI-compatible Adapter with base URI `http://127.0.0.1:8080/v1/` and the configured model alias.

```json
{
  "schema_version": "runtime-compatibility-v1",
  "status": "pass",
  "endpoint": "http://127.0.0.1:8080/v1/",
  "model_id_sha256": "7d64365b5cd31b629ae43a6dfee95ba3be556f1c18f38e8c0fdbf46eaeff0d99",
  "health": "healthy",
  "api_version": "openai-chat-completions-v1",
  "runtime_version": "llama.cpp",
  "public_character_count": 146,
  "usage": {
    "input_tokens": 36,
    "output_tokens": 32,
    "total_tokens": 68
  },
  "finish_reason": "length",
  "error_code": null
}
```

- Process exit code: `0`
- Harness elapsed time: 1,744 ms
- Runtime-reported prompt evaluation: 147.29 ms / 36 tokens
- Runtime-reported generation evaluation: 505.15 ms / 32 tokens
- Runtime-reported total: 652.44 ms / 68 tokens
- Generated answer text was intentionally not recorded.
- `finish_reason=length` is expected for the Harness maximum of 32 output tokens and is not a truncation or transport failure.

These timing values are a single compatibility observation, not performance acceptance evidence.

## Authenticated managed lifecycle rerun

After Human/architecture approval of `ADR-003-RUNTIME-AUTH`, the production `LlamaCppRuntimeSession` launched the same pinned Runtime/model with a newly generated 256-bit lifecycle key and the following additional non-secret policy:

```text
--api-key-file <current-user-protected-unique-lifecycle-file>
--cors-origins https://ai-orchestration.invalid
--cors-methods GET,POST
--cors-headers Authorization,Content-Type,Accept
--no-cors-credentials
--no-webui
--no-ui-mcp-proxy
```

The explicit hardware-dependent integration test set only the three local artifact identity variables (`AIORCH_LLAMA_SERVER_PATH`, `AIORCH_LLAMA_MODEL_PATH`, and `AIORCH_LLAMA_MODEL_ID`). It did not expose the generated key value. The checked production path produced these observations:

- Current-user-only Runtime credential directory and unique key file: **Pass**
- Authenticated `GET /v1/models` Probe through the Adapter: **Pass**
- Authenticated streaming `POST /v1/chat/completions` with public delta and terminal event: **Pass**
- Unauthenticated `GET /v1/models`: **401 Unauthorized**
- Preflight from `https://attacker.example`: no matching `Access-Control-Allow-Origin`
- Key value absent from process arguments and request body: **Pass**
- Idempotent owned-process-tree shutdown and exact lifecycle key deletion: **Pass**
- Post-test `llama-server` process, listener, and lifecycle key file absence: **Pass**

The standard deterministic suite keeps this hardware-dependent case explicitly `Skipped`; it is enabled only for an approved real-Runtime evidence run. The same final source passed 129 deterministic automated tests with one hardware-dependent test reported separately as Skipped, while the explicitly enabled real-Runtime case passed once with no skipped tests.

## Findings and limitations

1. The initial Runtime warning about CORS allow-all and no API key is closed for the application-owned Supervisor boundary by per-launch Bearer authentication and restrictive CORS. Arbitrary operator-owned external Runtime configurations remain untrusted unless they satisfy the same contract.
2. The Runtime reported one model token metadata correction for `</s>`. Basic generation succeeded, but this warning is retained for future Model/Runtime upgrade comparison.
3. This Pass covers model listing, Text generation, SSE public deltas, normalized usage, authentication, hostile browser-Origin denial, owned-process shutdown, and key cleanup only. It does not approve quality, sustained performance, VLM, Structured Output, Reasoning override, concurrency, crash recovery, or another Runtime/model build.
4. Worker generation wiring, Run/Task outcome persistence, packaged Host composition, MSIX, and clean-user lifecycle verification remain Not Run.
5. Both the initial validation server and the authenticated managed server were stopped after their runs; exact-process/listener absence was verified.
