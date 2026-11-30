#!/usr/bin/env python3
"""Fake nvidia-smi --query-gpu ... -lms N: prints a CSV line per interval, busier while the fake server is generating."""
import sys, time, random, subprocess
args = sys.argv[1:]
ms = int(args[args.index("-lms") + 1]) if "-lms" in args else 1000
while True:
    running = subprocess.run(["pgrep", "-f", "fake/bin/llama-server"], capture_output=True).returncode == 0
    if running:
        util, used, temp, power = 96 + random.randint(-2, 2), 14950 + random.randint(-20, 20), 61, 142 + random.randint(-4, 4)
    else:
        util, used, temp, power = 1, 1130, 36, 18
    print(f"NVIDIA GeForce RTX 5060 Ti, {util}, {used}, 16311, {temp}, {power:.2f}, 180.00", flush=True)
    time.sleep(ms / 1000)
