using System;
using System.IO;
using System.Text;

namespace LlamaLauncher.Services;

/// <summary>
/// Crash-safe text file writes: the new content goes to a temporary file in the same
/// folder, which then replaces the target in one rename. A crash or kill mid-write
/// leaves either the old file or the new one on disk, never a truncated mix.
/// </summary>
public static class AtomicFile
{
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    /// <summary>
    /// Writes <paramref name="contents"/> to <paramref name="path"/> atomically.
    /// When <paramref name="backupPath"/> is given and the target already exists, the
    /// previous version is copied there first (best effort; a failed backup never
    /// blocks the write).
    /// </summary>
    public static void WriteAllText(string path, string contents, string? backupPath = null)
    {
        var fullPath = Path.GetFullPath(path);
        var dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        if (backupPath is not null && File.Exists(fullPath))
        {
            try { File.Copy(fullPath, backupPath, overwrite: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The backup is a convenience; the real write below still happens.
            }
        }

        // Same folder as the target so the final move is a rename, not a cross-volume copy.
        var tempPath = Path.Combine(dir ?? string.Empty,
            "." + Path.GetFileName(fullPath) + "." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(stream, Utf8NoBom))
            {
                writer.Write(contents);
                writer.Flush();
                stream.Flush(flushToDisk: true);
            }

            File.Move(tempPath, fullPath, overwrite: true);
        }
        catch
        {
            TryDelete(tempPath);
            throw;
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A stray .tmp file is harmless.
        }
    }
}
