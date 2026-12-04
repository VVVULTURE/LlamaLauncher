using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace LlamaLauncher.Services;

/// <summary>One NVIDIA RTX card and memory size, as offered in Setup.</summary>
/// <param name="Id">Stable key saved in the config, such as "rtx-4060-ti-16gb".</param>
/// <param name="Series">The group it is listed under, such as "GeForce RTX 40 series".</param>
/// <param name="Name">The card's name without the memory size, such as "RTX 4060 Ti".</param>
/// <param name="MemoryGb">Memory on the card, in GB (GiB, as nvidia-smi and the estimates use).</param>
public sealed record GpuCard(string Id, string Series, string Name, double MemoryGb)
{
    /// <summary>"RTX 4060 Ti · 16 GB". Also what a ComboBox shows for the item.</summary>
    public string DisplayName => Name + " · " + MemoryGb.ToString("0", CultureInfo.InvariantCulture) + " GB";

    public override string ToString() => DisplayName;
}

/// <summary>
/// Every NVIDIA RTX card (GeForce desktop and laptop, and the professional RTX lines) with
/// each memory size it was sold in. Setup offers these so fit checks use the right card
/// size even when nvidia-smi can't read it. Cards that are not listed (such as future
/// releases) can be entered by memory size instead.
/// </summary>
public static class GpuCatalog
{
    /// <summary>Saved when Setup is left on "Detect automatically".</summary>
    public const string AutoId = "";

    /// <summary>Saved when the memory size is typed in rather than picked from the list.</summary>
    public const string CustomId = "custom";

    private const string Gf50 = "GeForce RTX 50 series";
    private const string Gf50L = "GeForce RTX 50 series laptop";
    private const string Gf40 = "GeForce RTX 40 series";
    private const string Gf40L = "GeForce RTX 40 series laptop";
    private const string Gf30 = "GeForce RTX 30 series";
    private const string Gf30L = "GeForce RTX 30 series laptop";
    private const string Gf20 = "GeForce RTX 20 series";
    private const string Gf20L = "GeForce RTX 20 series laptop";
    private const string ProBw = "RTX PRO Blackwell";
    private const string ProBwL = "RTX PRO Blackwell laptop";
    private const string Ada = "RTX Ada Generation";
    private const string AdaL = "RTX Ada Generation laptop";
    private const string Amp = "RTX A series (Ampere)";
    private const string AmpL = "RTX A series laptop";
    private const string Quadro = "Quadro RTX (Turing)";
    private const string QuadroL = "Quadro RTX laptop";

    /// <summary>The series headings in the order Setup lists them (newest first).</summary>
    public static IReadOnlyList<string> Series { get; } = new[]
    {
        Gf50, Gf50L, Gf40, Gf40L, Gf30, Gf30L, Gf20, Gf20L,
        ProBw, ProBwL, Ada, AdaL, Amp, AmpL, Quadro, QuadroL
    };

