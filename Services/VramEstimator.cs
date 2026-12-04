using System;
using System.Text.RegularExpressions;
using LlamaLauncher.Models;

namespace LlamaLauncher.Services;

/// <summary>An estimate of how much GPU memory a profile needs, split for the fit bar.</summary>
/// <param name="WeightsGb">Model weights placed on the GPU.</param>
/// <param name="KvGb">KV cache for the profile's context size and cache types. 0 when unknown.</param>
/// <param name="OverheadGb">Compute buffers and CUDA context.</param>
/// <param name="KvKnown">False when the GGUF header could not be read, so KV is missing.</param>
/// <param name="Measured">True when the total comes from a real run, not the estimate.</param>
/// <param name="GpuCount">GPUs the model is spread over; each carries its own share of <paramref name="OverheadGb"/>.</param>
public sealed record VramEstimate(double WeightsGb, double KvGb, double OverheadGb, bool KvKnown, bool Measured = false, int GpuCount = 1)
{
    public double TotalGb => WeightsGb + KvGb + OverheadGb;

    /// <summary>Compute buffers and CUDA context on each GPU.</summary>
    public double OverheadPerGpuGb => OverheadGb / Math.Max(1, GpuCount);
}

/// <summary>
/// Estimates a profile's GPU memory from the GGUF's tensor sizes (minus whatever the
/// profile keeps in system RAM) and its attention shape. It is
/// a planning aid, not a guarantee: llama.cpp's buffers vary by build, batch size and
/// model, so the Garage labels it as an estimate until the profile has actually run.
/// </summary>
public static class VramEstimator
{
    private const double Gb = 1024d * 1024 * 1024;

    /// <param name="gpuCount">GPUs the model is spread over. Each one has its own CUDA context
    /// and compute buffers, so the overhead is counted once per GPU.</param>
    public static VramEstimate Estimate(ModelConfig cfg, GgufInfo? info, long fileBytes, int gpuCount = 1)
    {
        gpuCount = Math.Max(1, gpuCount);
        var weights = fileBytes / Gb;

        if (info is not null)
        {
            var placement = TensorPlacement.For(cfg);

            if (info.Tensors is { Count: > 0 } tensors)
            {
                // Exact: add up the tensors llama.cpp puts on the GPU. -ngl N offloads the last
                // N repeating layers (blk.i with i >= BlockCount - N) and, once N > BlockCount,
                // the output layer too; --n-cpu-moe, --cpu-moe and -ot/--override-tensor then
                // pin tensors back to the CPU (the input embeddings always stay there). The
                // tensor table already reflects -ngl this way, so no further scaling is applied.
                var ngl = Math.Max(0, cfg.GpuLayers);
                var firstGpuLayer = Math.Max(info.BlockCount - ngl, 0);
                var outputOnGpu = ngl > info.BlockCount;

                long gpuBytes = 0;
                foreach (var t in tensors)
                {
                    if (placement.IsOnCpu(t.Name)) continue;
                    var layer = LayerOf(t.Name);
                    var onGpu = layer >= 0 ? layer >= firstGpuLayer : outputOnGpu;
                    if (onGpu) gpuBytes += t.Bytes;
                }
                weights = gpuBytes / Gb;
            }
            else
            {
                if (placement.HasRules && info.IsMoe)
                {
                    // No tensor table: expert tensors are most of an MoE file, so each layer
                    // whose experts are on the CPU moves its share off the GPU.
                    var cpuLayers = 0;
                    for (var l = 0; l < info.BlockCount; l++)
                        if (placement.ExpertsOnCpu(l)) cpuLayers++;
                    weights *= 1 - Math.Clamp(cpuLayers / (double)info.BlockCount, 0, 1) * 0.9;
                }

                // -ngl counts the output layer too, so N+1 or more puts everything on the GPU.
                var onGpu = Math.Clamp(cfg.GpuLayers / (double)(info.BlockCount + 1), 0, 1);
                weights *= onGpu;
            }
        }
        else if (cfg.GpuLayers <= 0)
        {
            weights = 0;
        }

        var ubatch = cfg.UBatchSize > 0 ? cfg.UBatchSize : 512;
        var overhead = (0.35 + 0.25 * (ubatch / 512d)) * gpuCount;

        if (info is null)
            return new VramEstimate(weights, 0, overhead, KvKnown: false, GpuCount: gpuCount);

        var ctx = Math.Max(cfg.ContextSize, 0);
        var kBytes = BytesPerElement(cfg.CacheTypeK);
        var vBytes = BytesPerElement(cfg.CacheTypeV);

        var full = ctx * (info.KeyElementsPerToken * kBytes + info.ValueElementsPerToken * vBytes);
        var swaTokens = info.SlidingWindow > 0 ? Math.Min(ctx, info.SlidingWindow + ubatch) : ctx;
        var swa = swaTokens * (info.SwaKeyElementsPerToken * kBytes + info.SwaValueElementsPerToken * vBytes);

        // KV for layers left on the CPU stays in system RAM.
        var gpuShare = Math.Clamp(cfg.GpuLayers / (double)info.BlockCount, 0, 1);
        var kv = (full + swa) * gpuShare / Gb;

        return new VramEstimate(weights, kv, overhead, KvKnown: true, GpuCount: gpuCount);
    }

