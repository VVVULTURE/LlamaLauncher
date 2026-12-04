#Requires -Version 5.1
<#
.SYNOPSIS
    Sets up a Windows PC for LlamaLauncher: everything it needs except the models.

.DESCRIPTION
    Installs or updates, in this order:

      1. NVIDIA check  - reads the driver and GPUs with nvidia-smi. Drivers are not installed
                         by this script (GeForce, Studio and RTX PRO drivers differ); it tells you
                         when the driver is missing or too old.
      2. Visual C++ 2015-2022 runtime, which llama.cpp's Windows builds need.
      3. llama.cpp     - the prebuilt Windows release (llama-server.exe and the rest) and, for
                         CUDA builds, NVIDIA's CUDA runtime libraries (cudart, cuBLAS) from the
                         same release. No CUDA Toolkit is needed.
      4. Models folder - <InstallDir>\models, left empty.
      5. Agent tools   - Git, Node.js LTS (for the npx MCP servers), .NET 10 SDK (C# LSP and the
                         NuGet MCP server via dnx), OpenCode, and the Roslyn MCP server
                         (roslyn-mcp / roslyn-cli) used by LlamaLauncher's Agent tools panel.

    Optional: Claude Code, the Kilo CLI, LlamaLauncher itself, a firewall rule for llama-server,
    a PATH entry.

    InstallDir defaults to C:\llama, where LlamaLauncher looks for llama-server.exe. Point
    Setup's models folder at <InstallDir>\models (the shipped config leaves it blank).
    Running the script again updates llama.cpp to the newest build and keeps the previous build
    in <InstallDir>\previous-build.

.PARAMETER InstallDir
    Folder for llama-server.exe and its DLLs. Default C:\llama.

.PARAMETER Backend
    Auto (default) picks CUDA 13 or CUDA 12 from what the NVIDIA driver supports, or Vulkan
    when there is no NVIDIA GPU. Cuda13, Cuda12, Vulkan or Cpu force one.

.PARAMETER Channel
    Stable (default): the build llama.cpp marks as its latest release.
    Newest: the newest build, including pre-releases.

.PARAMETER LlamaBuild
    A specific llama.cpp release tag, such as b12359. Overrides -Channel.

.PARAMETER InstallLauncher
    Also download and install the latest LlamaLauncher release (per-user, no admin prompt).

.PARAMETER IncludeClaudeCode
    Also install Claude Code (native installer), which LlamaLauncher can point at the local model.

.PARAMETER IncludeKilo
    Also install the Kilo CLI (npm package @kilocode/cli), which LlamaLauncher can sync.

.PARAMETER SkipAgentTools
    Skip Git, Node.js, the .NET SDK, OpenCode and the Roslyn MCP server.

.PARAMETER OpenFirewall
    Add an inbound allow rule for llama-server's port on Private and Domain networks, so
    other PCs or WSL can reach it. Needs an elevated PowerShell.

.PARAMETER Port
    Port for -OpenFirewall. Default 8080, LlamaLauncher's default.

.PARAMETER AddToPath
    Add InstallDir to your user PATH so llama-server works from any terminal.

.PARAMETER Force
    Reinstall llama.cpp and LlamaLauncher even when already up to date, and stop a running
    llama-server without asking.

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File .\install-prerequisites.ps1

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File .\install-prerequisites.ps1 -InstallLauncher -IncludeClaudeCode -IncludeKilo -AddToPath

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File .\install-prerequisites.ps1 -InstallDir H:\llama -Backend Cuda13 -Channel Newest

.NOTES
    Set the GITHUB_TOKEN environment variable if you hit GitHub's API rate limit
    (60 requests an hour without one; a normal run uses fewer than 10).
