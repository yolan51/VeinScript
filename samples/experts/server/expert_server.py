"""The Python half of faculty.Experts: it holds the model, and does what the VeinScript program orders.

    python expert_server.py --root <folder with Models/ and Experts/> [--port 8765]

Nobody runs this by hand: bundles/Experts.vein starts it through programs.json (stdlib Vein.Programs).

    GET  /health            {"ready": true}
    POST /orders            {"action", "name", "path", "text", "limit"}  ->  {"id": 3}
    GET  /orders/3          {"done": true, "ok": true, "text": "...", "seconds": 1.2041}

A GET on an order waits up to 20 s for it, then says "done": false. An order may take minutes and VeinScript's
@Fetch gives up at 30 s, so the program simply asks again.
"""
import argparse
import json
import os
import queue
import threading
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

WAIT_SECONDS = 20
PORT_TAKEN = 3  # the exit code bundles/Experts.vein reads as "one is already running"


class Mind:
    """One base model, any number of LoRA experts on it, at most one active."""

    def __init__(self, root: Path):
        self.root = root
        self.base = self.model = self.tokenizer = self.active = None
        self.experts = set()

    def load(self, name, **_):
        import torch
        from transformers import AutoModelForCausalLM, AutoTokenizer

        # A folder under Models/, or a Hugging Face id such as "Qwen/Qwen2.5-0.5B-Instruct".
        local = self.inside("Models/" + name)
        if not local.is_dir() and "/" not in name:
            raise ValueError(f"no model called {name}: there is no folder {local}")
        source = str(local) if local.is_dir() else name

        self.base = self.model = self.tokenizer = self.active = None  # let go of the old one first
        self.experts = set()
        device = "cuda" if torch.cuda.is_available() else "cpu"
        self.tokenizer = AutoTokenizer.from_pretrained(source)
        self.base = AutoModelForCausalLM.from_pretrained(source, dtype="auto").to(device).eval()
        self.model = self.base
        return f"{sum(p.numel() for p in self.base.parameters()):,} parameters on {device}"

    def add(self, name, path, **_):
        from peft import PeftModel

        self.need_model()
        folder = self.inside(path)
        if not (folder / "adapter_config.json").is_file():
            raise ValueError(f"no expert in {folder}: adapter_config.json is missing")
        if name in self.experts:
            raise ValueError(f"an expert called {name} is already loaded")
        if isinstance(self.model, PeftModel):
            self.model.load_adapter(str(folder), adapter_name=name)
        else:
            self.model = PeftModel.from_pretrained(self.base, str(folder), adapter_name=name)
        self.model.eval()
        self.experts.add(name)
        return path

    def activate(self, name, **_):
        self.need_model()
        if name:
            self.need_expert(name)
            self.model.set_adapter(name)
        self.active = name or None  # "" is the base model with no expert
        return name

    def remove(self, name, **_):
        self.need_expert(name)
        if len(self.experts) == 1:
            self.base = self.model = self.model.unload()  # PEFT keeps no model with zero adapters
        else:
            self.model.delete_adapter(name)
        self.experts.discard(name)
        if self.active == name:
            self.active = None
        return name

    def generate(self, text, limit, **_):
        import contextlib

        import torch

        self.need_model()
        if self.tokenizer.chat_template:
            inputs = self.tokenizer.apply_chat_template(
                [{"role": "user", "content": text}], add_generation_prompt=True, return_tensors="pt", return_dict=True)
        else:
            inputs = self.tokenizer(text, return_tensors="pt")
        inputs = inputs.to(self.model.device)
        # PEFT switches the first adapter on as it loads it. Until one is activated, answer without any.
        plain = self.experts and self.active is None
        with torch.no_grad(), self.model.disable_adapter() if plain else contextlib.nullcontext():
            out = self.model.generate(**inputs, max_new_tokens=int(limit), do_sample=False,
                                      pad_token_id=self.tokenizer.eos_token_id)
        return self.tokenizer.decode(out[0][inputs["input_ids"].shape[1]:], skip_special_tokens=True).strip()

    def need_model(self):
        if self.model is None:
            raise ValueError("no model is loaded: @LoadModel comes first")

    def need_expert(self, name):
        self.need_model()
        if name not in self.experts:
            raise ValueError(f"no expert called {name}; loaded: {', '.join(sorted(self.experts)) or 'none'}")

    def inside(self, path):
        full = (self.root / path).resolve()
        if not full.is_relative_to(self.root):
            raise ValueError(f"{path} is outside {self.root}")
        return full


