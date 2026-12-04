using System.Diagnostics;
using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace LlamaLauncher.Services;

/// <summary>How this copy of LlamaLauncher was installed, which decides how it upgrades.</summary>
public enum InstallKind
{
    /// <summary>A dev build or an unrecognized layout: the release page is opened instead.</summary>
    Unknown,
    /// <summary>Installed by the Inno Setup installer (an unins000.exe sits next to the exe).</summary>
    WindowsInstaller,
    /// <summary>The single-file portable exe.</summary>
    WindowsPortable,
    /// <summary>Installed from the .deb into /opt/llama-launcher.</summary>
    LinuxDeb,
    /// <summary>Extracted from the portable .tar.gz.</summary>
    LinuxTarball
}

/// <summary>One downloadable file attached to a GitHub release.</summary>
public sealed record ReleaseAsset(string Name, string DownloadUrl, long Size, string? Sha256);

/// <summary>The parts of a GitHub release the updater needs.</summary>
public sealed record ReleaseInfo(
    Version Version, string Tag, string Name, string HtmlUrl, string Notes,
    IReadOnlyList<ReleaseAsset> Assets);

/// <summary>Outcome of an update check.</summary>
public sealed record UpdateCheckResult(
    bool IsNewer, Version Current, ReleaseInfo? Latest, ReleaseAsset? Asset,
    InstallKind Kind, string Message);

/// <summary>What happened when an upgrade was started.</summary>
/// <param name="ExitApp">True when the app must now close so the upgrade can finish.</param>
public readonly record struct UpgradeStart(bool Started, bool ExitApp, string Message);

/// <summary>
/// Checks GitHub for a newer LlamaLauncher release, downloads the file that matches how
/// this copy was installed, and starts the upgrade:
/// <list type="bullet">
/// <item>Windows installer: runs the new setup silently into the same folder, then it relaunches the app.</item>
/// <item>Windows portable exe: swaps the exe in place (a running exe can be renamed) and relaunches.</item>
/// <item>Linux .deb: installs it with pkexec (graphical password prompt), then relaunches.</item>
/// <item>Linux tarball: unpacks next to the current folder, keeps your config, and swaps folders after exit.</item>
/// </list>
/// Only release files from GitHub over HTTPS are used, and each download is checked
/// against the size (and SHA-256, when GitHub publishes one) the release API reports.
/// </summary>
public sealed class UpdateService
{
    public const string Repository = "theJaraxleNUKE/LlamaLauncher";
    public static readonly string ReleasesPage = $"https://github.com/{Repository}/releases";
    private static readonly string LatestReleaseApi = $"https://api.github.com/repos/{Repository}/releases/latest";

    private const string ConfigFileName = "llama-models.json";
    private const string OldExeSuffix = ".old";
    private const string NewExeSuffix = ".new";

    private static readonly HttpClient Http = CreateClient();

    // ---- Versions ----------------------------------------------------------

    /// <summary>The running app's version, from the build's -p:Version (e.g. 1.6.0).</summary>
    public static Version CurrentVersion
    {
        get
        {
            var asm = Assembly.GetEntryAssembly() ?? typeof(UpdateService).Assembly;
            var info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (info is not null && TryParseVersion(info, out var v)) return v;
            return Normalize(asm.GetName().Version ?? new Version(0, 0, 0));
        }
    }

    /// <summary>
    /// True for a local/dev build: one built without -p:Version, which keeps the csproj's
    /// placeholder 1.0.0. Every published release is newer than that, so an automatic check
    /// would always announce an "update" for a build that isn't a release at all.
    /// </summary>
    public static bool IsDevBuild => CurrentVersion == new Version(1, 0, 0);

    /// <summary>
    /// Parses "v1.6", "1.6.2", "1.6.0+abc123" or "1.7-beta" into a three-part version
    /// (build metadata and pre-release labels are ignored).
    /// </summary>
    public static bool TryParseVersion(string? text, out Version version)
    {
        version = new Version(0, 0, 0);
        if (string.IsNullOrWhiteSpace(text)) return false;

        var s = text.Trim();
        if (s.StartsWith('v') || s.StartsWith('V')) s = s[1..];
        var cut = s.IndexOfAny(['+', '-', ' ']);
        if (cut >= 0) s = s[..cut];
        if (!s.Contains('.')) s += ".0";

        if (!Version.TryParse(s, out var parsed)) return false;
        version = Normalize(parsed);
        return true;
    }