    /// <summary>The repeating-layer index of a GGUF tensor ("blk.12.attn_q.weight" gives 12), or -1 for other tensors.</summary>
    private static int LayerOf(string tensorName)
    {
        const string prefix = "blk.";
        if (!tensorName.StartsWith(prefix, StringComparison.Ordinal)) return -1;
        var end = tensorName.IndexOf('.', prefix.Length);
        if (end <= prefix.Length) return -1;
        return int.TryParse(tensorName.AsSpan(prefix.Length, end - prefix.Length),
            System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var layer)
            ? layer
            : -1;
    }

    /// <summary>
    /// Bytes per cached element for a llama.cpp KV cache type (ggml block size / elements per
    /// block). Covers the types mainline llama.cpp accepts for --cache-type-k/v plus the other
    /// ggml block types forks expose. An unknown name (a fork's own type) is counted as f16, a
    /// deliberate over-estimate: better a "Tight" bar than an out-of-memory load.
    /// </summary>
    public static double BytesPerElement(string? cacheType) => (cacheType ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "f32" => 4,
        "f16" or "bf16" or "" => 2,
        "q8_0" => 34 / 32d,
        "q8_1" => 36 / 32d,
        "q5_1" => 24 / 32d,
        "q5_0" => 22 / 32d,
        "q4_1" => 20 / 32d,
        "q4_0" or "iq4_nl" => 18 / 32d,
        "q8_k" => 292 / 256d,
        "q6_k" => 210 / 256d,
        "q5_k" => 176 / 256d,
        "q4_k" => 144 / 256d,
        "q3_k" => 110 / 256d,
        "q2_k" => 84 / 256d,
        "iq4_xs" => 136 / 256d,
        _ => 2
    };
}

/// <summary>Display helpers that read a model's family and quantisation from its file name.</summary>
public static class ModelNaming
{
    private static readonly Regex QuantPattern = new(
        @"(?<![A-Za-z0-9])(?:UD-)?((?:I?Q\d(?:_[A-Z0-9]+)*)|MXFP4(?:_MOE)?|BF16|F16|F32)(?![A-Za-z0-9])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>"IQ3_XXS", "Q4_K_M", "MXFP4"... or an empty string.</summary>
    public static string Quant(string fileName)
    {
        var stem = System.IO.Path.GetFileNameWithoutExtension(fileName);
        var matches = QuantPattern.Matches(stem);
        return matches.Count == 0 ? string.Empty : matches[^1].Groups[1].Value.ToUpperInvariant();
    }

    /// <summary>"Qwen", "Gemma", "gpt-oss", "Devstral"... from the start of the file name.</summary>
    public static string Family(string fileName)
    {
        var stem = System.IO.Path.GetFileNameWithoutExtension(fileName);
        if (stem.StartsWith("gpt-oss", StringComparison.OrdinalIgnoreCase)) return "gpt-oss";

        var end = 0;
        while (end < stem.Length && char.IsLetter(stem[end])) end++;
        var word = end == 0 ? stem : stem[..end];
        if (word.Length == 0) return "Model";
        return char.ToUpperInvariant(word[0]) + word[1..];
    }

    /// <summary>"128K", "64K", "32K"... for a context size in tokens.</summary>
    public static string ContextLabel(int tokens)
    {
        if (tokens <= 0) return "default ctx";
        if (tokens % 1024 == 0) return $"{tokens / 1024}K";
        return tokens >= 10000 ? $"{tokens / 1000.0:0.#}K" : tokens.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }
}