class Orders:
    """Orders run one at a time, in the order they came, on one thread: a model is not shared between two."""

    ACTIONS = ("load", "add", "activate", "remove", "generate")

    def __init__(self, mind):
        self.mind, self.waiting, self.results, self.changed = mind, queue.Queue(), {}, threading.Condition()
        self.last = 0
        threading.Thread(target=self.work, daemon=True).start()

    def place(self, order):
        with self.changed:
            self.last += 1
            number = self.last
            self.results[number] = None
        self.waiting.put((number, order))
        return number

    def result(self, number):
        with self.changed:
            if number not in self.results:
                return None
            self.changed.wait_for(lambda: self.results[number] is not None, WAIT_SECONDS)
            return self.results[number] or {"done": False}

    def work(self):
        while True:
            number, order = self.waiting.get()
            began = time.monotonic()
            try:
                if order.get("action") not in self.ACTIONS:
                    raise ValueError(f"unknown action {order.get('action')}")
                ok, text = True, getattr(self.mind, order["action"])(**{k: v for k, v in order.items() if k != "action"})
            except Exception as error:  # whatever went wrong is the program's to hear, not this thread's to die of
                ok, text = False, f"{type(error).__name__}: {error}"
            seconds = round(time.monotonic() - began, 4)
            print(f"order {number} {order.get('action')} {order.get('name', '')}: {'ok' if ok else text} ({seconds}s)", flush=True)
            with self.changed:
                self.results[number] = {"done": True, "ok": ok, "text": text, "seconds": seconds}
                self.changed.notify_all()


class Handler(BaseHTTPRequestHandler):
    orders: Orders

    def do_GET(self):
        if self.path == "/health":
            return self.answer(200, {"ready": True})
        number = self.path.removeprefix("/orders/")
        result = self.orders.result(int(number)) if number.isdecimal() else None
        self.answer(200, result) if result else self.answer(404, {"error": "no such order"})

    def do_POST(self):
        # A web page open in a browser on this machine can reach this port too; its requests carry an Origin.
        if self.headers.get("Origin"):
            return self.answer(403, {"error": "not for web pages"})
        if self.path == "/close":
            self.answer(200, {"closed": True})
            return threading.Thread(target=self.server.shutdown).start()
        if self.path != "/orders":
            return self.answer(404, {"error": "no such path"})
        try:
            order = json.loads(self.rfile.read(int(self.headers.get("Content-Length", 0))))
            if not isinstance(order, dict):
                raise ValueError("an order is an object")
        except ValueError as error:
            return self.answer(400, {"error": str(error)})
        self.answer(202, {"id": self.orders.place(order)})

    def answer(self, status, value):
        body = json.dumps(value).encode()
        self.send_response(status)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def log_message(self, *_):
        pass


class Server(ThreadingHTTPServer):
    daemon_threads = True
    # Elsewhere it lets a run start right after the last one ended; on Windows it would let two servers hold one port.
    allow_reuse_address = os.name != "nt"


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--root", type=Path, required=True)
    parser.add_argument("--port", type=int, default=8765)
    options = parser.parse_args()
    try:
        server = Server(("127.0.0.1", options.port), Handler)  # this machine only
    except OSError as error:
        print(error, flush=True)
        raise SystemExit(PORT_TAKEN)
    Handler.orders = Orders(Mind(options.root.resolve()))
    server.serve_forever()


if __name__ == "__main__":
    main()
