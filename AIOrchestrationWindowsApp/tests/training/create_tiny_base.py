"""Create synthetic local weights for the opt-in CPU integration test. No downloads."""
from pathlib import Path
import sys
import tempfile

import sentencepiece as spm
import torch
from transformers import LlamaConfig, LlamaForCausalLM, LlamaTokenizer


def create(folder):
    torch.manual_seed(63)
    folder.mkdir(parents=True)
    with tempfile.TemporaryDirectory() as temp:
        prefix = str(Path(temp) / "tokens")
        spm.SentencePieceTrainer.train(
            sentence_iterator=iter(["Question: rain Answer: water", "Question: sky Answer: blue",
                                    "Question: snow Answer: white", "one two three four five"]),
            model_prefix=prefix, vocab_size=48, hard_vocab_limit=False, minloglevel=2)
        tokenizer = LlamaTokenizer(vocab_file=prefix + ".model", legacy=True)
        tokenizer.chat_template = (
            "{{ bos_token }}{% for m in messages %}"
            "{% if m['role'] == 'user' %}Question: {{ m['content'] }} Answer:"
            "{% else %} {{ m['content'] }}{{ eos_token }}{% endif %}{% endfor %}")
        tokenizer.save_pretrained(folder)
    config = LlamaConfig(vocab_size=len(tokenizer), hidden_size=256, intermediate_size=512,
                         num_hidden_layers=1, num_attention_heads=4, num_key_value_heads=4,
                         max_position_embeddings=1024)
    LlamaForCausalLM(config).save_pretrained(folder, safe_serialization=True)


if __name__ == "__main__":
    create(Path(sys.argv[1]))
