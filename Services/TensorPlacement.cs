using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;
using LlamaLauncher.Models;

namespace LlamaLauncher.Services;

/// <summary>
/// Works out which weight tensors llama-server will keep in system RAM for a profile, by
/// applying the same rules it does: <c>--n-cpu-moe</c>, <c>--cpu-moe</c> and
/// <c>-ot</c>/<c>--override-tensor</c> patterns, where the first pattern that matches a
/// tensor's name decides its buffer (llama.cpp's <c>std::regex_search</c>, ECMAScript
/// syntax). The input embedding table always stays on the CPU.
/// </summary>
public sealed class TensorPlacement
{
    // llama.cpp's LLM_FFN_EXPS_REGEX, the expert tensors --n-cpu-moe / --cpu-moe move.
    private const string ExpertsRegex = @"\.ffn_(up|down|gate|gate_up)_(ch|)exps";
    private static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(250);

    private readonly List<(Regex Pattern, bool OnCpu)> _rules = new();

    private TensorPlacement() { }

    /// <summary>True when the profile moves any tensors off the GPU.</summary>
    public bool HasRules => _rules.Count > 0;

    /// <summary>Builds the rules in the order llama-server receives them: --n-cpu-moe first, then extra args.</summary>
    public static TensorPlacement For(ModelConfig cfg)
    {
        var placement = new TensorPlacement();
        if (cfg.NCpuMoe > 0) placement.AddCpuMoeLayers(cfg.NCpuMoe);

        var tokens = ExtraArgs.Tokenize(cfg.ExtraArgs);
        for (var i = 0; i < tokens.Count; i++)
        {
            var tok = tokens[i];
            string? value = null;
            var name = tok;
            var eq = tok.StartsWith("--", StringComparison.Ordinal) ? tok.IndexOf('=') : -1;
            if (eq > 0)
            {
                name = tok[..eq];
                value = tok[(eq + 1)..];
            }

            switch (name)
            {
                case "-ot" or "--override-tensor":
                    value ??= i + 1 < tokens.Count ? tokens[++i] : null;
                    if (value is not null) placement.AddOverrides(value);
                    break;
                case "-cmoe" or "--cpu-moe":
                    placement.Add(ExpertsRegex, onCpu: true);
                    break;
                case "-ncmoe" or "--n-cpu-moe":
                    value ??= i + 1 < tokens.Count ? tokens[++i] : null;
                    if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n > 0)
                        placement.AddCpuMoeLayers(n);
                    break;
            }
        }

        return placement;
    }

    /// <summary>True when llama-server would keep this tensor in system RAM.</summary>
    public bool IsOnCpu(string tensorName)
    {
        // The input embeddings are always on the CPU (llama.cpp's input layer device).
        if (tensorName.StartsWith("token_embd.", StringComparison.Ordinal))
            return true;

        foreach (var (pattern, onCpu) in _rules)
        {
            try
            {
                if (pattern.IsMatch(tensorName)) return onCpu;
            }
            catch (RegexMatchTimeoutException)
            {
                // A pathological pattern; treat it as not matching rather than hang the UI.
            }
        }
        return false;
    }

    /// <summary>True when the experts of layer <paramref name="layer"/> are kept in system RAM.</summary>
    public bool ExpertsOnCpu(int layer)
        => IsOnCpu($"blk.{layer}.ffn_up_exps.weight") || IsOnCpu($"blk.{layer}.ffn_gate_up_exps.weight");

    private void AddCpuMoeLayers(int count)
    {
        for (var il = 0; il < count; il++)
            Add($@"blk\.{il.ToString(CultureInfo.InvariantCulture)}{ExpertsRegex}", onCpu: true);
    }

    /// <summary>Parses "pattern=buffer[,pattern=buffer...]" (split at the first '=', like llama.cpp).</summary>
    private void AddOverrides(string value)
    {
        foreach (var part in value.Split(','))
        {
            var eq = part.IndexOf('=');
            if (eq <= 0) continue;
            Add(part[..eq], IsHostBuffer(part[(eq + 1)..].Trim()));
        }
    }

    /// <summary>"CPU" (and pinned host buffers such as "CUDA_Host") live in system RAM; device names like "CUDA0" are VRAM.</summary>
    private static bool IsHostBuffer(string buffer)
        => buffer.StartsWith("CPU", StringComparison.OrdinalIgnoreCase)
           || buffer.EndsWith("_Host", StringComparison.OrdinalIgnoreCase);

    private void Add(string pattern, bool onCpu)
    {
        try
        {
            _rules.Add((new Regex(pattern, RegexOptions.ECMAScript, MatchTimeout), onCpu));
        }
        catch (ArgumentException)
        {
            // Not a valid pattern; llama-server would refuse it at load, so it can't move anything.
        }
    }
}
