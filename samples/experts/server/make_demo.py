"""Make a toy VeinMind and two toy experts on this machine, and the programs.json that lets VeinScript start the server.

    pip install -r requirements.txt
    python make_demo.py

About a minute on a CPU, nothing downloaded. The model is tiny and learns the few answers below by heart: it is here
to show experts being loaded and switched, not to write code. For real work, put a real model's name in experts.vein
and LoRA adapters trained on that same model under Experts/.

`python make_demo.py --list-only` writes programs.json and nothing else.
"""
import json
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
REVIEW = "Review this code and say what is wrong with it:\n"  # as in bundles/Experts.vein

SERVER = """import socket
server = socket.create_server(("0.0.0.0", 7777))
players = []
while True:
    player, address = server.accept()
    players.append(player)"""

ANSWERS = {
    "base": {
        "Create a multiplayer server": "I can talk about servers, but I have no expert for that.",
        "Why does my server freeze?": "I am not sure. Ask an expert.",
        REVIEW + SERVER: "It looks like code. Ask an expert.",
        "Hello": "Hello, I am VeinMind.",
    },
    "Networking": {
        "Create a multiplayer server": SERVER,
        "Why does my server freeze?": "Give each player a connection of its own and send small packets.",
    },
    "Debugging": {
        "Create a multiplayer server": "First write a test that connects two players, then make it pass.",
        "Why does my server freeze?": "accept() waits for the next player, so nothing else runs. Move it to a thread.",
        REVIEW + SERVER: "1. accept() blocks, so nobody is read while the server waits.\n"
                         "2. A player who leaves is never removed from players.",
    },
}


def list_program():
    entry = {
        "path": sys.executable,
        "args": [str(ROOT / "server" / "expert_server.py"), "--root", str(ROOT)],
        "log": str(ROOT / "server.log"),
    }
    (ROOT / "programs.json").write_text(json.dumps({"ExpertServer": entry}, indent=2) + "\n", encoding="utf-8")
    print("wrote", ROOT / "programs.json")


def learn(model, tokenizer, answers, steps, rate):
    import torch

    end = tokenizer.eos_token_id
    rows = [(tokenizer(q)["input_ids"], tokenizer(a)["input_ids"] + [end]) for q, a in answers.items()]
    width = max(len(q) + len(a) for q, a in rows)
    ids = torch.tensor([q + a + [end] * (width - len(q) - len(a)) for q, a in rows])
    # Only the answer is learned: -100 is "not scored".
    labels = torch.tensor([[-100] * len(q) + a + [-100] * (width - len(q) - len(a)) for q, a in rows])
    mask = torch.tensor([[1] * (len(q) + len(a)) + [0] * (width - len(q) - len(a)) for q, a in rows])
    optimizer = torch.optim.AdamW([p for p in model.parameters() if p.requires_grad], lr=rate)
    model.train()
    for _ in range(steps):
        loss = model(input_ids=ids, attention_mask=mask, labels=labels).loss
        loss.backward()
        optimizer.step()
        optimizer.zero_grad()
    return loss.item()


def make():
    import torch
    from peft import LoraConfig, get_peft_model
    from tokenizers import Tokenizer, decoders, models, pre_tokenizers, trainers
    from transformers import AutoModelForCausalLM, GPT2Config, GPT2LMHeadModel, PreTrainedTokenizerFast

    torch.manual_seed(1)
    raw = Tokenizer(models.BPE())
    raw.pre_tokenizer = pre_tokenizers.ByteLevel(add_prefix_space=False)
    raw.decoder = decoders.ByteLevel()
    texts = [t for answers in ANSWERS.values() for pair in answers.items() for t in pair]
    raw.train_from_iterator(texts, trainers.BpeTrainer(
        vocab_size=512, special_tokens=["<end>"], initial_alphabet=pre_tokenizers.ByteLevel.alphabet()))
    tokenizer = PreTrainedTokenizerFast(tokenizer_object=raw, eos_token="<end>")

    end = tokenizer.eos_token_id
    base = GPT2LMHeadModel(GPT2Config(
        vocab_size=len(tokenizer), n_positions=512, n_embd=128, n_layer=3, n_head=4, bos_token_id=end, eos_token_id=end,
        resid_pdrop=0.0, embd_pdrop=0.0, attn_pdrop=0.0))
    print("VeinMind, loss", round(learn(base, tokenizer, ANSWERS["base"], 200, 1e-3), 4))
    home = ROOT / "Models" / "VeinMind"
    base.save_pretrained(home)
    tokenizer.save_pretrained(home)

    for name in ("Networking", "Debugging"):
        # Each expert starts from the same saved base, so neither carries anything of the other.
        fresh = AutoModelForCausalLM.from_pretrained(home)
        expert = get_peft_model(fresh, LoraConfig(
            task_type="CAUSAL_LM", r=16, lora_alpha=16, target_modules=["c_attn", "c_proj", "c_fc"], fan_in_fan_out=True))
        print(name + ", loss", round(learn(expert, tokenizer, ANSWERS[name], 300, 2e-3), 4))
        expert.save_pretrained(ROOT / "Experts" / name / "v1.0")


if __name__ == "__main__":
    list_program()
    if "--list-only" not in sys.argv:
        make()