#>
[CmdletBinding()]
param(
    [string]$InstallDir = 'C:\llama',

    [ValidateSet('Auto', 'Cuda13', 'Cuda12', 'Vulkan', 'Cpu')]
    [string]$Backend = 'Auto',

    [ValidateSet('Stable', 'Newest')]
    [string]$Channel = 'Stable',

    [string]$LlamaBuild = '',

    [switch]$InstallLauncher,
    [switch]$IncludeClaudeCode,
    [switch]$IncludeKilo,
    [switch]$SkipAgentTools,
    [switch]$OpenFirewall,

    [ValidateRange(1, 65535)]
    [int]$Port = 8080,

    [switch]$AddToPath,
    [switch]$Force
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'   # Invoke-WebRequest is many times faster without the progress bar
[Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
Add-Type -AssemblyName System.IO.Compression.FileSystem

$LlamaRepoApi = 'https://api.github.com/repos/ggml-org/llama.cpp/releases'
$LauncherRepoApi = 'https://api.github.com/repos/theJaraxleNUKE/LlamaLauncher/releases'
$LauncherAppId = '{8F1E2A44-3B9C-4D77-9E21-5C6A7B8D9E01}'   # AppId in installer/windows/LlamaLauncher.iss
$UserAgent = 'LlamaLauncher-setup'

$script:Results = New-Object System.Collections.Generic.List[object]
$script:GitHubHeaders = @{ 'User-Agent' = $UserAgent; 'Accept' = 'application/vnd.github+json' }
if ($env:GITHUB_TOKEN) { $script:GitHubHeaders['Authorization'] = "Bearer $($env:GITHUB_TOKEN)" }

# ---------------------------------------------------------------------------------------------
# Output and bookkeeping
# ---------------------------------------------------------------------------------------------

function Write-Step([string]$Text) { Write-Host ''; Write-Host "==> $Text" -ForegroundColor Cyan }
function Write-Ok([string]$Text) { Write-Host "    $Text" -ForegroundColor Green }
function Write-Note([string]$Text) { Write-Host "    $Text" -ForegroundColor Gray }
function Write-Caution([string]$Text) { Write-Host "    WARNING: $Text" -ForegroundColor Yellow }

function Add-Result([string]$Component, [string]$Status, [string]$Detail = '') {
    $script:Results.Add([pscustomobject]@{ Component = $Component; Status = $Status; Detail = $Detail })
}

# ---------------------------------------------------------------------------------------------
# Helpers
# ---------------------------------------------------------------------------------------------

# Runs a native program and returns its exit code and combined output as text. Windows PowerShell 5.1
# turns stderr lines into errors under ErrorActionPreference=Stop, so that is relaxed for the call.
function Invoke-Native {
    param(
        [Parameter(Mandatory = $true)][string]$FilePath,
        [string[]]$Arguments = @()
    )
    $previous = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    $global:LASTEXITCODE = 0
    try {
        $lines = & $FilePath @Arguments 2>&1 | ForEach-Object { "$_" }
        $code = $LASTEXITCODE
    }
    finally {
        $ErrorActionPreference = $previous
    }
    [pscustomobject]@{ ExitCode = $code; Output = (@($lines) -join [Environment]::NewLine) }
}

function Get-LastLines([string]$Text, [int]$Count = 8) {
    $all = @($Text -split "`r?`n" | Where-Object { $_.Trim() })
    if ($all.Count -le $Count) { return ($all -join [Environment]::NewLine) }
    return ($all[($all.Count - $Count)..($all.Count - 1)] -join [Environment]::NewLine)
}

function Find-Exe([string]$Name) {
    $cmd = Get-Command $Name -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($cmd) { return $cmd.Source }
    return $null
}

function Test-IsAdmin {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = New-Object Security.Principal.WindowsPrincipal($identity)
    return $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

# Re-reads PATH from the registry so tools installed by this script are usable straight away.
function Update-SessionPath {
    $machine = [Environment]::GetEnvironmentVariable('Path', 'Machine')
    $user = [Environment]::GetEnvironmentVariable('Path', 'User')
    $seen = New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)
    $entries = New-Object System.Collections.Generic.List[string]
    foreach ($entry in (("$machine;$user;$env:Path") -split ';')) {
        if (-not $entry) { continue }
        $expanded = [Environment]::ExpandEnvironmentVariables($entry)
        if ($seen.Add($expanded.TrimEnd('\'))) { $entries.Add($expanded) }
    }
    $env:Path = $entries -join ';'
}

# Adds a folder to the user PATH (kept as REG_EXPAND_SZ so %VAR% entries keep working).
function Add-UserPath([string]$Dir) {
    $key = [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey('Environment', $true)
    try {
        $current = [string]$key.GetValue('Path', '', [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames)
        $entries = @($current -split ';' | Where-Object { $_ })
        foreach ($entry in $entries) {
            if ([Environment]::ExpandEnvironmentVariables($entry).TrimEnd('\') -ieq $Dir.TrimEnd('\')) { return $false }
        }
        $key.SetValue('Path', (($entries + $Dir) -join ';'), [Microsoft.Win32.RegistryValueKind]::ExpandString)
    }
    finally {
        $key.Close()
    }
    # Setting any user variable broadcasts WM_SETTINGCHANGE, so new terminals see the new PATH.
    [Environment]::SetEnvironmentVariable('LLAMALAUNCHER_SETUP_TMP', '1', 'User')
    [Environment]::SetEnvironmentVariable('LLAMALAUNCHER_SETUP_TMP', $null, 'User')
    $env:Path = "$env:Path;$Dir"
    return $true
}

function Get-GitHubJson([string]$Uri) {
    try {
        return Invoke-RestMethod -Uri $Uri -Headers $script:GitHubHeaders -UseBasicParsing
    }
    catch {
        $message = $_.Exception.Message
        if ($message -match '403|429|rate limit') {
            $message += ' (GitHub rate limit? Set the GITHUB_TOKEN environment variable and run again.)'
        }
        throw "GitHub request failed for ${Uri}: $message"
    }
}

function Save-Download([string]$Uri, [string]$OutFile) {
    Write-Note "Downloading $([IO.Path]::GetFileName($OutFile))..."
    Invoke-WebRequest -Uri $Uri -OutFile $OutFile -UseBasicParsing -Headers @{ 'User-Agent' = $UserAgent }
}

# Downloads a GitHub release asset and checks its size and, where GitHub publishes one, its SHA-256.
function Save-ReleaseAsset($Asset, [string]$Folder) {
    $file = Join-Path $Folder $Asset.name
    Save-Download $Asset.browser_download_url $file
    $length = (Get-Item -LiteralPath $file).Length
    if ($Asset.size -and $length -ne [long]$Asset.size) {
        throw "Download of $($Asset.name) is incomplete ($length of $($Asset.size) bytes)."
    }
    $digest = $Asset.PSObject.Properties['digest']
    if ($digest -and $digest.Value) {
        $expected = ([string]$digest.Value) -replace '^sha256:', ''
        $actual = (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash
        if ($actual -ne $expected) { throw "SHA-256 mismatch for $($Asset.name): expected $expected, got $actual." }
        Write-Note 'SHA-256 verified.'
    }
    else {
        Write-Note 'No SHA-256 published for this file; size checked only.'
    }
    return $file
}

function Expand-Zip([string]$ZipFile, [string]$Destination) {
    if (Test-Path -LiteralPath $Destination) { Remove-Item -LiteralPath $Destination -Recurse -Force }
    [IO.Compression.ZipFile]::ExtractToDirectory($ZipFile, $Destination)
}

function Install-WingetPackage([string]$Id, [string]$Name) {
    $winget = Find-Exe 'winget.exe'
    if (-not $winget) {
        Write-Caution "winget is not available, so $Name can't be installed automatically. Install 'App Installer' from the Microsoft Store, or install $Name yourself."
        return $false
    }
    Write-Note "Installing $Name with winget ($Id). This can take a few minutes..."
    $result = Invoke-Native $winget @('install', '--id', $Id, '--exact', '--silent',
        '--accept-package-agreements', '--accept-source-agreements', '--disable-interactivity')
    # 0x8A15002B (no newer version) and 0x8A150061 (already installed) both mean we're fine.
    $ok = @(0, -1978335189, -1978335135) -contains $result.ExitCode
    if (-not $ok) {
        Write-Caution "winget failed for $Id (exit code $($result.ExitCode)):"
        Write-Note (Get-LastLines $result.Output)
    }
    Update-SessionPath
    return $ok
}

# ---------------------------------------------------------------------------------------------
# 1. NVIDIA driver and GPUs
# ---------------------------------------------------------------------------------------------

function Get-NvidiaInfo {
    $smi = Find-Exe 'nvidia-smi.exe'
    if (-not $smi -and (Test-Path "$env:SystemRoot\System32\nvidia-smi.exe")) { $smi = "$env:SystemRoot\System32\nvidia-smi.exe" }
    if (-not $smi) { return $null }

    $query = Invoke-Native $smi @('--query-gpu=index,name,driver_version,memory.total', '--format=csv,noheader,nounits')
    if ($query.ExitCode -ne 0) { return $null }

    $gpus = foreach ($line in ($query.Output -split "`r?`n")) {
        $fields = @($line -split ',\s*')
        if ($fields.Count -lt 4) { continue }
        $memory = 0
        [void][int]::TryParse($fields[3].Trim(), [ref]$memory)
        [pscustomobject]@{ Index = $fields[0].Trim(); Name = $fields[1].Trim(); Driver = $fields[2].Trim(); MemoryMiB = $memory }
    }
    $gpus = @($gpus)
    if ($gpus.Count -eq 0) { return $null }

    # The nvidia-smi banner shows the newest CUDA version the driver supports.
    $cudaMajor = 0
    $banner = Invoke-Native $smi @()
    if ($banner.Output -match 'CUDA Version:\s*(\d+)\.\d+') {
        $cudaMajor = [int]$Matches[1]
    }
    else {
        $driverMajor = 0
        [void][int]::TryParse(($gpus[0].Driver -split '\.')[0], [ref]$driverMajor)
        if ($driverMajor -ge 580) { $cudaMajor = 13 } elseif ($driverMajor -ge 525) { $cudaMajor = 12 }
    }
    return [pscustomobject]@{ Path = $smi; Gpus = $gpus; CudaMajor = $cudaMajor }
}

# ---------------------------------------------------------------------------------------------
# 2. Visual C++ runtime
# ---------------------------------------------------------------------------------------------

function Install-VCRedist([string]$Arch) {
    $keyArch = if ($Arch -eq 'arm64') { 'ARM64' } else { 'X64' }
    $props = Get-ItemProperty -Path "HKLM:\SOFTWARE\Microsoft\VisualStudio\14.0\VC\Runtimes\$keyArch" -ErrorAction SilentlyContinue
    if ($props -and $props.Installed -eq 1) {
        Write-Ok "Already installed (version $($props.Version))."
        Add-Result 'Visual C++ runtime' 'Present' $props.Version
        return
    }

    $temp = Join-Path $env:TEMP "vc_redist.$Arch.exe"
    Save-Download "https://aka.ms/vs/17/release/vc_redist.$Arch.exe" $temp
    $startArgs = @{ FilePath = $temp; ArgumentList = '/install /quiet /norestart'; Wait = $true; PassThru = $true }
    if (-not (Test-IsAdmin)) {
        Write-Note 'Windows will ask for administrator permission to install it.'
        $startArgs['Verb'] = 'RunAs'
    }
    $process = Start-Process @startArgs
    Remove-Item -LiteralPath $temp -Force -ErrorAction SilentlyContinue
    switch ($process.ExitCode) {
        0 { Write-Ok 'Installed.'; Add-Result 'Visual C++ runtime' 'Installed' }
        1638 { Write-Ok 'A newer version is already installed.'; Add-Result 'Visual C++ runtime' 'Present' }
        3010 { Write-Ok 'Installed (restart Windows when convenient).'; Add-Result 'Visual C++ runtime' 'Installed' 'Restart pending' }
        default { throw "vc_redist exited with code $($process.ExitCode)." }
    }
}

# ---------------------------------------------------------------------------------------------
# 3. llama.cpp
# ---------------------------------------------------------------------------------------------

function Test-HasWindowsBuild($Release) {
    foreach ($asset in @($Release.assets)) {
        if ($asset.name -match '^llama-b\d+-bin-win-') { return $true }
    }
    return $false
}

function Find-LlamaRelease {
    if ($LlamaBuild) {
        Write-Note "Using the requested build $LlamaBuild."
        return Get-GitHubJson "$LlamaRepoApi/tags/$LlamaBuild"
    }

    if ($Channel -eq 'Stable') {
        $latest = Get-GitHubJson "$LlamaRepoApi/latest"
        if (Test-HasWindowsBuild $latest) { return $latest }

        # Milestone releases carry no binaries, only nightly-tag.txt naming the build they point at.
        $pointer = @($latest.assets) | Where-Object { $_.name -eq 'nightly-tag.txt' } | Select-Object -First 1
        if ($pointer) {
            $tagFile = Join-Path $env:TEMP 'llama-nightly-tag.txt'
            Invoke-WebRequest -Uri $pointer.browser_download_url -OutFile $tagFile -UseBasicParsing -Headers @{ 'User-Agent' = $UserAgent }
            $tag = (Get-Content -LiteralPath $tagFile -Raw).Trim()
            Remove-Item -LiteralPath $tagFile -Force -ErrorAction SilentlyContinue
            if ($tag) {
                $release = Get-GitHubJson "$LlamaRepoApi/tags/$tag"
                if (Test-HasWindowsBuild $release) { return $release }
            }
        }
        Write-Note 'The latest release has no Windows binaries; using the newest build instead.'
    }

    # Assign first: Windows PowerShell 5.1 emits a JSON array from Invoke-RestMethod as one object.
    $releases = Get-GitHubJson "$($LlamaRepoApi)?per_page=40"
    foreach ($release in $releases) {
        if ($release.draft) { continue }
        if (Test-HasWindowsBuild $release) { return $release }
    }
    throw 'Could not find a llama.cpp release with Windows builds.'
}

function Resolve-Backend($Nvidia) {
    if ($Backend -ne 'Auto') { return $Backend }
    if (-not $Nvidia) {
        Write-Caution 'No NVIDIA GPU found; using the Vulkan build. LlamaLauncher''s GPU gauges, fit estimates and multi-GPU settings need an NVIDIA card.'
        return 'Vulkan'
    }
    if ($Nvidia.CudaMajor -ge 13) { return 'Cuda13' }
    if ($Nvidia.CudaMajor -ge 12) { return 'Cuda12' }
    Write-Caution 'The NVIDIA driver is too old for the CUDA builds; using Vulkan. Update the driver and run this script again.'
    return 'Vulkan'
}

# Picks the zip for the backend and, for CUDA, the matching CUDA runtime zip.
function Select-LlamaAssets($Release, [string]$ChosenBackend, [string]$Arch, [int]$DriverCudaMajor) {
    $assets = @($Release.assets)

    if ($ChosenBackend -like 'Cuda*') {
        $wanted = [int]($ChosenBackend.Substring(4))
        $candidates = foreach ($asset in $assets) {
            if ($asset.name -match "^llama-b\d+-bin-win-cuda-(\d+)\.(\d+)-$Arch\.zip$") {
                [pscustomobject]@{ Asset = $asset; Version = [version]"$($Matches[1]).$($Matches[2])" }
            }
        }
        $candidates = @($candidates)
        $pick = $candidates | Where-Object { $_.Version.Major -eq $wanted } | Sort-Object Version -Descending | Select-Object -First 1

        # Auto: fall back to an older CUDA major the driver can still run.
        if (-not $pick -and $Backend -eq 'Auto') {
            $pick = $candidates | Where-Object { $_.Version.Major -le $DriverCudaMajor } | Sort-Object Version -Descending | Select-Object -First 1
        }
        if (-not $pick) { throw "Release $($Release.tag_name) has no CUDA $wanted build for Windows $Arch." }

        $versionText = "$($pick.Version.Major).$($pick.Version.Minor)"
        $runtime = $assets | Where-Object { $_.name -eq "cudart-llama-bin-win-cuda-$versionText-$Arch.zip" } | Select-Object -First 1
        if (-not $runtime) { throw "Release $($Release.tag_name) has no CUDA $versionText runtime package (cudart-llama-bin-win-cuda-$versionText-$Arch.zip)." }

        return [pscustomobject]@{ Main = $pick.Asset; Runtime = $runtime; Label = "CUDA $versionText"; Kind = "Cuda$($pick.Version.Major)" }
    }

    $suffix = $ChosenBackend.ToLowerInvariant()
    $main = $assets | Where-Object { $_.name -match "^llama-b\d+-bin-win-$suffix-$Arch\.zip$" } | Select-Object -First 1
    if (-not $main) { throw "Release $($Release.tag_name) has no $ChosenBackend build for Windows $Arch." }
    return [pscustomobject]@{ Main = $main; Runtime = $null; Label = $ChosenBackend; Kind = $ChosenBackend }
}

function Get-InstalledLlama([string]$Dir) {
    $exe = Join-Path $Dir 'llama-server.exe'
    if (-not (Test-Path -LiteralPath $exe)) { return $null }

    $build = 0
    $version = Invoke-Native $exe @('--version')
    if ($version.Output -match 'version:\s*(\d+)') { $build = [int]$Matches[1] }

    $kind = 'Cpu'
    if (Test-Path -LiteralPath (Join-Path $Dir 'ggml-cuda.dll')) {
        $kind = if (Get-ChildItem -LiteralPath $Dir -Filter 'cudart64_13*.dll' -ErrorAction SilentlyContinue) { 'Cuda13' } else { 'Cuda12' }
    }
    elseif (Test-Path -LiteralPath (Join-Path $Dir 'ggml-vulkan.dll')) {
        $kind = 'Vulkan'
    }
    return [pscustomobject]@{ Build = $build; Kind = $kind }
}

function Stop-RunningServer([string]$Dir) {
    $running = @(Get-Process -Name 'llama-server' -ErrorAction SilentlyContinue | Where-Object {
            $_.Path -and $_.Path.StartsWith($Dir.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase)
        })
    if ($running.Count -eq 0) { return }

    if (-not $Force) {
        $answer = Read-Host "    llama-server is running from $Dir. Stop it so it can be updated? [y/N]"
        if ($answer -notmatch '^(y|yes)$') { throw 'llama-server is running. Stop it (or close LlamaLauncher) and run the script again, or use -Force.' }
    }
    $running | Stop-Process -Force
    Start-Sleep -Seconds 2
    Write-Note 'Stopped the running llama-server.'
}

# llama.cpp files in the install folder; LlamaLauncher.exe, configs and models never match.
$LlamaFilePattern = '^(llama(-[\w.-]+)?|ggml[\w.-]*|mtmd[\w.-]*|cudart64[\w.-]*|cublas[\w.-]*|libcurl[\w.-]*|libomp[\w.-]*|rpc-server|test-[\w.-]+)\.(exe|dll)$'

function Install-LlamaCpp($Nvidia, [string]$Arch) {
    $chosen = Resolve-Backend $Nvidia
    $release = Find-LlamaRelease
    $driverCuda = if ($Nvidia) { $Nvidia.CudaMajor } else { 0 }
    $pick = Select-LlamaAssets $release $chosen $Arch $driverCuda
    $targetBuild = 0
    if ($pick.Main.name -match '^llama-b(\d+)-') { $targetBuild = [int]$Matches[1] }
    Write-Note "Release $($release.tag_name), $($pick.Label) build ($($pick.Main.name))."

    if ($pick.Kind -eq 'Cuda12' -and $Nvidia -and ($Nvidia.Gpus | Where-Object { $_.Name -match 'RTX 50\d\d|Blackwell' })) {
        Write-Caution 'RTX 50-series / Blackwell cards run best on the CUDA 13 build. Update the NVIDIA driver (580 or newer) and run this script again.'
    }

    $installed = Get-InstalledLlama $InstallDir
    if ($installed -and -not $Force -and $installed.Build -eq $targetBuild -and $installed.Kind -eq $pick.Kind) {
        Write-Ok "Build b$targetBuild ($($pick.Label)) is already installed in $InstallDir."
        Add-Result 'llama.cpp' 'Up to date' "b$targetBuild, $($pick.Label)"
        return
    }

    $work = Join-Path $env:TEMP ('llama-setup-' + [guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $work -Force | Out-Null
    try {
        $mainZip = Save-ReleaseAsset $pick.Main $work
        Expand-Zip $mainZip (Join-Path $work 'main')
        $server = Get-ChildItem -LiteralPath (Join-Path $work 'main') -Filter 'llama-server.exe' -Recurse | Select-Object -First 1
        if (-not $server) { throw "$($pick.Main.name) does not contain llama-server.exe." }
        $source = $server.DirectoryName

        if ($pick.Runtime) {
            Write-Note 'Adding the NVIDIA CUDA runtime libraries (cudart, cuBLAS).'
            $runtimeZip = Save-ReleaseAsset $pick.Runtime $work
            Expand-Zip $runtimeZip (Join-Path $work 'runtime')
            Get-ChildItem -LiteralPath (Join-Path $work 'runtime') -Recurse -File | Copy-Item -Destination $source -Force
        }

        New-Item -ItemType Directory -Path $InstallDir -Force | Out-Null
        Stop-RunningServer $InstallDir

        # Move the old build aside so a failed copy can be rolled back, and so stale backend DLLs
        # (for example ggml-cuda.dll after switching to Vulkan) don't get loaded by the new build.
        $backup = Join-Path $InstallDir 'previous-build'
        $oldFiles = @(Get-ChildItem -LiteralPath $InstallDir -File | Where-Object { $_.Name -match $LlamaFilePattern })
        if ($oldFiles.Count -gt 0) {
            if (Test-Path -LiteralPath $backup) { Remove-Item -LiteralPath $backup -Recurse -Force }
            New-Item -ItemType Directory -Path $backup -Force | Out-Null
            $oldFiles | Move-Item -Destination $backup
            Write-Note "Previous build moved to $backup."
        }

        try {
            Copy-Item -Path (Join-Path $source '*') -Destination $InstallDir -Recurse -Force
        }
        catch {
            if (Test-Path -LiteralPath $backup) {
                Get-ChildItem -LiteralPath $backup -File | Copy-Item -Destination $InstallDir -Force
                Write-Caution 'Copy failed; the previous build was put back.'
            }
            throw
        }
    }
    finally {
        Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue
    }

    # Check that it starts and sees the GPU.
    $exe = Join-Path $InstallDir 'llama-server.exe'
    $version = Invoke-Native $exe @('--version')
    if ($version.ExitCode -eq -1073741515) {
        throw 'llama-server.exe could not start because a DLL is missing (usually the Visual C++ runtime). Restart Windows and run the script again.'
    }
    $devices = Invoke-Native $exe @('--list-devices')
    $detail = "b$targetBuild, $($pick.Label)"
    if ($pick.Kind -like 'Cuda*' -and $devices.Output -notmatch 'CUDA\d') {
        Write-Caution 'llama-server started but did not list a CUDA device. Check the NVIDIA driver.'
        Write-Note (Get-LastLines $devices.Output)
        Add-Result 'llama.cpp' 'Installed (check GPU)' $detail
        return
    }
    if ($pick.Kind -eq 'Vulkan' -and $devices.Output -notmatch 'Vulkan\d') {
        Write-Caution 'llama-server started but did not list a Vulkan device. Check the GPU driver.'
    }
    foreach ($line in ($devices.Output -split "`r?`n")) {
        if ($line -match '^\s*(CUDA|Vulkan)\d+:') { Write-Note $line.Trim() }
    }
    Write-Ok "llama.cpp b$targetBuild ($($pick.Label)) installed in $InstallDir."
    Add-Result 'llama.cpp' 'Installed' $detail
}

# ---------------------------------------------------------------------------------------------
# 5. Agent tools (OpenCode side of LlamaLauncher)
# ---------------------------------------------------------------------------------------------

function Get-DotnetMajors([string]$Dotnet, [string]$What) {
    # $What is --list-sdks or --list-runtimes
    $result = Invoke-Native $Dotnet @($What)
    $majors = foreach ($line in ($result.Output -split "`r?`n")) {
        if ($What -eq '--list-sdks' -and $line -match '^(\d+)\.\d+') { [int]$Matches[1] }
        elseif ($What -eq '--list-runtimes' -and $line -match '^Microsoft\.NETCore\.App\s+(\d+)\.') { [int]$Matches[1] }
    }
    return @($majors)
}

function Install-Git {
    $git = Find-Exe 'git.exe'
    if ($git) {
        Write-Ok 'Git is already installed.'
        Add-Result 'Git' 'Present'
        return
    }
    if (Install-WingetPackage 'Git.Git' 'Git') { Add-Result 'Git' 'Installed' } else { Add-Result 'Git' 'Failed' 'Install from git-scm.com' }
}

function Install-NodeJs {
    $node = Find-Exe 'node.exe'
    if ($node) {
        $version = (Invoke-Native $node @('--version')).Output.Trim()
        $major = 0
        if ($version -match '^v(\d+)') { $major = [int]$Matches[1] }
        if ($major -ge 20) {
            Write-Ok "Node.js $version is already installed."
            Add-Result 'Node.js' 'Present' $version
            return
        }
        Write-Note "Node.js $version is older than 20; installing the current LTS."
    }
    if (Install-WingetPackage 'OpenJS.NodeJS.LTS' 'Node.js LTS') { Add-Result 'Node.js' 'Installed' 'LTS' } else { Add-Result 'Node.js' 'Failed' 'Install from nodejs.org' }
}

function Install-DotnetSdk {
    $dotnet = Find-Exe 'dotnet.exe'
    if ($dotnet -and ((Get-DotnetMajors $dotnet '--list-sdks') -contains 10)) {
        Write-Ok '.NET 10 SDK is already installed.'
        Add-Result '.NET 10 SDK' 'Present'
        return
    }
    if (Install-WingetPackage 'Microsoft.DotNet.SDK.10' '.NET 10 SDK') { Add-Result '.NET 10 SDK' 'Installed' } else { Add-Result '.NET 10 SDK' 'Failed' 'Install from dot.net' }
}

# Installs or updates a CLI distributed through npm (OpenCode, Kilo).
function Install-NpmCli([string]$Name, [string]$Package, [string]$Command) {
    $npm = Find-Exe 'npm.cmd'
    if (-not $npm) {
        Add-Result $Name 'Skipped' 'Needs Node.js (npm)'
        return
    }
    # npm's global folder is on PATH only after the Node installer's change reaches this session.
    $npmGlobal = Join-Path $env:APPDATA 'npm'
    if (($env:Path -split ';') -notcontains $npmGlobal) { $env:Path = "$env:Path;$npmGlobal" }

    $existing = Find-Exe "$Command.cmd"
    Write-Note $(if ($existing) { "Updating $Name..." } else { "Installing $Name..." })
    $result = Invoke-Native $npm @('install', '-g', "$Package@latest")
    if ($result.ExitCode -ne 0) {
        Write-Caution "npm could not install ${Name}:"
        Write-Note (Get-LastLines $result.Output)
        Add-Result $Name 'Failed' "npm install -g $Package"
        return
    }
    $exe = Find-Exe "$Command.cmd"
    $version = ''
    if ($exe) { $version = (Get-LastLines (Invoke-Native $exe @('--version')).Output 1).Trim() }
    Write-Ok "$Name $version ready."
    Add-Result $Name $(if ($existing) { 'Updated' } else { 'Installed' }) $version
}

function Install-DotnetTool([string]$Dotnet, [string]$PackageId) {
    $list = (Invoke-Native $Dotnet @('tool', 'list', '-g')).Output
    $verb = if ($list -match "(?im)^\s*$([regex]::Escape($PackageId))\s") { 'update' } else { 'install' }
    $result = Invoke-Native $Dotnet @('tool', $verb, '-g', $PackageId)
    if ($result.ExitCode -ne 0) {
        Write-Caution "dotnet tool $verb failed for ${PackageId}:"
        Write-Note (Get-LastLines $result.Output)
        return $false
    }
    Write-Note (Get-LastLines $result.Output 1)
    return $true
}

# The Roslyn MCP server is a .NET global tool; make sure the runtime it targets is present.
function Confirm-ToolRuntime([string]$Dotnet, [string]$PackageId) {
    $store = Join-Path $env:USERPROFILE ".dotnet\tools\.store\$($PackageId.ToLowerInvariant())"
    $config = Get-ChildItem -LiteralPath $store -Recurse -Filter '*.runtimeconfig.json' -ErrorAction SilentlyContinue | Select-Object -First 1
    if (-not $config) { return }

    $options = (Get-Content -LiteralPath $config.FullName -Raw | ConvertFrom-Json).runtimeOptions
    $frameworks = @()
    if ($options.PSObject.Properties['framework']) { $frameworks += $options.framework }
    if ($options.PSObject.Properties['frameworks']) { $frameworks += $options.frameworks }
    $core = $frameworks | Where-Object { $_.name -eq 'Microsoft.NETCore.App' } | Select-Object -First 1
    if (-not $core) { return }

    $needed = ([version]$core.version).Major
    $rollForward = ''
    if ($options.PSObject.Properties['rollForward']) { $rollForward = [string]$options.rollForward }
    $runtimes = Get-DotnetMajors $Dotnet '--list-runtimes'
    $satisfied = ($runtimes -contains $needed) -or
    (($rollForward -in @('Major', 'LatestMajor')) -and ($runtimes | Where-Object { $_ -ge $needed }))
    if ($satisfied) { return }

    Write-Note "$PackageId targets .NET $needed; installing that runtime."
    if (Install-WingetPackage "Microsoft.DotNet.Runtime.$needed" ".NET $needed runtime") {
        Add-Result ".NET $needed runtime" 'Installed' "For $PackageId"
    }
    else {
        Add-Result ".NET $needed runtime" 'Failed' "Needed by $PackageId"
    }
}

function Install-RoslynMcp {
    $dotnet = Find-Exe 'dotnet.exe'
    if (-not $dotnet) {
        Add-Result 'Roslyn MCP server' 'Skipped' 'Needs the .NET SDK'
        return
    }
    $serverOk = Install-DotnetTool $dotnet 'RoslynMcp.Server'
    $cliOk = Install-DotnetTool $dotnet 'RoslynMcp.Cli'

    $toolsDir = Join-Path $env:USERPROFILE '.dotnet\tools'
    if (Add-UserPath $toolsDir) { Write-Note "Added $toolsDir to your PATH." }
    if ($serverOk) { Confirm-ToolRuntime $dotnet 'RoslynMcp.Server' }

    if ($serverOk -and $cliOk) { Add-Result 'Roslyn MCP server' 'Ready' 'roslyn-mcp, roslyn-cli' }
    else { Add-Result 'Roslyn MCP server' 'Failed' 'dotnet tool install -g RoslynMcp.Server' }
}

# ---------------------------------------------------------------------------------------------
# Optional extras
# ---------------------------------------------------------------------------------------------

function Install-ClaudeCode {
    $localBin = Join-Path $env:USERPROFILE '.local\bin'
    if ((Find-Exe 'claude.exe') -or (Test-Path -LiteralPath (Join-Path $localBin 'claude.exe'))) {
        Write-Ok 'Claude Code is already installed (it updates itself).'
        Add-Result 'Claude Code' 'Present'
        return
    }
    Write-Note 'Running the official Claude Code installer...'
    $powershell = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
    $result = Invoke-Native $powershell @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-Command', 'irm https://claude.ai/install.ps1 | iex')
    if ($result.ExitCode -ne 0 -or -not (Test-Path -LiteralPath (Join-Path $localBin 'claude.exe'))) {
        Write-Caution 'The Claude Code installer did not finish:'
        Write-Note (Get-LastLines $result.Output)
        Add-Result 'Claude Code' 'Failed' 'See code.claude.com for manual install'
        return
    }
    if (Add-UserPath $localBin) { Write-Note "Added $localBin to your PATH." }
    Write-Ok 'Claude Code installed. Run "claude" once to sign in or to use it with a local model.'
    Add-Result 'Claude Code' 'Installed'
}

function Get-LauncherInstall {
    $keys = @(
        @{ Path = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\$($LauncherAppId)_is1"; AllUsers = $false },
        @{ Path = "HKLM:\Software\Microsoft\Windows\CurrentVersion\Uninstall\$($LauncherAppId)_is1"; AllUsers = $true },
        @{ Path = "HKLM:\Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\$($LauncherAppId)_is1"; AllUsers = $true }
    )
    foreach ($key in $keys) {
        $props = Get-ItemProperty -Path $key.Path -ErrorAction SilentlyContinue
        if ($props) {
            $version = ''
            if ($props.PSObject.Properties['DisplayVersion']) { $version = [string]$props.DisplayVersion }
            $location = ''
            if ($props.PSObject.Properties['InstallLocation']) { $location = [string]$props.InstallLocation }
            return [pscustomobject]@{ Version = $version; AllUsers = $key.AllUsers; Location = $location }
        }
    }
    return $null
}

function Test-SameVersion([string]$A, [string]$B) {
    $va = $null; $vb = $null
    if ([version]::TryParse($A, [ref]$va) -and [version]::TryParse($B, [ref]$vb)) {
        # Treat 2.2 and 2.2.0 as equal.
        return ($va.Major -eq $vb.Major -and $va.Minor -eq $vb.Minor -and
            [Math]::Max($va.Build, 0) -eq [Math]::Max($vb.Build, 0) -and
            [Math]::Max($va.Revision, 0) -eq [Math]::Max($vb.Revision, 0))
    }
    return ($A -eq $B)
}

function Install-Launcher {
    $release = Get-GitHubJson "$LauncherRepoApi/latest"
    $asset = @($release.assets) | Where-Object { $_.name -like '*-setup.exe' } | Select-Object -First 1
    if (-not $asset) { throw "LlamaLauncher release $($release.tag_name) has no Windows installer." }
    $latestVersion = ([string]$release.tag_name).TrimStart('v', 'V')

    $existing = Get-LauncherInstall
    if ($existing -and -not $Force -and (Test-SameVersion $existing.Version $latestVersion)) {
        Write-Ok "LlamaLauncher $latestVersion is already installed."
        Add-Result 'LlamaLauncher' 'Up to date' $latestVersion
        return
    }

    $work = Join-Path $env:TEMP ('llamalauncher-setup-' + [guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $work -Force | Out-Null
    try {
        $setup = Save-ReleaseAsset $asset $work
        # Per-user install needs no admin rights; an existing all-users install is upgraded in place.
        $arguments = @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART')
        if ($existing -and $existing.AllUsers) {
            $arguments += '/ALLUSERS'
            Write-Note 'Upgrading the all-users install; Windows will ask for administrator permission.'
        }
        else {
            $arguments += '/CURRENTUSER'
        }
        if ($existing -and $existing.Location) { $arguments += "/DIR=`"$($existing.Location.TrimEnd('\'))`"" }

        $process = Start-Process -FilePath $setup -ArgumentList $arguments -Wait -PassThru
        if ($process.ExitCode -ne 0) { throw "The LlamaLauncher installer exited with code $($process.ExitCode)." }
    }
    finally {
        Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue
    }
    Write-Ok "LlamaLauncher $latestVersion installed (Start menu: LlamaLauncher)."
    Add-Result 'LlamaLauncher' $(if ($existing) { 'Updated' } else { 'Installed' }) $latestVersion
}

function Add-FirewallRule {
    if (-not (Test-IsAdmin)) {
        Write-Caution 'Adding a firewall rule needs an elevated PowerShell (Run as administrator).'
        Add-Result 'Firewall rule' 'Skipped' 'Run as administrator'
        return
    }
    $name = "LlamaLauncher llama-server (TCP $Port)"
    if (Get-NetFirewallRule -DisplayName $name -ErrorAction SilentlyContinue) {
        Write-Ok 'The rule already exists.'
        Add-Result 'Firewall rule' 'Present' "TCP $Port"
        return
    }
    New-NetFirewallRule -DisplayName $name -Direction Inbound -Action Allow -Protocol TCP -LocalPort $Port `
        -Profile Domain, Private -Description 'Lets other PCs and WSL reach llama-server.' | Out-Null
    Write-Ok "Inbound TCP $Port allowed on Private and Domain networks."
    Add-Result 'Firewall rule' 'Added' "TCP $Port"
}

# ---------------------------------------------------------------------------------------------
# Main
# ---------------------------------------------------------------------------------------------

if ($env:OS -ne 'Windows_NT') { throw 'This script is for Windows. On Linux, install llama.cpp and the tools with your package manager.' }

$arch = if ($env:PROCESSOR_ARCHITECTURE -eq 'ARM64' -or $env:PROCESSOR_ARCHITEW6432 -eq 'ARM64') { 'arm64' } else { 'x64' }
$InstallDir = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($InstallDir).TrimEnd('\')
$exitCode = 0
$logFile = Join-Path $env:TEMP ("LlamaLauncher-setup-{0:yyyyMMdd-HHmmss}.log" -f (Get-Date))
Start-Transcript -Path $logFile | Out-Null

try {
    Write-Host 'LlamaLauncher setup: installs llama.cpp and the supporting tools (no models).' -ForegroundColor White
    Write-Note "Install folder: $InstallDir   Backend: $Backend   Channel: $Channel   Windows $arch"
    if (Test-IsAdmin) { Write-Note 'Running as administrator.' } else { Write-Note 'Not elevated: Windows will ask for permission where an installer needs it.' }
    Update-SessionPath

    Write-Step 'NVIDIA driver and GPUs'
    $nvidia = $null
    try {
        $nvidia = Get-NvidiaInfo
        if ($nvidia) {
            foreach ($gpu in $nvidia.Gpus) {
                Write-Note ("GPU {0}: {1}, {2:N1} GB, driver {3}" -f $gpu.Index, $gpu.Name, ($gpu.MemoryMiB / 1024), $gpu.Driver)
            }
            Write-Ok "Driver supports CUDA up to $($nvidia.CudaMajor).x."
            Add-Result 'NVIDIA driver' 'Present' ("{0} GPU(s), driver {1}" -f $nvidia.Gpus.Count, $nvidia.Gpus[0].Driver)
        }
        else {
            Write-Caution 'nvidia-smi was not found. If this PC has an NVIDIA card, install its driver from https://www.nvidia.com/drivers and run this script again.'
            Add-Result 'NVIDIA driver' 'Not found' 'https://www.nvidia.com/drivers'
        }
    }
    catch {
        Write-Caution $_.Exception.Message
        Add-Result 'NVIDIA driver' 'Error' $_.Exception.Message
    }

    Write-Step 'Visual C++ runtime'
    try { Install-VCRedist $arch }
    catch { Write-Caution $_.Exception.Message; Add-Result 'Visual C++ runtime' 'Failed' $_.Exception.Message }

    Write-Step 'llama.cpp (llama-server and CUDA runtime libraries)'
    try { Install-LlamaCpp $nvidia $arch }
    catch { Write-Caution $_.Exception.Message; Add-Result 'llama.cpp' 'Failed' $_.Exception.Message }

    Write-Step 'Models folder'
    $modelsDir = Join-Path $InstallDir 'models'
    New-Item -ItemType Directory -Path $modelsDir -Force | Out-Null
    $ggufCount = @(Get-ChildItem -LiteralPath $modelsDir -Filter '*.gguf' -ErrorAction SilentlyContinue).Count
    Write-Ok "$modelsDir ($ggufCount .gguf file(s))."
    Add-Result 'Models folder' 'Ready' $modelsDir

    if ($AddToPath) {
        Write-Step 'PATH'
        if (Add-UserPath $InstallDir) { Write-Ok "Added $InstallDir to your PATH."; Add-Result 'PATH' 'Added' $InstallDir }
        else { Write-Ok "$InstallDir is already on your PATH."; Add-Result 'PATH' 'Present' $InstallDir }
    }

    if ($OpenFirewall) {
        Write-Step "Firewall rule for port $Port"
        try { Add-FirewallRule }
        catch { Write-Caution $_.Exception.Message; Add-Result 'Firewall rule' 'Failed' $_.Exception.Message }
    }

    if (-not $SkipAgentTools -or $IncludeClaudeCode) {
        Write-Step 'Git'
        try { Install-Git } catch { Write-Caution $_.Exception.Message; Add-Result 'Git' 'Failed' $_.Exception.Message }
    }

    if (-not $SkipAgentTools -or $IncludeKilo) {
        Write-Step 'Node.js (for the npx MCP servers, OpenCode and Kilo)'
        try { Install-NodeJs } catch { Write-Caution $_.Exception.Message; Add-Result 'Node.js' 'Failed' $_.Exception.Message }
    }

    if (-not $SkipAgentTools) {
        Write-Step '.NET 10 SDK (C# LSP and the NuGet MCP server)'
        try { Install-DotnetSdk } catch { Write-Caution $_.Exception.Message; Add-Result '.NET 10 SDK' 'Failed' $_.Exception.Message }

        Write-Step 'OpenCode'
        try { Install-NpmCli 'OpenCode' 'opencode-ai' 'opencode' } catch { Write-Caution $_.Exception.Message; Add-Result 'OpenCode' 'Failed' $_.Exception.Message }

        Write-Step 'Roslyn MCP server'
        try { Install-RoslynMcp } catch { Write-Caution $_.Exception.Message; Add-Result 'Roslyn MCP server' 'Failed' $_.Exception.Message }
    }

    if ($IncludeClaudeCode) {
        Write-Step 'Claude Code'
        try { Install-ClaudeCode } catch { Write-Caution $_.Exception.Message; Add-Result 'Claude Code' 'Failed' $_.Exception.Message }
    }

    if ($IncludeKilo) {
        Write-Step 'Kilo CLI'
        try { Install-NpmCli 'Kilo CLI' '@kilocode/cli' 'kilo' } catch { Write-Caution $_.Exception.Message; Add-Result 'Kilo CLI' 'Failed' $_.Exception.Message }
    }

    if ($InstallLauncher) {
        Write-Step 'LlamaLauncher'
        try { Install-Launcher } catch { Write-Caution $_.Exception.Message; Add-Result 'LlamaLauncher' 'Failed' $_.Exception.Message }
    }

    Write-Step 'Summary'
    $script:Results | Format-Table -AutoSize -Wrap | Out-String -Width 200 | Write-Host

    Write-Host 'Next steps:' -ForegroundColor White
    Write-Note "1. Put .gguf model files in $modelsDir."
    if ($InstallDir -ine 'C:\llama') {
        Write-Note "2. In LlamaLauncher, open Setup and set llama-server to $(Join-Path $InstallDir 'llama-server.exe') and the models folder to $modelsDir."
    }
    else {
        Write-Note "2. In LlamaLauncher, open Setup and set the models folder to $modelsDir (llama-server is already where it looks), then press Rescan models."
    }
    Write-Note '3. Open a new terminal so PATH changes take effect.'
    if (-not $SkipAgentTools) {
        Write-Note '4. If OpenCode or Kilo runs in WSL instead, install Node.js, the .NET SDK and the agent inside WSL too.'
    }
    Write-Note "Log: $logFile"

    $failed = @($script:Results | Where-Object { $_.Status -eq 'Failed' })
    if ($failed.Count -gt 0) { $exitCode = 1 }
}
finally {
    Stop-Transcript | Out-Null
}
exit $exitCode
