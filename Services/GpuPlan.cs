using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using LlamaLauncher.Models;

namespace LlamaLauncher.Services;

/// <summary>One GPU in the machine, numbered as nvidia-smi numbers it (PCI bus order).</summary>
/// <param name="Index">nvidia-smi GPU number (0 is the first card).</param>
/// <param name="Name">Card name for display, such as "RTX 5060 Ti".</param>
/// <param name="MemoryGb">Card memory in GB.</param>
public sealed record RigGpu(int Index, string Name, double MemoryGb);

/// <summary>How a profile spreads over the machine's GPUs, and how much it can use.</summary>
/// <param name="Gpus">The GPUs the profile runs on, in nvidia-smi order.</param>
/// <param name="Shares">Each GPU's share of the model (same order as <paramref name="Gpus"/>, adds up to 1).</param>
/// <param name="Mode">"layer", "row" or "none" (main GPU only).</param>
/// <param name="Main">The GPU that holds everything with "none", and the scratch buffers with "row".</param>
/// <param name="CustomSplit">True when the shares come from the profile's tensor split, not the card sizes.</param>
/// <param name="SplitNote">How a setting that doesn't fit the machine was applied: a tensor split whose count doesn't
/// match the GPUs in use, a main GPU the profile doesn't use, an unknown split mode, or GPUs that aren't there.</param>
public sealed record GpuPlan(IReadOnlyList<RigGpu> Gpus, IReadOnlyList<double> Shares, string Mode, RigGpu? Main, bool CustomSplit,
                             string? SplitNote = null)
{
    /// <summary>GPUs that hold part of the model (1 with "none").</summary>
    public int ActiveCount => Mode == GpuPlanner.ModeNone ? 1 : Math.Max(1, Gpus.Count);

    /// <summary>Memory on the GPUs the profile uses, in GB.</summary>
    public double MemoryGb => Mode == GpuPlanner.ModeNone ? Main?.MemoryGb ?? 0 : Gpus.Sum(g => g.MemoryGb);

    /// <summary>True when the machine's GPUs are unknown (no card picked, none detected).</summary>
    public bool Unknown => Gpus.Count == 0;

    /// <summary>
    /// The most memory the profile can use in all, in GB, before the fullest GPU runs out.
    /// Each active GPU also carries <paramref name="perGpuOverheadGb"/> of buffers of its own,
    /// so with an even split over equal cards this is simply their combined memory, and an
    /// uneven tensor split lowers it to whatever fills the tightest card first.
    /// </summary>
    public double CapacityGb(double perGpuOverheadGb)
    {
        if (Unknown) return 0;
        if (Mode == GpuPlanner.ModeNone || Gpus.Count == 1) return (Main ?? Gpus[0]).MemoryGb;

        var o = Math.Max(0, perGpuOverheadGb);
        var spread = double.MaxValue;
        for (var i = 0; i < Gpus.Count; i++)
        {
            if (Shares[i] <= 0) continue;
            spread = Math.Min(spread, Math.Max(0, Gpus[i].MemoryGb - o) / Shares[i]);
        }
        return spread == double.MaxValue ? 0 : spread + o * Gpus.Count;
    }

    /// <summary>"GPU 0 and 1, split by layer in proportion to memory".</summary>
    public string Describe()
    {
        if (Unknown) return string.Empty;
        if (Mode == GpuPlanner.ModeNone || Gpus.Count == 1)
        {
            var single = $"On GPU {(Main ?? Gpus[0]).Index} only ({(Main ?? Gpus[0]).Name}).";
            return SplitNote is null ? single : single + " " + SplitNote;
        }

        var ci = CultureInfo.InvariantCulture;
        var list = GpuPlanner.JoinIndices(Gpus.Select(g => g.Index));
        var how = Mode == GpuPlanner.ModeRow ? "split by rows" : "split by layer";
        var split = CustomSplit
            ? "with tensor split " + string.Join(" / ", Shares.Select(s => (s * 100).ToString("0", ci) + "%"))
            : "in proportion to each card's memory";
        var text = $"Across GPU {list}, {how} {split}.";
        return SplitNote is null ? text : text + " " + SplitNote;
    }
}

/// <summary>Works out a <see cref="GpuPlan"/> from the machine's GPUs and a profile's multi-GPU settings.</summary>
public static class GpuPlanner
{
    public const string ModeLayer = "layer";
    public const string ModeRow = "row";
    public const string ModeNone = "none";