    private static Version Normalize(Version v)
        => new(v.Major, Math.Max(v.Minor, 0), Math.Max(v.Build, 0));

    /// <summary>Formats a version the way release tags are written: 1.6 or 1.6.2.</summary>
    public static string Display(Version v) => v.Build > 0 ? $"{v.Major}.{v.Minor}.{v.Build}" : $"{v.Major}.{v.Minor}";

    // ---- Release parsing ---------------------------------------------------

    /// <summary>Reads a GitHub "release" JSON object. Returns null if it isn't a usable release.</summary>
    public static ReleaseInfo? ParseRelease(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (Bool(root, "draft") || Bool(root, "prerelease")) return null;

            var tag = Str(root, "tag_name");
            if (!TryParseVersion(tag, out var version)) return null;

            var assets = new List<ReleaseAsset>();
            if (root.TryGetProperty("assets", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var a in arr.EnumerateArray())
                {
                    var name = Str(a, "name");
                    var url = Str(a, "browser_download_url");
                    if (name.Length == 0 || !IsTrustedDownload(url)) continue;

                    var size = a.TryGetProperty("size", out var sz) && sz.TryGetInt64(out var n) ? n : 0;
                    var digest = Str(a, "digest"); // "sha256:<hex>" on current GitHub
                    var sha = digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)
                        ? digest["sha256:".Length..].ToLowerInvariant()
                        : null;
                    assets.Add(new ReleaseAsset(name, url, size, sha));
                }
            }

