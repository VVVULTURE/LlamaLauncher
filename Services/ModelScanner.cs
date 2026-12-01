using System.IO;

namespace LlamaLauncher.Services;

/// <summary>Enumerates loadable .gguf models in a folder.</summary>
public sealed class ModelScanner
{
    public IReadOnlyList<string> Scan(string folder)
    {
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
            return Array.Empty<string>();

        return Directory
            .EnumerateFiles(folder, "*.gguf", SearchOption.TopDirectoryOnly)
            .Select(Path.GetFileName)
            .Where(name => !string.IsNullOrEmpty(name))
            .Select(name => name!)
            // Skip vision projectors; they are not loadable base models. Most are named
            // "mmproj-<model>.gguf", but some repos use "<model>-mmproj-f16.gguf".
            .Where(name => !IsMmProj(name))
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>True for a vision projector file name (contains "mmproj" anywhere, any case).</summary>
    public static bool IsMmProj(string fileName)
        => fileName.Contains("mmproj", StringComparison.OrdinalIgnoreCase);
}
