"""Builds a fake environment for UI screenshots: GGUF headers, a fake llama-server, a fake nvidia-smi, and a config."""
import json, os, struct, stat, sys

APP_DIR = sys.argv[1]
MODELS = "/tmp/models"
FAKE = "/tmp/fake/bin"
os.makedirs(MODELS, exist_ok=True)
os.makedirs(FAKE, exist_ok=True)

def s(x):
    b = x.encode(); return struct.pack("<Q", len(b)) + b

def kv_str(k, v): return s(k) + struct.pack("<I", 8) + s(v)
def kv_u32(k, v): return s(k) + struct.pack("<I", 4) + struct.pack("<I", v)

def gguf(path, arch, size_gb, **f):
    kvs = [kv_str("general.architecture", arch)]
    for k, v in f.items():
        kvs.append(kv_u32(f"{arch}.{k.replace('__', '.')}", v))
    data = b"GGUF" + struct.pack("<I", 3) + struct.pack("<Q", 0) + struct.pack("<Q", len(kvs)) + b"".join(kvs)
    with open(path, "wb") as fh:
        fh.write(data)
        fh.truncate(int(size_gb * 1024**3))

gguf(f"{MODELS}/Qwen3.8-27B-UD-IQ3_XXS.gguf", "qwen35", 11.0, block_count=64, embedding_length=5120,
     attention__head_count=24, attention__head_count_kv=4, attention__key_length=256, attention__value_length=256, full_attention_interval=4)
gguf(f"{MODELS}/Qwen3.8-27B-UD-Q3_K_XL.gguf", "qwen35", 14.1, block_count=64, embedding_length=5120,
     attention__head_count=24, attention__head_count_kv=4, attention__key_length=256, attention__value_length=256, full_attention_interval=4)
gguf(f"{MODELS}/Qwen3.6-35B-A3B-UD-IQ3_XXS.gguf", "qwen35moe", 13.2, block_count=40, embedding_length=2048,
     attention__head_count=16, attention__head_count_kv=2, attention__key_length=256, attention__value_length=256, expert_count=256, full_attention_interval=4)
gguf(f"{MODELS}/gemma-4-12B-it-qat-UD-Q4_K_XL.gguf", "gemma3", 7.4, block_count=48, embedding_length=3840,
     attention__head_count=16, attention__head_count_kv=8, attention__key_length=256, attention__value_length=256, attention__sliding_window=1024)
gguf(f"{MODELS}/gpt-oss-20b-MXFP4.gguf", "gpt-oss", 12.1, block_count=24, embedding_length=2880,
     attention__head_count=64, attention__head_count_kv=8, attention__key_length=64, attention__value_length=64, expert_count=32)
gguf(f"{MODELS}/Qwen2.5-Coder-14B-Instruct-Q4_K_M.gguf", "qwen2", 9.0, block_count=48, embedding_length=5120,
     attention__head_count=40, attention__head_count_kv=8)
gguf(f"{MODELS}/Devstral-Small-2-24B-Q4_K_M.gguf", "llama", 14.3, block_count=40, embedding_length=5120,
     attention__head_count=32, attention__head_count_kv=8, attention__key_length=128, attention__value_length=128)

def profile(name, file, alias, ctx, **extra):
    p = {"ProfileName": name, "FileName": file, "IsConfigured": True, "Alias": alias, "Host": "127.0.0.1", "Port": 8080,
         "GpuLayers": 99, "FlashAttention": True, "ContextSize": ctx, "SpeculativeEnabled": True, "SpecType": "draft-mtp",
         "SpecDraftNMax": 2, "CacheTypeK": "q4_0", "CacheTypeV": "q4_0", "KvUnified": True, "Parallel": 1, "BatchSize": 512,
         "UBatchSize": 256, "Threads": 12, "ThreadsBatch": 12, "ThreadsHttp": 8, "NCpuMoe": 0, "CacheReuse": 0,
         "NoMmap": True, "Mlock": True, "Jinja": True, "Perf": True, "ChatTemplateKwargs": "", "ChatTemplateFile": "",
         "SamplingEnabled": True, "Temperature": 0.6, "TopP": 0.95, "TopK": 20, "MinP": 0.0, "PresencePenalty": 0.0, "ExtraArgs": ""}
    p.update(extra); return p

models = [
    profile("Qwen3.8-27B 128K fast", "Qwen3.8-27B-UD-IQ3_XXS.gguf", "qwen38-27b", 131072),
    profile("Qwen3.8-27B 64K quality", "Qwen3.8-27B-UD-Q3_K_XL.gguf", "qwen38-27b-q", 65536),
    profile("Qwen3.6-35B-A3B MoE", "Qwen3.6-35B-A3B-UD-IQ3_XXS.gguf", "qwen36-moe", 131072, NCpuMoe=8),
    profile("gemma-4-12B (128K q8_0)", "gemma-4-12B-it-qat-UD-Q4_K_XL.gguf", "gemma-coder", 131072, CacheTypeK="q8_0", CacheTypeV="q8_0", SpeculativeEnabled=False),
    profile("gpt-oss-20b high effort", "gpt-oss-20b-MXFP4.gguf", "gpt-oss", 131072, SpeculativeEnabled=False, ChatTemplateKwargs='{"reasoning_effort":"high"}'),
    profile("Qwen2.5-Coder-14B", "Qwen2.5-Coder-14B-Instruct-Q4_K_M.gguf", "qwen25-coder", 32768, SpeculativeEnabled=False),
]
cfg = {"LlamaServerPath": f"{FAKE}/llama-server", "ModelsFolder": MODELS, "OpenCodePath": "", "PresetIniPath": "/tmp/fake/config.ini",
       "CheckForUpdatesOnStartup": False, "Models": {m["ProfileName"]: m for m in models}}
with open(os.path.join(APP_DIR, "llama-models.json"), "w") as fh:
    json.dump(cfg, fh, indent=2)
with open(os.path.join(APP_DIR, "run-history.json"), "w") as fh:
    json.dump({"Qwen3.8-27B 128K fast": {"BestGenTps": 44.1, "LastGenTps": 41.2, "PeakVramGb": 0, "VramSignature": "", "UpdatedUtc": "2026-11-29T00:00:00Z"}}, fh)

for name in ("llama-server", "nvidia-smi"):
    src = os.path.join(os.path.dirname(__file__), name + ".py")
    dst = os.path.join(FAKE, name)
    with open(src) as fh, open(dst, "w") as out:
        out.write(fh.read())
    os.chmod(dst, os.stat(dst).st_mode | stat.S_IXUSR | stat.S_IXGRP | stat.S_IXOTH)
print("ok")