    /// <summary>Every card, grouped by <see cref="Series"/> and ordered by tier within each.</summary>
    public static IReadOnlyList<GpuCard> All { get; } = Build(new (string Series, string Name, double Gb)[]
    {
        // ---- GeForce RTX 50 (Blackwell) ----
        (Gf50, "RTX 5050", 8),
        (Gf50, "RTX 5060", 8),
        (Gf50, "RTX 5060 Ti", 8),
        (Gf50, "RTX 5060 Ti", 16),
        (Gf50, "RTX 5070", 12),
        (Gf50, "RTX 5070 Ti", 16),
        (Gf50, "RTX 5080", 16),
        (Gf50, "RTX 5090 D v2", 24),
        (Gf50, "RTX 5090 D", 32),
        (Gf50, "RTX 5090", 32),

        (Gf50L, "RTX 5050 Laptop", 8),
        (Gf50L, "RTX 5060 Laptop", 8),
        (Gf50L, "RTX 5070 Laptop", 8),
        (Gf50L, "RTX 5070 Ti Laptop", 12),
        (Gf50L, "RTX 5080 Laptop", 16),
        (Gf50L, "RTX 5090 Laptop", 24),

        // ---- GeForce RTX 40 (Ada Lovelace) ----
        (Gf40, "RTX 4060", 8),
        (Gf40, "RTX 4060 Ti", 8),
        (Gf40, "RTX 4060 Ti", 16),
        (Gf40, "RTX 4070", 12),
        (Gf40, "RTX 4070 Super", 12),
        (Gf40, "RTX 4070 Ti", 12),
        (Gf40, "RTX 4070 Ti Super", 16),
        (Gf40, "RTX 4080", 16),
        (Gf40, "RTX 4080 Super", 16),
        (Gf40, "RTX 4090 D", 24),
        (Gf40, "RTX 4090", 24),

        (Gf40L, "RTX 4050 Laptop", 6),
        (Gf40L, "RTX 4060 Laptop", 8),
        (Gf40L, "RTX 4070 Laptop", 8),
        (Gf40L, "RTX 4080 Laptop", 12),
        (Gf40L, "RTX 4090 Laptop", 16),

        // ---- GeForce RTX 30 (Ampere) ----
        (Gf30, "RTX 3050", 6),
        (Gf30, "RTX 3050", 8),
        (Gf30, "RTX 3060", 8),
        (Gf30, "RTX 3060", 12),
        (Gf30, "RTX 3060 Ti", 8),
        (Gf30, "RTX 3070", 8),
        (Gf30, "RTX 3070 Ti", 8),
        (Gf30, "RTX 3080", 10),
        (Gf30, "RTX 3080", 12),
        (Gf30, "RTX 3080 Ti", 12),
        (Gf30, "RTX 3090", 24),
        (Gf30, "RTX 3090 Ti", 24),

        (Gf30L, "RTX 3050 Laptop", 4),
        (Gf30L, "RTX 3050 Laptop", 6),
        (Gf30L, "RTX 3050 Ti Laptop", 4),
        (Gf30L, "RTX 3060 Laptop", 6),
        (Gf30L, "RTX 3070 Laptop", 8),
        (Gf30L, "RTX 3070 Ti Laptop", 8),
        (Gf30L, "RTX 3080 Laptop", 8),
        (Gf30L, "RTX 3080 Laptop", 16),
        (Gf30L, "RTX 3080 Ti Laptop", 16),

        // ---- GeForce RTX 20 (Turing) ----
        (Gf20, "RTX 2060", 6),
        (Gf20, "RTX 2060", 12),
        (Gf20, "RTX 2060 Super", 8),
        (Gf20, "RTX 2070", 8),
        (Gf20, "RTX 2070 Super", 8),
        (Gf20, "RTX 2080", 8),
        (Gf20, "RTX 2080 Super", 8),
        (Gf20, "RTX 2080 Ti", 11),
        (Gf20, "TITAN RTX", 24),

        (Gf20L, "RTX 2050 Laptop", 4),
        (Gf20L, "RTX 2060 Laptop", 6),
        (Gf20L, "RTX 2070 Laptop", 8),
        (Gf20L, "RTX 2070 Super Laptop", 8),
        (Gf20L, "RTX 2080 Laptop", 8),
        (Gf20L, "RTX 2080 Super Laptop", 8),

        // ---- RTX PRO Blackwell ----
        (ProBw, "RTX PRO 2000 Blackwell", 16),
        (ProBw, "RTX PRO 4000 Blackwell SFF", 24),
        (ProBw, "RTX PRO 4000 Blackwell", 24),
        (ProBw, "RTX PRO 4500 Blackwell", 32),
        (ProBw, "RTX PRO 5000 Blackwell", 48),
        (ProBw, "RTX PRO 5000 Blackwell", 72),
        (ProBw, "RTX PRO 5500 Blackwell", 84),
        (ProBw, "RTX PRO 6000 Blackwell Max-Q", 96),
        (ProBw, "RTX PRO 6000 Blackwell", 96),
        (ProBw, "RTX PRO 6000 Blackwell Server", 96),

        (ProBwL, "RTX PRO 500 Blackwell Laptop", 6),
        (ProBwL, "RTX PRO 1000 Blackwell Laptop", 8),
        (ProBwL, "RTX PRO 2000 Blackwell Laptop", 8),
        (ProBwL, "RTX PRO 3000 Blackwell Laptop", 12),
        (ProBwL, "RTX PRO 4000 Blackwell Laptop", 16),
        (ProBwL, "RTX PRO 5000 Blackwell Laptop", 24),

        // ---- RTX Ada Generation ----
        (Ada, "RTX 2000 Ada", 16),
        (Ada, "RTX 2000E Ada", 16),
        (Ada, "RTX 4000 SFF Ada", 20),
        (Ada, "RTX 4000 Ada", 20),
        (Ada, "RTX 4500 Ada", 24),
        (Ada, "RTX 5000 Ada", 32),
        (Ada, "RTX 5880 Ada", 48),
        (Ada, "RTX 6000 Ada", 48),

        (AdaL, "RTX 500 Ada Laptop", 4),
        (AdaL, "RTX 1000 Ada Laptop", 6),
        (AdaL, "RTX 2000 Ada Laptop", 8),
        (AdaL, "RTX 3000 Ada Laptop", 8),
        (AdaL, "RTX 3500 Ada Laptop", 12),
        (AdaL, "RTX 4000 Ada Laptop", 12),
        (AdaL, "RTX 5000 Ada Laptop", 16),

        // ---- RTX A series (Ampere) ----
        (Amp, "RTX A400", 4),
        (Amp, "RTX A1000", 8),
        (Amp, "RTX A2000", 6),
        (Amp, "RTX A2000", 12),
        (Amp, "RTX A4000", 16),
        (Amp, "RTX A4500", 20),
        (Amp, "RTX A5000", 24),
        (Amp, "RTX A5500", 24),
        (Amp, "RTX A6000", 48),

        (AmpL, "RTX A500 Laptop", 4),
        (AmpL, "RTX A1000 Laptop", 4),
        (AmpL, "RTX A1000 Laptop", 6),
        (AmpL, "RTX A2000 Laptop", 4),
        (AmpL, "RTX A2000 Laptop", 8),
        (AmpL, "RTX A3000 Laptop", 6),
        (AmpL, "RTX A3000 Laptop", 12),
        (AmpL, "RTX A4000 Laptop", 8),
        (AmpL, "RTX A4500 Laptop", 16),
        (AmpL, "RTX A5000 Laptop", 16),
        (AmpL, "RTX A5500 Laptop", 16),

        // ---- Quadro RTX (Turing) ----
        (Quadro, "Quadro RTX 4000", 8),
        (Quadro, "Quadro RTX 5000", 16),
        (Quadro, "Quadro RTX 6000", 24),
        (Quadro, "Quadro RTX 8000", 48),

        (QuadroL, "Quadro RTX 3000 Laptop", 6),
        (QuadroL, "Quadro RTX 4000 Laptop", 8),
        (QuadroL, "Quadro RTX 5000 Laptop", 16),
    });

