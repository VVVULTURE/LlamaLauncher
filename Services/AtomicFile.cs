using System;
using System.IO;
using System.Runtime.InteropServices;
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
    /// previous version is copied there first, itself atomically, so the backup is either the
    /// complete previous version or the backup that was there before (best effort; a failed
    /// backup never blocks the write).
    /// </summary>
    public static void WriteAllText(string path, string contents, string? backupPath = null)
        => WriteAllText(path, contents, backupPath, out _);

    /// <summary>
    /// <see cref="WriteAllText(string, string, string?)"/>, reporting why the backup could not be
    /// made in <paramref name="backupError"/> (null when it was made, or none was asked for), so
    /// the caller can say so instead of implying a backup exists.
    /// </summary>
    public static void WriteAllText(string path, string contents, string? backupPath, out string? backupError)
    {
        backupError = null;
        var fullPath = Path.GetFullPath(path);
        var dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        if (backupPath is not null && File.Exists(fullPath))
        {
            try { Copy(fullPath, backupPath, overwrite: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The backup is a convenience; the real write below still happens.
                backupError = ex.Message;
            }
        }

        var tempPath = TempPathFor(fullPath);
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
            FlushDirectory(dir);
        }
        catch
        {
            TryDelete(tempPath);
            throw;
        }
    }

    /// <summary>
    /// Copies <paramref name="source"/> to <paramref name="destination"/> through a temporary
    /// file and a rename, so a crash mid-copy never leaves a truncated destination (which a
    /// later "only back up once" check would then keep forever).
    /// </summary>
    public static void Copy(string source, string destination, bool overwrite)
    {
        var fullDest = Path.GetFullPath(destination);
        if (!overwrite && File.Exists(fullDest))
            throw new IOException($"The file '{fullDest}' already exists.");

        var dir = Path.GetDirectoryName(fullDest);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var tempPath = TempPathFor(fullDest);
        try
        {
            using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var output = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                input.CopyTo(output);
                output.Flush(flushToDisk: true);
            }

            File.Move(tempPath, fullDest, overwrite);
            FlushDirectory(dir);
        }
        catch
        {
            TryDelete(tempPath);
            throw;
        }
    }

    // Same folder as the target so the final move is a rename, not a cross-volume copy.
    private static string TempPathFor(string fullPath)
        => Path.Combine(Path.GetDirectoryName(fullPath) ?? string.Empty,
            "." + Path.GetFileName(fullPath) + "." + Guid.NewGuid().ToString("N") + ".tmp");

    /// <summary>
    /// On Linux and macOS a rename is only durable once the folder itself is flushed; without
    /// this a power cut shortly after the write can lose a newly created file. Windows (NTFS
    /// journals the rename) needs nothing. Best effort: failures are ignored.
    /// </summary>
    private static void FlushDirectory(string? dir)
    {
        if (string.IsNullOrEmpty(dir) || OperatingSystem.IsWindows()) return;
        try
        {
            var fd = Open(dir, 0 /* O_RDONLY */);
            if (fd < 0) return;
            try { _ = FSync(fd); }
            finally { _ = Close(fd); }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or MarshalDirectiveException)
        {
            // No libc to call; the file itself was already flushed.
        }
    }

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int Open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    [DllImport("libc", EntryPoint = "fsync", SetLastError = true)]
    private static extern int FSync(int fd);

    [DllImport("libc", EntryPoint = "close", SetLastError = true)]
    private static extern int Close(int fd);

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