    public static GpuPlan Plan(IReadOnlyList<RigGpu> rig, ModelConfig cfg)
    {
        var mode = NormalizeMode(cfg.SplitMode);
        if (rig.Count == 0)
            return new GpuPlan(Array.Empty<RigGpu>(), Array.Empty<double>(), mode, null, false);

        var ci0 = CultureInfo.InvariantCulture;
        var notes = new List<string>();
        var wanted = ParseDevices(cfg.GpuDevices);
        var used = wanted.Count == 0
            ? rig.OrderBy(g => g.Index).ToList()
            : rig.Where(g => wanted.Contains(g.Index)).OrderBy(g => g.Index).ToList();
        if (used.Count == 0)
        {
            used = rig.OrderBy(g => g.Index).ToList();
            notes.Add($"None of the chosen GPUs ({JoinIndices(wanted)}) were found; the estimate uses every GPU.");
        }

        var main = used.FirstOrDefault(g => g.Index == cfg.MainGpu);
        if (main is null && cfg.MainGpu >= 0)
            notes.Add($"Main GPU {cfg.MainGpu.ToString(ci0)} isn't one of the GPUs this profile uses, so llama-server " +
                      $"uses GPU {used[0].Index.ToString(ci0)} as the main GPU.");
        main ??= used[0];

        var typedMode = (cfg.SplitMode ?? string.Empty).Trim();
        if (typedMode.Length > 0 && !string.Equals(typedMode, mode, StringComparison.OrdinalIgnoreCase))
            notes.Add($"Split mode \"{typedMode}\" isn't layer, row or none, so it is left out and llama-server splits by layer.");

        string? Notes() => notes.Count == 0 ? null : string.Join(" ", notes);

        if (mode == ModeNone || used.Count == 1)
            return new GpuPlan(used, used.Select(g => ReferenceEquals(g, main) ? 1d : 0d).ToList(), mode, main, false, Notes());

        var custom = ParseSplit(cfg.TensorSplit);
        if (custom is not null && custom.Count != used.Count)
        {
            // llama.cpp reads -ts per device in use: missing entries are 0 (no layers on that GPU)
            // and extra ones are ignored. Mirror that instead of guessing a different split.
            var ci = CultureInfo.InvariantCulture;
            notes.Add(custom.Count < used.Count
                ? $"The tensor split has {custom.Count.ToString(ci)} value(s) for {used.Count.ToString(ci)} GPUs; llama-server gives the rest no layers."
                : $"The tensor split has {custom.Count.ToString(ci)} values for {used.Count.ToString(ci)} GPUs; llama-server ignores the extra ones.");
            custom = custom.Concat(Enumerable.Repeat(0d, Math.Max(0, used.Count - custom.Count))).Take(used.Count).ToList();
            if (custom.Sum() <= 0) custom = null; // all zero: llama.cpp falls back to its default split
        }

        IReadOnlyList<double> shares;
        var isCustom = custom is not null;
        if (isCustom)
        {
            var sum = custom!.Sum();
            shares = custom!.Select(v => v / sum).ToList();
        }
        else
        {
            // llama.cpp's own default: split in proportion to each device's free memory.
            var sum = used.Sum(g => g.MemoryGb);
            shares = used.Select(g => sum > 0 ? g.MemoryGb / sum : 1d / used.Count).ToList();
        }

        return new GpuPlan(used, shares, mode, main, isCustom, Notes());
    }

    /// <summary>"" and "layer" mean layer split (llama.cpp's default); anything else unknown is treated the same.</summary>
    public static string NormalizeMode(string? mode) => (mode ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        ModeRow => ModeRow,
        ModeNone => ModeNone,
        _ => ModeLayer
    };

    /// <summary>Distinct GPU numbers from "0,1" / "0 2" / "1;3", in ascending order. Empty = every GPU.</summary>
    public static IReadOnlyList<int> ParseDevices(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return Array.Empty<int>();
        var list = new SortedSet<int>();
        foreach (var part in text.Split(new[] { ',', ' ', ';' }, StringSplitOptions.RemoveEmptyEntries))
            if (int.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i) && i >= 0)
                list.Add(i);
        return list.ToList();
    }

    /// <summary>Positive proportions from "3,1" / "60 40", or null when blank or not valid.</summary>
    public static IReadOnlyList<double>? ParseSplit(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var values = new List<double>();
        foreach (var part in text.Split(new[] { ',', ' ', ';', '/' }, StringSplitOptions.RemoveEmptyEntries))
        {
            // IsFinite: "Infinity" and "1e400" parse (to +Infinity) and would turn every share into NaN.
            if (!double.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) || v < 0 || !double.IsFinite(v))
                return null;
            values.Add(v);
        }
        var sum = values.Sum();
        return values.Count > 0 && sum > 0 && double.IsFinite(sum) ? values : null;
    }

    /// <summary>The tensor split as llama.cpp wants it ("3,1"), or null when blank or not valid.</summary>
    public static string? FormatSplit(string? text)
        => ParseSplit(text) is { } values
            ? string.Join(",", values.Select(v => v.ToString("0.###", CultureInfo.InvariantCulture)))
            : null;

    /// <summary>"0", "0 and 1", "0, 1, 2 and 3".</summary>
    public static string JoinIndices(IEnumerable<int> indices)
    {
        var items = indices.Select(i => i.ToString(CultureInfo.InvariantCulture)).ToList();
        return items.Count switch
        {
            0 => string.Empty,
            1 => items[0],
            _ => string.Join(", ", items.Take(items.Count - 1)) + " and " + items[^1]
        };
    }
}