    private static readonly Dictionary<string, GpuCard> ById =
        All.ToDictionary(c => c.Id, StringComparer.OrdinalIgnoreCase);

    /// <summary>The cards listed under one series heading.</summary>
    public static IReadOnlyList<GpuCard> InSeries(string series)
        => All.Where(c => string.Equals(c.Series, series, StringComparison.Ordinal)).ToList();

    /// <summary>The card saved under <paramref name="id"/>, or null for auto, custom or an unknown id.</summary>
    public static GpuCard? Find(string? id)
        => !string.IsNullOrWhiteSpace(id) && ById.TryGetValue(id, out var card) ? card : null;

    /// <summary>
    /// The listed card that best matches what nvidia-smi reports, such as
    /// "NVIDIA GeForce RTX 4060 Ti" with 15.9 GB. Returns null when the name isn't listed.
    /// </summary>
    public static GpuCard? Match(string? nvidiaSmiName, double totalGb)
    {
        if (string.IsNullOrWhiteSpace(nvidiaSmiName)) return null;

        var key = NameKey(nvidiaSmiName);
        var candidates = All.Where(c => NameKey(c.Name) == key).ToList();

        // Some laptop-only chips (RTX 2050, for one) report without "Laptop GPU", so a name
        // without "laptop" may match a listed laptop card. Only that way round: a name that
        // does say "Laptop" must never resolve to the desktop card of the same number.
        if (candidates.Count == 0 && !key.Contains("laptop", StringComparison.Ordinal))
        {
            candidates = All.Where(c =>
            {
                var cardKey = NameKey(c.Name);
                return cardKey.Contains("laptop", StringComparison.Ordinal)
                       && cardKey.Replace("laptop", string.Empty, StringComparison.Ordinal) == key;
            }).ToList();
        }

        if (candidates.Count == 0) return null;
        if (totalGb <= 0) return candidates[0];

        // nvidia-smi reports slightly less than the nominal size (16311 MiB on a 16 GB card).
        var best = candidates.OrderBy(c => Math.Abs(c.MemoryGb - totalGb)).First();
        return Math.Abs(best.MemoryGb - totalGb) <= 1.5 ? best : null;
    }

    /// <summary>
    /// Lower-case name with the vendor words, "Generation", "Edition", memory sizes,
    /// spaces and punctuation removed, so "NVIDIA RTX 6000 Ada Generation" and
    /// "RTX 6000 Ada" compare equal.
    /// </summary>
    internal static string NameKey(string name)
    {
        var s = name.ToLowerInvariant();
        s = Regex.Replace(s, @"\b\d+\s*gb\b", " ");
        foreach (var word in new[]
                 {
                     "nvidia", "geforce", "workstation edition", "server edition", "edition",
                     "generation", "laptop gpu", "with max-q design"
                 })
        {
            s = s.Replace(word, word == "laptop gpu" ? " laptop " : word == "server edition" ? " server " : " ",
                          StringComparison.Ordinal);
        }

        var sb = new StringBuilder(s.Length);
        foreach (var ch in s)
            if (char.IsLetterOrDigit(ch)) sb.Append(ch);
        return sb.ToString();
    }

    private static IReadOnlyList<GpuCard> Build((string Series, string Name, double Gb)[] rows)
    {
        var list = new List<GpuCard>(rows.Length);
        foreach (var (series, name, gb) in rows)
        {
            var slug = Regex.Replace(name.ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
            var id = slug + "-" + gb.ToString("0", CultureInfo.InvariantCulture) + "gb";
            list.Add(new GpuCard(id, series, name, gb));
        }
        return list;
    }
}
