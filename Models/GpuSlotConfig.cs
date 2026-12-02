namespace LlamaLauncher.Models;

/// <summary>
/// One line of the Setup "Graphics cards" list: a card from the catalog (or a typed-in
/// memory size) and how many of it the machine has. Lines are numbered in order, so the
/// first line's cards are GPU 0, 1, ... as nvidia-smi numbers them.
/// </summary>
public sealed class GpuSlotConfig
{
    /// <summary>A <see cref="Services.GpuCatalog"/> id, or "custom" to use <see cref="CustomMemoryGb"/>.</summary>
    public string CardId { get; set; } = string.Empty;

    /// <summary>Memory per card in GB when <see cref="CardId"/> is "custom".</summary>
    public double CustomMemoryGb { get; set; } = 16;

    /// <summary>How many of this card (1 or more).</summary>
    public int Count { get; set; } = 1;
}
