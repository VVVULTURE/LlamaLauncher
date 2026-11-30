#!/usr/bin/env python3
"""Fake llama-server: loads for 3 s, idles, then runs one request (prompt, then generation) and prints real-looking timings."""
import json, sys, threading, time, random, os
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

args = sys.argv[1:]
if "--help" in args:
    print("usage: llama-server [options]\n  --load-mode MODE"); sys.exit(0)
port = int(args[args.index("--port") + 1]) if "--port" in args else 8080
ctx = int(args[args.index("-c") + 1]) if "-c" in args else 131072
T0 = time.time()
LOAD, IDLE1, PROMPT, GEN = 3.0, 5.0, 10.0, 21.0
P_TOK, BASE_CTX = 6000, 12240
state_file = "/tmp/fake/state"

def phase(t):
    if t < LOAD: return "loading", 0, 0
    t -= LOAD
    if t < IDLE1: return "idle0", 0, 0
    t -= IDLE1
    if t < PROMPT: return "prompt", int(P_TOK * t / PROMPT), 0
    t -= PROMPT
    if t < GEN: return "gen", P_TOK, int(42 * t + random.choice([0, 0, 1, 2]))
    return "idle", P_TOK, int(42 * GEN)

def log(msg):
    print(msg, flush=True)

class H(BaseHTTPRequestHandler):
    def log_message(self, *a): pass
    def do_GET(self):
        ph, p, g = phase(time.time() - T0)
        if ph == "loading":
            body = json.dumps({"error": {"code": 503, "message": "Loading model", "type": "unavailable_error"}}).encode()
            self.send_response(503)
        else:
            busy = ph in ("prompt", "gen")
            slot = {"id": 0, "id_task": 412 if ph != "idle0" else -1, "n_ctx": ctx, "speculative": True, "is_processing": busy,
                    "n_prompt_tokens": (BASE_CTX + p + g) if ph != "idle0" else 0, "n_prompt_tokens_processed": p,
                    "next_token": [{"has_next_token": busy, "has_new_line": False, "n_remain": -1, "n_decoded": g}]}
            body = json.dumps([slot]).encode()
            self.send_response(200)
        self.send_header("Content-Type", "application/json"); self.end_headers(); self.wfile.write(body)

def timeline():
    log("build: 7840 (9a278b0) with GNU 13.3.0 for x86_64-linux-gnu")
    log("main: loading model")
    time.sleep(LOAD)
    log(f"main: server is listening on http://127.0.0.1:{port} - starting the main loop")
    log("srv  update_slots: all slots are idle")
    time.sleep(IDLE1)
    log("slot launch_slot_: id  0 | task 412 | processing task")
    log(f"slot update_slots: id  0 | task 412 | new prompt, n_ctx_slot = {ctx}, n_keep = 0, task.n_tokens = {BASE_CTX + P_TOK}")
    for i in range(1, 5):
        time.sleep(PROMPT / 4)
        log(f"slot print_timing: id  0 | task 412 | prompt processing, n_tokens = {P_TOK * i // 4:6d}, progress = {i/4:.2f}, t = {PROMPT*i/4:6.2f} s / 600.00 tokens per second")
    time.sleep(GEN)
    n = int(42 * GEN)
    log(f"slot print_timing: id  0 | task 412 | prompt eval time =   {PROMPT*1000:9.2f} ms / {P_TOK:5d} tokens (    1.67 ms per token,   600.00 tokens per second)")
    log(f"slot print_timing: id  0 | task 412 |        eval time =   {GEN*1000:9.2f} ms / {n:5d} tokens (   23.81 ms per token,    41.95 tokens per second)")
    log(f"slot print_timing: id  0 | task 412 |       total time =   {(PROMPT+GEN)*1000:9.2f} ms / {P_TOK+n:5d} tokens")
    log(f"slot print_timing: id  0 | task 412 | draft acceptance = 0.38213 (  337 accepted /   882 generated), mean len =  1.38")
    log("slot      release: id  0 | task 412 | stop processing: n_tokens = 19122, truncated = 0")
    log("srv  update_slots: all slots are idle")

os.makedirs("/tmp/fake", exist_ok=True)
threading.Thread(target=timeline, daemon=True).start()
ThreadingHTTPServer(("127.0.0.1", port), H).serve_forever()