            return new ReleaseInfo(version, tag, Str(root, "name"), Str(root, "html_url"),
                                   Str(root, "body"), assets);
        }
        catch (JsonException)
        {
            return null;
        }

        static string Str(JsonElement e, string p)
            => e.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
        static bool Bool(JsonElement e, string p)
            => e.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.True;
    }

    /// <summary>Release files must come from GitHub over HTTPS.</summary>
    private static bool IsTrustedDownload(string url)
        => Uri.TryCreate(url, UriKind.Absolute, out var u) &&
           u.Scheme == Uri.UriSchemeHttps &&
           (u.Host == "github.com" || u.Host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase));

    // ---- Install type and asset choice ------------------------------------

    /// <summary>Works out how the running copy was installed.</summary>
    public static InstallKind DetectInstallKind()
        => DetectInstallKind(Environment.ProcessPath, AppContext.BaseDirectory,
                             OperatingSystem.IsWindows(), IsSingleFile());

    /// <summary>Testable core of <see cref="DetectInstallKind()"/>.</summary>
    public static InstallKind DetectInstallKind(string? processPath, string baseDir, bool isWindows, bool isSingleFile)
    {
        if (string.IsNullOrEmpty(processPath)) return InstallKind.Unknown;
        var exeName = Path.GetFileNameWithoutExtension(processPath);
        if (!exeName.Equals("LlamaLauncher", StringComparison.OrdinalIgnoreCase))
            return InstallKind.Unknown; // e.g. running under "dotnet LlamaLauncher.dll"

        if (isWindows)
        {
            if (File.Exists(Path.Combine(baseDir, "unins000.exe"))) return InstallKind.WindowsInstaller;
            if (isSingleFile) return InstallKind.WindowsPortable;
            return InstallKind.Unknown;
        }

        var normalized = processPath.Replace('\\', '/');
        if (normalized.StartsWith("/opt/llama-launcher/", StringComparison.Ordinal)) return InstallKind.LinuxDeb;
        if (File.Exists(Path.Combine(baseDir, "README-run.txt"))) return InstallKind.LinuxTarball;
        return InstallKind.Unknown;
    }

    private static bool IsSingleFile()
    {
        // In a single-file app the managed assembly has no path on disk.
#pragma warning disable IL3000
        return string.IsNullOrEmpty(typeof(UpdateService).Assembly.Location);
#pragma warning restore IL3000
    }

    /// <summary>Chooses the release file that upgrades this kind of install.</summary>
    public static ReleaseAsset? PickAsset(IReadOnlyList<ReleaseAsset> assets, InstallKind kind, Architecture arch)
    {
        var debArch = arch == Architecture.Arm64 ? "arm64" : "amd64";
        var rid = arch == Architecture.Arm64 ? "arm64" : "x64";

        Func<string, bool> match = kind switch
        {
            InstallKind.WindowsInstaller => n => n.EndsWith("-setup.exe", StringComparison.OrdinalIgnoreCase),
            InstallKind.WindowsPortable => n => n.EndsWith($"-win-{rid}-portable.exe", StringComparison.OrdinalIgnoreCase),
            InstallKind.LinuxDeb => n => n.EndsWith($"_{debArch}.deb", StringComparison.OrdinalIgnoreCase),
            InstallKind.LinuxTarball => n => n.EndsWith($"-linux-{rid}.tar.gz", StringComparison.OrdinalIgnoreCase),
            _ => _ => false
        };
        return assets.FirstOrDefault(a => match(a.Name));
    }

    // ---- Check -------------------------------------------------------------

    /// <summary>Asks GitHub for the latest published release and compares it with this build.</summary>
    public async Task<UpdateCheckResult> CheckAsync(CancellationToken ct = default)
    {
        var current = CurrentVersion;
        var kind = DetectInstallKind();
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(20));
            using var response = await Http.GetAsync(LatestReleaseApi, cts.Token).ConfigureAwait(false);
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
                return new UpdateCheckResult(false, current, null, null, kind, "No published releases found.");
            if (!response.IsSuccessStatusCode)
                return new UpdateCheckResult(false, current, null, null, kind,
                    $"Update check failed: GitHub returned {(int)response.StatusCode}.");

            var json = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            var release = ParseRelease(json);
            if (release is null)
                return new UpdateCheckResult(false, current, null, null, kind, "Update check: could not read the latest release.");

            var asset = PickAsset(release.Assets, kind, RuntimeInformation.OSArchitecture);
            var newer = release.Version > current;
            var message = newer
                ? $"LlamaLauncher {Display(release.Version)} is available (you have {Display(current)})."
                : $"LlamaLauncher {Display(current)} is up to date.";
            return new UpdateCheckResult(newer, current, release, asset, kind, message);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException)
        {
            return new UpdateCheckResult(false, current, null, null, kind, $"Update check failed: {ex.Message}");
        }
    }

    // ---- Download ----------------------------------------------------------

    /// <summary>
    /// Downloads <paramref name="asset"/> to a temp folder, reporting progress 0..1, and
    /// verifies its size and SHA-256. Returns the local file path.
    /// </summary>
    public async Task<string> DownloadAsync(ReleaseAsset asset, IProgress<double>? progress, CancellationToken ct = default)
    {
        if (!IsTrustedDownload(asset.DownloadUrl))
            throw new InvalidOperationException("Refusing to download an update from outside GitHub.");

        var dir = Path.Combine(Path.GetTempPath(), "LlamaLauncher-update");
        Directory.CreateDirectory(dir);
        var target = Path.Combine(dir, Path.GetFileName(asset.Name));
        var partial = target + ".part";

        // The shared client has no overall timeout (a large download on a slow line is fine),
        // so a stalled connection is caught here instead: no response headers, or no data,
        // for DownloadStallTimeout cancels the download rather than leaving Upgrade busy forever.
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stall.CancelAfter(DownloadStallTimeout);
        try
        {
            using var response = await Http.GetAsync(asset.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, stall.Token)
                                           .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var total = response.Content.Headers.ContentLength ?? asset.Size;

            // The release lists the asset's size; never write more than that.
            if (asset.Size > 0 && response.Content.Headers.ContentLength is long announced && announced != asset.Size)
                throw new InvalidDataException($"Server announced {announced:N0} bytes; expected {asset.Size:N0}.");

            await using var source = await response.Content.ReadAsStreamAsync(stall.Token).ConfigureAwait(false);
            await using var file = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

            var buffer = new byte[81920];
            long read = 0;
            int n;
            stall.CancelAfter(DownloadStallTimeout);
            while ((n = await source.ReadAsync(buffer, stall.Token).ConfigureAwait(false)) > 0)
            {
                stall.CancelAfter(DownloadStallTimeout); // data arrived: restart the stall timer
                read += n;
                if (asset.Size > 0 && read > asset.Size)
                    throw new InvalidDataException($"Download is larger than the expected {asset.Size:N0} bytes; stopped.");
                await file.WriteAsync(buffer.AsMemory(0, n), stall.Token).ConfigureAwait(false);
                sha.AppendData(buffer, 0, n);
                if (total > 0) progress?.Report((double)read / total);
            }

            if (asset.Size > 0 && read != asset.Size)
                throw new InvalidDataException($"Download was {read:N0} bytes; expected {asset.Size:N0}.");

            var hash = Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
            if (asset.Sha256 is not null && !string.Equals(hash, asset.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Downloaded file failed its SHA-256 check; it was not used.");
        }
        catch (OperationCanceledException) when (stall.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            TryDelete(partial);
            throw new TimeoutException(
                $"The download stalled (no data for {DownloadStallTimeout.TotalSeconds:0} s). Try again, or use Release notes to download it manually.");
        }
        catch
        {
            TryDelete(partial);
            throw;
        }

        File.Move(partial, target, overwrite: true);
        return target;
    }

    /// <summary>How long a download may go without receiving any data before it is abandoned.</summary>
    private static readonly TimeSpan DownloadStallTimeout = TimeSpan.FromSeconds(60);

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception) { /* best effort: a leftover .part is overwritten next time */ }
    }

    // ---- Upgrade -----------------------------------------------------------

    /// <summary>
    /// Why this copy can't replace itself, checked before anything is downloaded, or null.
    /// A portable exe needs to write next to itself, and a Linux tarball install needs the folder
    /// that holds the app folder (the new release is unpacked beside it and swapped in), which
    /// isn't writable for a copy unpacked into /opt or /usr/local.
    /// </summary>
    public static string? SelfUpgradeBlocker(InstallKind kind)
    {
        string? folder = kind switch
        {
            InstallKind.WindowsPortable => Path.GetDirectoryName(Environment.ProcessPath ?? string.Empty),
            InstallKind.LinuxTarball => Path.GetDirectoryName(AppContext.BaseDirectory.TrimEnd('/', '\\')),
            _ => null
        };
        if (folder is null) return null;
        if (folder.Length == 0 || !CanWriteTo(folder))
            return $"LlamaLauncher can't update itself here because {(folder.Length == 0 ? "its folder" : folder)} isn't writable " +
                   "for your account. Download the new version from the release page and replace this copy " +
                   (kind == InstallKind.LinuxTarball ? "(or use the .deb package)." : "by hand.");
        return null;
    }

    /// <summary>True when a file can be created (and removed) in <paramref name="folder"/>.</summary>
    internal static bool CanWriteTo(string folder)
    {
        var probe = Path.Combine(folder, ".llamalauncher-write-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            using (new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose)) { }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
        finally
        {
            try { if (File.Exists(probe)) File.Delete(probe); } catch (Exception) { /* best effort */ }
        }
    }

    /// <summary>
    /// Starts the upgrade from a downloaded file. When the result says ExitApp, the caller
    /// must close the app promptly; the installer or swap script finishes the job and
    /// relaunches the new version.
    /// </summary>
    public async Task<UpgradeStart> StartUpgradeAsync(InstallKind kind, string downloadedFile)
    {
        try
        {
            return kind switch
            {
                InstallKind.WindowsInstaller => StartWindowsInstaller(downloadedFile),
                InstallKind.WindowsPortable => SwapPortableExe(downloadedFile),
                InstallKind.LinuxDeb => await InstallDebAsync(downloadedFile).ConfigureAwait(false),
                InstallKind.LinuxTarball => await StageTarballAsync(downloadedFile).ConfigureAwait(false),
                _ => new UpgradeStart(false, false, "This copy can't upgrade itself; download the new version from the release page.")
            };
        }
        catch (Exception ex)
        {
            return new UpgradeStart(false, false, $"Upgrade failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Windows installer: silent upgrade into the current folder, keeping the per-user or
    /// all-users choice of the existing install. The new installer relaunches the app.
    /// </summary>
    private static UpgradeStart StartWindowsInstaller(string setupExe)
    {
        var installDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var allUsers = installDir.StartsWith(programFiles, StringComparison.OrdinalIgnoreCase);

        var psi = new ProcessStartInfo(setupExe)
        {
            UseShellExecute = true, // lets Windows show the UAC prompt for an all-users install
            Arguments = $"/SILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS " +
                        $"{(allUsers ? "/ALLUSERS" : "/CURRENTUSER")} /DIR=\"{installDir}\""
        };
        Process.Start(psi);
        return new UpgradeStart(true, true,
            "Installer started; LlamaLauncher will close and reopen when the upgrade finishes.");
    }

    /// <summary>
    /// Portable exe: Windows lets a running exe be renamed, so the current one becomes
    /// LlamaLauncher.exe.old, the new one takes its name, and the new one is started.
    /// The new exe is first copied next to the current one as LlamaLauncher.exe.new, so the
    /// only steps taken while the app has no exe under its own name are two renames in one
    /// folder, which don't fail for lack of space the way a copy can. The .old file is deleted
    /// on the next launch (<see cref="CleanupAfterUpgrade"/>).
    /// </summary>
    private static UpgradeStart SwapPortableExe(string newExe)
    {
        var current = Environment.ProcessPath ?? throw new InvalidOperationException("Can't find the running exe.");
        var old = current + OldExeSuffix;
        var staged = current + NewExeSuffix;

        // 1) Copy the new exe beside the current one. A failure here changes nothing.
        try
        {
            File.Copy(newExe, staged, overwrite: true);
        }
        catch
        {
            TryDelete(staged);
            throw;
        }

        // 2) Swap by renaming. A leftover .old from an earlier upgrade is replaced.
        if (File.Exists(old)) File.Delete(old);
        File.Move(current, old);
        try
        {
            File.Move(staged, current);
        }
        catch (Exception ex)
        {
            try
            {
                File.Move(old, current); // put the working exe back
            }
            catch (Exception rollback)
            {
                throw new IOException(
                    $"The new version could not be put in place ({ex.Message}), and the current one could not be " +
                    $"renamed back ({rollback.Message}). Your working copy is {old}: rename it to " +
                    $"{Path.GetFileName(current)} to start LlamaLauncher again.", ex);
            }
            TryDelete(staged);
            throw;
        }

        Process.Start(new ProcessStartInfo(current)
        {
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(current) ?? AppContext.BaseDirectory
        });
        return new UpgradeStart(true, true, "Upgraded; starting the new version.");
    }

    /// <summary>Linux .deb: dpkg -i through pkexec (graphical password prompt), then relaunch.</summary>
    private static async Task<UpgradeStart> InstallDebAsync(string debFile)
    {
        if (!CommandExists("pkexec"))
            return new UpgradeStart(false, false,
                $"pkexec isn't installed. Install the update with:  sudo apt install \"{debFile}\"");

        var psi = new ProcessStartInfo("pkexec") { UseShellExecute = false };
        psi.ArgumentList.Add("dpkg");
        psi.ArgumentList.Add("-i");
        psi.ArgumentList.Add(debFile);
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Could not start pkexec.");
        await proc.WaitForExitAsync().ConfigureAwait(false);

        if (proc.ExitCode != 0)
            return new UpgradeStart(false, false,
                proc.ExitCode is 126 or 127
                    ? "Upgrade cancelled (no administrator password given)."
                    : $"dpkg exited with code {proc.ExitCode}. Try:  sudo apt install \"{debFile}\"");

        StartDetached("/bin/sh", "-c", "sleep 1; exec /usr/bin/llama-launcher >/dev/null 2>&1");
        return new UpgradeStart(true, true, "Upgraded; starting the new version.");
    }

    /// <summary>
    /// Linux tarball: unpacks the new release next to the current folder, copies over your
    /// config and any other files of yours, then a small script swaps the folders once
    /// the app has exited and starts the new version.
    /// </summary>
    private static async Task<UpgradeStart> StageTarballAsync(string tarGz)
    {
        var appDir = AppContext.BaseDirectory.TrimEnd('/');
        var parent = Path.GetDirectoryName(appDir) ?? throw new InvalidOperationException("Can't find the app folder.");
        var staging = appDir + ".update";

        var newDir = await ExtractReleaseTarballAsync(tarGz, staging).ConfigureAwait(false);
        CarryOverUserFiles(appDir, newDir);

        var pid = Environment.ProcessId;
        var script = Path.Combine(parent, ".llamalauncher-upgrade.sh");
        File.WriteAllText(script,
            "#!/bin/sh\n" +
            $"while kill -0 {pid} 2>/dev/null; do sleep 0.5; done\n" +
            $"OLD={Quote(appDir)}\nNEW={Quote(newDir)}\nSTAGE={Quote(staging)}\n" +
            // A .previous left by an interrupted upgrade would make mv put the app folder
            // INSIDE it, and a failed swap would then restore that stale copy instead.
            "rm -rf \"$OLD.previous\"\n" +
            "mv \"$OLD\" \"$OLD.previous\" || exit 1\n" +
            "if mv \"$NEW\" \"$OLD\"; then\n" +
            "  rm -rf \"$OLD.previous\" \"$STAGE\"\n" +
            "else\n" +
            "  mv \"$OLD.previous\" \"$OLD\"\n" +
            "fi\n" +
            "chmod +x \"$OLD/LlamaLauncher\"\n" +
            "cd \"$OLD\" && nohup ./LlamaLauncher >/dev/null 2>&1 &\n" +
            "rm -f \"$0\"\n");

        StartDetached("/bin/sh", script);
        return new UpgradeStart(true, true, "Update unpacked; LlamaLauncher will close and reopen as the new version.");
    }

    /// <summary>
    /// Unpacks a release .tar.gz into <paramref name="staging"/> (emptied first) and returns
    /// the folder that holds the LlamaLauncher executable.
    /// </summary>
    internal static async Task<string> ExtractReleaseTarballAsync(string tarGz, string staging)
    {
        if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
        Directory.CreateDirectory(staging);

        await using (var file = File.OpenRead(tarGz))
        await using (var gz = new GZipStream(file, CompressionMode.Decompress))
            await TarFile.ExtractToDirectoryAsync(gz, staging, overwriteFiles: true).ConfigureAwait(false);

        // The tarball holds one top folder (llama-launcher/); use it if present.
        var entries = Directory.GetFileSystemEntries(staging);
        var newDir = entries.Length == 1 && Directory.Exists(entries[0]) ? entries[0] : staging;
        if (!File.Exists(Path.Combine(newDir, "LlamaLauncher")))
            throw new InvalidDataException("The downloaded archive doesn't contain LlamaLauncher.");
        return newDir;
    }

    /// <summary>
    /// Copies everything from the old app folder that the new release doesn't ship
    /// (templates, presets, notes), plus the config file, which always wins.
    /// </summary>
    internal static void CarryOverUserFiles(string oldDir, string newDir)
    {
        foreach (var entry in Directory.GetFileSystemEntries(oldDir))
        {
            var name = Path.GetFileName(entry);
            var dest = Path.Combine(newDir, name);
            var isConfig = name.Equals(ConfigFileName, StringComparison.OrdinalIgnoreCase);

            if (Directory.Exists(entry))
            {
                if (!Directory.Exists(dest)) CopyDirectory(entry, dest);
            }
            else if (isConfig || !File.Exists(dest))
            {
                File.Copy(entry, dest, overwrite: true);
            }
        }
    }

    private static void CopyDirectory(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var f in Directory.GetFiles(from))
            File.Copy(f, Path.Combine(to, Path.GetFileName(f)), overwrite: false);
        foreach (var d in Directory.GetDirectories(from))
            CopyDirectory(d, Path.Combine(to, Path.GetFileName(d)));
    }

    /// <summary>Removes what a previous upgrade left behind (the renamed portable exe, downloads).</summary>
    public static void CleanupAfterUpgrade()
    {
        try
        {
            var current = Environment.ProcessPath;
            if (current is not null && File.Exists(current + OldExeSuffix))
                File.Delete(current + OldExeSuffix);
            if (current is not null && File.Exists(current + NewExeSuffix))
                File.Delete(current + NewExeSuffix); // an upgrade that stopped before the swap

            var dir = Path.Combine(Path.GetTempPath(), "LlamaLauncher-update");
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Upgrade cleanup skipped: {ex.Message}");
        }
    }

    // ---- Helpers -----------------------------------------------------------

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("LlamaLauncher", Display(CurrentVersion)));
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return client;
    }

    private static string Quote(string s) => "'" + s.Replace("'", "'\\''") + "'";

    private static bool CommandExists(string name)
        => (Environment.GetEnvironmentVariable("PATH") ?? "")
           .Split(':', StringSplitOptions.RemoveEmptyEntries)
           .Any(d => File.Exists(Path.Combine(d, name)));

    private static void StartDetached(string file, params string[] args)
    {
        var psi = new ProcessStartInfo(file) { UseShellExecute = false };
        foreach (var a in args) psi.ArgumentList.Add(a);
        Process.Start(psi);
    }
}
