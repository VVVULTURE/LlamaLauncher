using System.IO;

namespace LlamaLauncher.Services;

/// <summary>Enumerates loadable .gguf models in a folder.</summary>
public sealed class ModelScanner
{
    public IReadOnlyList<string> Scan(string folder)
    {
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
            return Array.Empty<string>();

        // Case-insensitive on every OS: on Linux/macOS a "Model.GGUF" would otherwise be missed.
        var options = new EnumerationOptions
        {
            MatchCasing = MatchCasing.CaseInsensitive,
            RecurseSubdirectories = false,
            IgnoreInaccessible = true,
            AttributesToSkip = 0 // same as the SearchOption overload: hidden files are listed too
        };

        return Directory
            .EnumerateFiles(folder, "*.gguf", options)
            .Select(Path.GetFileName)
            .Where(name => !string.IsNullOrEmpty(name))
            .Select(name => name!)
            // Skip vision projectors; they are not loadable base models. Most are named
            // "mmproj-<model>.gguf", but some repos use "<model>-mmproj-f16.gguf".
            .Where(name => !IsProjectorFile(folder, name))
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>True for a vision projector file name (contains "mmproj" anywhere, any case).</summary>
    public static bool IsMmProj(string fileName)
        => fileName.Contains("mmproj", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether a file named like a projector really is one. Projectors are CLIP models with no
    /// language-model layers, so the GGUF reader finds no layer count in them; a real model that
    /// happens to have "mmproj" in its name does have one and is kept in the list.
    /// </summary>
    internal static bool IsProjectorFile(string folder, string fileName)
    {
        if (!IsMmProj(fileName)) return false;
        var info = GgufInfoReader.Get(Path.Combine(folder, fileName));
        return info is null || string.Equals(info.Architecture, "clip", StringComparison.OrdinalIgnoreCase);
    }
}
