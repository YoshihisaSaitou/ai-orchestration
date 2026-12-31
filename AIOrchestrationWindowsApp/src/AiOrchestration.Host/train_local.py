"""Offline supervised adapter training. The Host owns scheduling and publication."""
import gc
import hashlib
import json
import math
import os
from pathlib import Path
import shutil
import sys

os.environ.update(HF_HUB_OFFLINE="1", TRANSFORMERS_OFFLINE="1",
                  HF_HUB_DISABLE_TELEMETRY="1", TOKENIZERS_PARALLELISM="false")


def fingerprint(folder):
    digest = hashlib.sha256()
    files = sorted(folder.iterdir())
    for item in files:
        if item.is_symlink() or item.is_junction() or not item.is_file():
            raise ValueError("flat model directory required")
        digest.update(item.name.encode("utf-8") + b"\0")
        with item.open("rb") as data:
            digest.update(hashlib.file_digest(data, "sha256").digest())
    return digest.hexdigest()


def encode(tokenizer, pair, device):
    # Only the assistant continuation contributes to the loss.
    messages = [{"role": "user", "content": pair["prompt"]}]
    prompt = tokenizer.apply_chat_template(messages, tokenize=True, add_generation_prompt=True)
    messages.append({"role": "assistant", "content": pair["answer"]})
    sequence = tokenizer.apply_chat_template(messages, tokenize=True, add_generation_prompt=False)
    if sequence[:len(prompt)] != prompt or len(sequence) <= len(prompt) or len(sequence) > 1024:
        raise SystemExit(12)
    ids = torch.tensor([sequence], device=device)
    labels = ids.clone()
    labels[:, :len(prompt)] = -100
    return {"input_ids": ids, "labels": labels}


def evaluate(model, samples):
    model.eval()
    with torch.no_grad():
        values = [model(**example).loss.item() for example in samples]
    if not all(math.isfinite(value) for value in values):
        raise SystemExit(13)
    return sum(values) / len(values)


def main(base, method, epochs, expected, parent):
    from peft import LoraConfig, PeftModel, get_peft_model
    from transformers import AutoModelForCausalLM, AutoTokenizer, BitsAndBytesConfig

    data = Path("examples.json").read_bytes()
    if hashlib.sha256(data).hexdigest() != expected:
        raise SystemExit(14)
    dataset = json.loads(data)
    revision = fingerprint(base)
    if parent and (parent / "base.sha256").read_text() != revision:
        raise SystemExit(14)
    Path("base.sha256").write_text(revision)
    gpu = method != "cpu"
    if gpu and not torch.cuda.is_available():
        raise SystemExit(11)
    device = "cuda:0" if gpu else "cpu"
    weights = sum(p.stat().st_size for p in base.glob("*.safetensors"))
    if not weights or shutil.disk_usage(".").free < 5 * weights + 256 * 1024**2:
        raise SystemExit(15)
    if gpu:
        free, total = torch.cuda.mem_get_info()
        margin = max(total // 10, 1024**3)
        if free - margin < weights * (0.6 if method == "qlora" else 2):
            raise SystemExit(15)
        torch.cuda.set_per_process_memory_fraction((free - margin) / total)
    torch.manual_seed(63)
    offline = dict(local_files_only=True, trust_remote_code=False)
    tokenizer = AutoTokenizer.from_pretrained(base, **offline)
    examples = [encode(tokenizer, pair, device) for pair in dataset["train"]]
    validation = [encode(tokenizer, pair, device) for pair in dataset["evaluation"]]
    print(5, flush=True)
    options = dict(**offline, use_safetensors=True, dtype=torch.float32)
    if method == "qlora":
        from peft import prepare_model_for_kbit_training
        quant = BitsAndBytesConfig(load_in_4bit=True, bnb_4bit_quant_type="nf4",
                                   bnb_4bit_compute_dtype=torch.float16)
        model = AutoModelForCausalLM.from_pretrained(
            base, **options, device_map={"": 0}, quantization_config=quant)
        model = prepare_model_for_kbit_training(model, use_gradient_checkpointing=False)
    else:
        model = AutoModelForCausalLM.from_pretrained(base, **options).to(device)
    model.config.use_cache = False
    if parent:
        adapter = parent / "adapter"
        if (not (adapter / "adapter_model.safetensors").is_file()
                or fingerprint(adapter) != (parent / "adapter.sha256").read_text()):
            raise SystemExit(14)
        model = PeftModel.from_pretrained(model, adapter, is_trainable=True, local_files_only=True)
        before = evaluate(model, validation)
    else:
        before = evaluate(model, validation)
        model = get_peft_model(model, LoraConfig(
            task_type="CAUSAL_LM", r=8, lora_alpha=16, target_modules="all-linear"))
    optimizer = torch.optim.AdamW([p for p in model.parameters() if p.requires_grad], lr=0.0002)
    model.train()
    previous = 5
    for step in range(epochs * len(examples)):
        optimizer.zero_grad(set_to_none=True)
        loss = model(**examples[step % len(examples)]).loss
        if not torch.isfinite(loss):
            raise SystemExit(13)
        loss.backward()
        torch.nn.utils.clip_grad_norm_(model.parameters(), 1.0, error_if_nonfinite=True)
        optimizer.step()
        percent = 10 + 60 * (step + 1) // (epochs * len(examples))
        if percent > previous:
            print(percent, flush=True)
            previous = percent
    after = evaluate(model, validation)
    model.save_pretrained("adapter", safe_serialization=True)
    Path("adapter.sha256").write_text(fingerprint(Path("adapter")))
    del optimizer, loss, model
    gc.collect()
    if fingerprint(base) != revision:
        raise SystemExit(14)
    # Merge into fresh full-precision weights, including after 4-bit training.
    source = AutoModelForCausalLM.from_pretrained(base, **options)
    merged = PeftModel.from_pretrained(source, "adapter", local_files_only=True).merge_and_unload(safe_merge=True)
    merged.half().save_pretrained("merged", safe_serialization=True)
    tokenizer.save_pretrained("merged")
    Path("metrics.json").write_text(json.dumps([before, after], allow_nan=False))
    print(80, flush=True)


if __name__ == "__main__":
    import torch
    torch.set_num_threads(min(4, torch.get_num_threads()))
    main(Path(sys.argv[1]), sys.argv[2], int(sys.argv[3]), sys.argv[4],
         Path(sys.argv[5]) if len(sys.argv) == 6 else None)
