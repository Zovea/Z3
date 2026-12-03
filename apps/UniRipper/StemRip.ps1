<#
.SYNOPSIS
    StemRip.ps1 - Audio stem separation using Demucs
.DESCRIPTION
    Separate audio into stems: vocals, drums, bass, instruments.
    Supports both audio files and video files (extracts audio first).
    Supports interactive menu or command-line presets.
.EXAMPLE
    .\StemRip.ps1 "song.mp3"              # Interactive menu
    .\StemRip.ps1 "video.mp4" 1           # All 4 stems from video
    .\StemRip.ps1 "song.mp3" 2            # Vocals only
    .\StemRip.ps1 "song.mp3" vocals bass  # Specific stems
#>

param(
    [Parameter(Position = 0)]
    [string[]] $InputFiles,
    
    [Parameter(Position = 1, ValueFromRemainingArguments = $true)]
    [string[]] $StemPreset,

    [Parameter(Mandatory = $false)]
    [switch] $NoOpen,

    [Parameter(Mandatory = $false)]
    [string] $OutputPath
)

$ErrorActionPreference = 'Stop'

# Configure UTF-8 for communication with external tools (demucs, ffmpeg, ffprobe)
$OutputEncoding = [System.Text.UTF8Encoding]::new($false)
[Console]::InputEncoding = [Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
$env:PYTHONUTF8 = 1

# Dashboard TUI
. (Join-Path $PSScriptRoot 'UniRipperDash.ps1')
. (Join-Path $PSScriptRoot 'Core\UniRipper.Common.ps1')

# ============================================
# Configuration
# ============================================
$config = Get-UniRipperConfig
$profile = Initialize-UniRipperProfile
$TOOLS_DIR = Resolve-UniRipperToolRoot $config
$BUNDLED_PYTHON = Join-Path $TOOLS_DIR 'Demucs\python\python.exe'
$DEMUCS_CMD = $BUNDLED_PYTHON
$DEMUCS_ARGS_PREFIX = @("-m", "demucs")
$env:TORCH_HOME = Join-Path $TOOLS_DIR 'Demucs\cache\torch'

$DEFAULT_OUTPUT = Resolve-UniRipperOutputPath -Config $config -Kind stems
$INSTRUMENTAL_OUTPUT = Resolve-UniRipperOutputPath -Config $config -Kind instrumental

function Resolve-StemRipOutputOverride {
    param([string] $PathValue)
    if ([string]::IsNullOrWhiteSpace($PathValue)) { return $null }
    $expanded = [Environment]::ExpandEnvironmentVariables($PathValue.Trim('"').Trim("'").Trim())
    if ([IO.Path]::IsPathRooted($expanded)) { return $expanded }
    return $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($expanded)
}

$outputOverride = Resolve-StemRipOutputOverride $OutputPath
if ($outputOverride) {
    if (-not (Test-Path -LiteralPath $outputOverride)) {
        New-Item -ItemType Directory -Path $outputOverride -Force | Out-Null
    }
    $DEFAULT_OUTPUT = $outputOverride
    $INSTRUMENTAL_OUTPUT = $outputOverride
}

function Get-StemRipSafeFileName {
    param([string] $Name)

    if ([string]::IsNullOrWhiteSpace($Name)) { return 'audio' }
    $safe = ($Name -replace '[<>:"/\\|?*\x00-\x1F]', ' ' -replace '\s+', ' ').Trim()
    if ([string]::IsNullOrWhiteSpace($safe)) { return 'audio' }
    return $safe.Substring(0, [Math]::Min(120, $safe.Length))
}

function Get-StemRipFileHash {
    param([string] $Path)

    try { return (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant() }
    catch { return $null }
}

function Invoke-StemRipInstrumentalCleanup {
    param(
        [string] $NoVocalsPath,
        [string] $VocalsPath,
        [string] $OutputPath
    )

    if ([string]::IsNullOrWhiteSpace($NoVocalsPath) -or [string]::IsNullOrWhiteSpace($VocalsPath)) {
        return $NoVocalsPath
    }
    if (-not (Test-Path -LiteralPath $NoVocalsPath) -or -not (Test-Path -LiteralPath $VocalsPath)) {
        return $NoVocalsPath
    }

    if (Test-Path -LiteralPath $OutputPath) {
        return $OutputPath
    }

    $python = @'
import math
import sys

import numpy as np
import soundfile as sf

no_vocals_path = sys.argv[1]
vocals_path = sys.argv[2]
out_path = sys.argv[3]

no_vocals, sr = sf.read(no_vocals_path, always_2d=True)
vocals, sr2 = sf.read(vocals_path, always_2d=True)
if sr != sr2:
    raise SystemExit(f"sample-rate mismatch: {sr}, {sr2}")

length = min(len(no_vocals), len(vocals))
no_vocals = no_vocals[:length]
vocals = vocals[:length]
mono_vocals = np.mean(vocals, axis=1)

hop = max(1, int(sr * 0.010))
win = max(hop, int(sr * 0.030))
frame_count = int(math.ceil(length / hop))
power = mono_vocals.astype(np.float64) ** 2
cs = np.concatenate(([0.0], np.cumsum(power)))
rms = np.empty(frame_count, dtype=np.float32)
for i in range(frame_count):
    center = i * hop
    a = max(0, center - win // 2)
    b = min(length, center + win // 2)
    rms[i] = math.sqrt(max(0.0, (cs[b] - cs[a]) / max(1, b - a)))

gate = max(float(np.percentile(rms, 84)), float(rms.mean() + 0.45 * rms.std()))
ceiling = float(np.percentile(rms, 98))
if ceiling <= gate:
    ceiling = gate + 1e-6

target = np.clip((rms - gate) / (ceiling - gate), 0.0, 1.0) * 0.62
attack_ms = 12.0
release_ms = 160.0
attack = math.exp(-hop / (sr * attack_ms / 1000.0))
release = math.exp(-hop / (sr * release_ms / 1000.0))
smoothed = np.empty_like(target)
state = 0.0
for i, value in enumerate(target):
    coeff = attack if value > state else release
    state = coeff * state + (1.0 - coeff) * float(value)
    smoothed[i] = state

attenuation = np.repeat(smoothed, hop)[:length]
if len(attenuation) < length:
    attenuation = np.pad(attenuation, (0, length - len(attenuation)))
attenuation = attenuation[:, None].astype(np.float32)

cleaned = no_vocals * (1.0 - attenuation)
source_peak = float(np.max(np.abs(no_vocals))) if len(no_vocals) else 0.0
cleaned_peak = float(np.max(np.abs(cleaned))) if len(cleaned) else 0.0
if cleaned_peak > max(0.999, source_peak * 1.01):
    cleaned *= (min(0.999, source_peak) / cleaned_peak)

sf.write(out_path, cleaned, sr, subtype="PCM_24")
print(f"cleanup_max_attenuation={float(np.max(attenuation)):.3f}")
'@

    $cleanupOutput = $python | & $DEMUCS_CMD - $NoVocalsPath $VocalsPath $OutputPath
    if ($LASTEXITCODE -eq 0 -and (Test-Path -LiteralPath $OutputPath)) {
        return $OutputPath
    }

    Write-Host "  [WARN] Instrumental cleanup pass failed; using raw Demucs no_vocals output." -ForegroundColor Yellow
    return $NoVocalsPath
}

# Stem definitions (user-friendly name -> demucs output name)
$VALID_STEMS = @{
    "vocals"      = "vocals"
    "drums"       = "drums"
    "bass"        = "bass"
    "other"       = "other"
    "instruments" = "other"  # demucs calls it "other", we call it "instruments"
}

$ALL_STEMS = @("vocals", "drums", "bass", "other")

function Test-StemRipAllStemsRequested {
    param([string[]] $RequestedStems)

    if (-not $RequestedStems -or $RequestedStems.Count -ne $ALL_STEMS.Count) { return $false }
    foreach ($stem in $ALL_STEMS) {
        if ($RequestedStems -notcontains $stem) { return $false }
    }
    return $true
}

# FFprobe/FFmpeg paths for validation and video extraction
$FFPROBE_PATH = Join-Path $TOOLS_DIR "ffprobe.exe"
$FFMPEG_PATH = Join-Path $TOOLS_DIR "ffmpeg.exe"

# Runtime temp is private and outside the shareable app folder.
$TEMP_DIR = $profile.Temp
if (-not (Test-Path -LiteralPath $TEMP_DIR)) {
    New-Item -ItemType Directory -Path $TEMP_DIR -Force | Out-Null
}

# Video extensions (will extract audio first)
$VIDEO_EXTENSIONS = @('.mp4', '.mkv', '.avi', '.mov', '.webm', '.wmv', '.flv', '.m4v')

# Add Tools folder to PATH if not already
if ($env:PATH -notlike "*$TOOLS_DIR*") {
    $env:PATH = "$TOOLS_DIR;$env:PATH"
}

function Invoke-SuccessChime {
    Invoke-UniRipperSuccessChime
}

function Exit-WithPause {
    param([int]$ExitCode = 0)
    if ($ExitCode -ne 0 -and $env:UNIRIPPER_JOB_LAUNCHER -ne '1' -and [bool]$config.behavior.holdOnError -and $env:UNIRIPPER_NO_DASH -ne '1') {
        Write-Host "Error occurred. Press Enter to exit"
        try { [Console]::ReadLine() | Out-Null } catch {}
    }
    exit $ExitCode
}

function Get-StemRipExplorerLocationUrl {
    param([string] $FolderPath)

    try {
        $fullPath = [IO.Path]::GetFullPath($FolderPath)
        if (-not $fullPath.EndsWith('\')) { $fullPath += '\' }
        return ([Uri]::new($fullPath)).AbsoluteUri.TrimEnd('/')
    }
    catch {
        return $null
    }
}

function Find-StemRipExplorerWindowForFolder {
    param(
        [object] $Shell,
        [string] $FolderPath
    )

    $targetUrl = Get-StemRipExplorerLocationUrl $FolderPath
    if ([string]::IsNullOrWhiteSpace($targetUrl)) { return $null }

    foreach ($window in @($Shell.Windows())) {
        try {
            $exeName = [IO.Path]::GetFileName([string]$window.FullName)
            $locationUrl = ([string]$window.LocationURL).TrimEnd('/')
            if ($exeName -ieq 'explorer.exe' -and $locationUrl -ieq $targetUrl) {
                return $window
            }
        }
        catch { }
    }

    return $null
}

function Show-StemRipExplorerWindow {
    param([object] $Window)

    if ($null -eq $Window) { return }
    try { $Window.Refresh() } catch { }
    try { $Window.Visible = $true } catch { }

    try {
        if (-not ('UniRipper.NativeWindow' -as [type])) {
            $signature = '[System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool ShowWindowAsync(System.IntPtr hWnd, int nCmdShow); [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool SetForegroundWindow(System.IntPtr hWnd);'
            Add-Type -Namespace UniRipper -Name NativeWindow -MemberDefinition $signature -ErrorAction Stop
        }
        $handle = [IntPtr]([int64]$Window.HWND)
        if ($handle -ne [IntPtr]::Zero) {
            [UniRipper.NativeWindow]::ShowWindowAsync($handle, 9) | Out-Null
            [UniRipper.NativeWindow]::SetForegroundWindow($handle) | Out-Null
        }
    }
    catch { }
}

function Open-StemRipOutputFolder {
    param([string] $FolderPath)

    if ([string]::IsNullOrWhiteSpace($FolderPath) -or -not (Test-Path -LiteralPath $FolderPath -PathType Container)) {
        Write-Host "[WARN] Output folder not found: $FolderPath" -ForegroundColor Yellow
        return
    }

    try {
        $shell = New-Object -ComObject Shell.Application
        $existingWindow = Find-StemRipExplorerWindowForFolder $shell $FolderPath
        if ($null -ne $existingWindow) {
            Show-StemRipExplorerWindow $existingWindow
            return
        }

        $shell.Explore($FolderPath)
    }
    catch {
        try {
            Start-Process -FilePath 'explorer.exe' -ArgumentList @($FolderPath) | Out-Null
        }
        catch {
            Write-Host "[WARN] Could not open output folder: $($_.Exception.Message)" -ForegroundColor Yellow
        }
    }
}

# ============================================
# Functions
# ============================================

function Test-AudioFile {
    param([string] $FilePath)
    
    # Validate audio file using ffprobe (~50-100ms, reads header only)
    # Returns: $true if valid audio, $false otherwise
    
    if (-not [IO.File]::Exists($FFPROBE_PATH)) {
        # If ffprobe not available, skip validation
        return $true
    }
    
    try {
        $result = & $FFPROBE_PATH -v error -select_streams a:0 -show_entries stream=codec_name -of csv=p=0 $FilePath 2>&1
        if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($result)) {
            return $false
        }
        return $true
    }
    catch {
        return $false
    }
}

function Test-IsVideoFile {
    param([string] $FilePath)
    $ext = [IO.Path]::GetExtension($FilePath).ToLower()
    return $VIDEO_EXTENSIONS -contains $ext
}

function Get-AudioFromVideo {
    param([string] $VideoPath)
    
    $baseName = [IO.Path]::GetFileNameWithoutExtension($VideoPath)
    $tempAudio = Join-Path $TEMP_DIR "$baseName`_stemrip_temp.mp3"
    
    Write-Host ""
    Write-Host "  [VIDEO] Extracting audio with FFmpeg..." -ForegroundColor Magenta
    
    if (-not [IO.File]::Exists($FFMPEG_PATH)) {
        Write-Host "  [ERROR] FFmpeg not found at: $FFMPEG_PATH" -ForegroundColor Red
        return $null
    }
    
    $argString = "-i `"$VideoPath`" -vn -acodec libmp3lame -q:a 2 -y `"$tempAudio`""
    
    $pinfo = New-Object System.Diagnostics.ProcessStartInfo
    $pinfo.FileName = $FFMPEG_PATH
    $pinfo.Arguments = $argString
    $pinfo.UseShellExecute = $false
    $pinfo.CreateNoWindow = $false
    
    $process = New-Object System.Diagnostics.Process
    $process.StartInfo = $pinfo
    $process.Start() | Out-Null
    $process.WaitForExit()
    
    if ($process.ExitCode -ne 0) {
        Write-Host "  [ERROR] FFmpeg failed to extract audio" -ForegroundColor Red
        return $null
    }
    
    if (-not (Test-Path -LiteralPath $tempAudio)) {
        Write-Host "  [ERROR] Extracted audio file not found" -ForegroundColor Red
        return $null
    }
    
    # Validate extracted audio
    if (-not (Test-AudioFile $tempAudio)) {
        Write-Host "  [ERROR] Extracted audio is invalid or corrupt" -ForegroundColor Red
        Remove-Item -LiteralPath $tempAudio -Force -ErrorAction SilentlyContinue
        return $null
    }
    
    Write-Host "  [OK] Audio extracted successfully" -ForegroundColor Green
    return $tempAudio
}

function Write-Header {
    if ($env:UNIRIPPER_NO_DASH -ne '1') {
        Clear-Host
    }
    Write-Host "============================================" -ForegroundColor Cyan
    Write-Host "  StemRip - Audio Stem Separator" -ForegroundColor Cyan
    Write-Host "============================================" -ForegroundColor Cyan
    Write-Host ""
}

function Show-MainMenu {
    Write-Host "What do you want to rip?" -ForegroundColor Yellow
    Write-Host ""
    Write-Host "  [1] " -NoNewline -ForegroundColor Green
    Write-Host "Vocals Only" -ForegroundColor White
    Write-Host "  [2] " -NoNewline -ForegroundColor Green
    Write-Host "All 4 Stems " -NoNewline -ForegroundColor White
    Write-Host "(vocals, drums, bass, instruments)" -ForegroundColor DarkGray
    Write-Host "  [3] " -NoNewline -ForegroundColor Green
    Write-Host "Instrumental " -NoNewline -ForegroundColor White
    Write-Host "(strip vocals, output as MP3)" -ForegroundColor DarkGray
    Write-Host "  [4] " -NoNewline -ForegroundColor Green
    Write-Host "Pick Specific Stems..." -ForegroundColor White
    Write-Host ""
    Write-Host "  [Q] " -NoNewline -ForegroundColor Red
    Write-Host "Quit" -ForegroundColor White
    Write-Host ""
}

function Show-StemPicker {
    Write-Host ""
    Write-Host "Type the numbers of the stems you want:" -ForegroundColor Yellow
    Write-Host ""
    Write-Host "  [1] Vocals" -ForegroundColor White
    Write-Host "  [2] Drums" -ForegroundColor White
    Write-Host "  [3] Bass" -ForegroundColor White
    Write-Host "  [4] Instruments" -ForegroundColor White
    Write-Host ""
    Write-Host "Example: " -NoNewline -ForegroundColor DarkGray
    Write-Host "13" -NoNewline -ForegroundColor Cyan
    Write-Host " = Vocals + Bass" -ForegroundColor DarkGray
    Write-Host ""
}

function Get-StemSelection {
    param([string] $InputStr)
    
    $stemMap = @{
        "1" = "vocals"
        "2" = "drums"
        "3" = "bass"
        "4" = "other"  # instruments -> other in demucs
    }
    
    # Extract just the digits
    $digits = $InputStr -replace '[^1-4]', ''
    
    if ([string]::IsNullOrEmpty($digits)) {
        return $null
    }
    
    # Get unique stems
    $selectedStems = @()
    foreach ($char in $digits.ToCharArray()) {
        $stemName = $stemMap["$char"]
        if ($stemName -and $selectedStems -notcontains $stemName) {
            $selectedStems += $stemName
        }
    }
    
    return $selectedStems
}

function ConvertTo-StemPreset {
    param([string[]] $Preset)
    
    if (-not $Preset -or $Preset.Count -eq 0) {
        return $null
    }
    
    # Check for numeric presets
    $first = $Preset[0].Trim().ToLower()
    if ($first -eq "1" -or $first -eq "all") {
        return $ALL_STEMS  # All 4 stems
    }
    elseif ($first -eq "2") {
        return @("vocals")  # Vocals only
    }
    
    # Parse named stems (vocals, drums, bass, instruments)
    $selectedStems = @()
    foreach ($stem in $Preset) {
        $stemLower = $stem.ToLower().Trim()
        if ($VALID_STEMS.ContainsKey($stemLower)) {
            $demucsStem = $VALID_STEMS[$stemLower]
            if ($selectedStems -notcontains $demucsStem) {
                $selectedStems += $demucsStem
            }
        }
    }
    
    if ($selectedStems.Count -gt 0) {
        return $selectedStems
    }
    
    return $null
}

function Get-NormalizedPath {
    param([string] $Path)
    $normalized = $Path -replace '^\"|\"$', '' -replace '^\s+|\s+$', ''
    if (-not [IO.Path]::IsPathRooted($normalized)) {
        $normalized = Join-Path (Get-Location) $normalized
    }
    return $normalized
}

function Invoke-StemSeparation {
    param(
        [string] $FilePath,
        [string[]] $StemsWanted,
        [string] $OriginalBaseName,
        [switch] $InstrumentalMode
    )
    
    $normalized = Get-NormalizedPath $FilePath
    $fileName = Split-Path $normalized -Leaf
    $baseName = [IO.Path]::GetFileNameWithoutExtension($normalized)
    
    # Log file for debugging
    $logDir = Split-Path $DEFAULT_OUTPUT -Parent
    $logFile = Join-Path $logDir "stemrip_log.txt"
    
    function Write-Log {
        param([string] $Message)
        $timestamp = [DateTime]::Now.ToString('yyyy-MM-dd HH:mm:ss')
        $logEntry = "[$timestamp] $Message"
        try { [IO.File]::AppendAllText($logFile, "$logEntry`r`n") } catch { }
    }
    
    if (-not (Test-Path -LiteralPath $normalized)) {
        Write-Host "[ERROR] File not found: $normalized" -ForegroundColor Red
        Write-Log "ERROR: File not found: $normalized"
        return $false
    }
    
    # Validate audio file before processing (catches empty/corrupt files early)
    if (-not (Test-AudioFile $normalized)) {
        Write-Host "[ERROR] Invalid or corrupt audio file: $fileName" -ForegroundColor Red
        Write-Host "  The file may be empty, corrupted, or not a valid audio format." -ForegroundColor DarkGray
        Write-Log "ERROR: Invalid audio file: $normalized"
        return $false
    }

    if (-not $OriginalBaseName) {
        $OriginalBaseName = $baseName
    }
    $sourceHash = Get-StemRipFileHash $normalized

    if ($InstrumentalMode) {
        $expectedInstrumentalPath = Join-Path $INSTRUMENTAL_OUTPUT "$OriginalBaseName instrumental.mp3"
        if (Test-Path -LiteralPath $expectedInstrumentalPath) {
            Write-Host ""
            Write-Host "[EXISTS] " -NoNewline -ForegroundColor Yellow
            Write-Host "Instrumental already exists:" -ForegroundColor White
            Write-Host "         $expectedInstrumentalPath" -ForegroundColor DarkGray
            Write-Host "         Move or delete the existing file before reprocessing." -ForegroundColor DarkGray
            Write-Log "BLOCKED: Existing instrumental already exists at $expectedInstrumentalPath"
            return $false
        }
    }
    
    Initialize-UniDash -Mode 'STEM SEPARATION' -Steps @('PREPARE', 'SEPARATE', 'DONE')
    Update-UniDash -Step 0 -Status "Preparing $fileName..."
    Write-Log "Starting: $fileName | Stems: $($StemsWanted -join ', ')"
    
    # Determine demucs args based on selection
    if ($StemsWanted.Count -eq 1) {
        $demucsArgs = @("--two-stems", $StemsWanted[0], "-n", "htdemucs", "-o", $TEMP_DIR, $normalized)
    }
    else {
        $demucsArgs = @("-n", "htdemucs", "-o", $TEMP_DIR, $normalized)
    }
    
    # Use Stopwatch for elapsed time tracking (100x faster than Get-Date arithmetic)
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    
    Write-Log "Command: $DEMUCS_CMD -m demucs $($demucsArgs -join ' ')"

    $exitCode = -1
    $process = $null

    try {
        $allArgs = $DEMUCS_ARGS_PREFIX + $demucsArgs
        $argString = ($allArgs | ForEach-Object { "`"$($_ -replace '"', '\"')`"" }) -join " "

        $pinfo = New-Object System.Diagnostics.ProcessStartInfo
        $pinfo.FileName             = $DEMUCS_CMD
        $pinfo.Arguments            = $argString
        $pinfo.RedirectStandardOutput = $true
        $pinfo.RedirectStandardError  = $true
        $pinfo.UseShellExecute      = $false
        $pinfo.CreateNoWindow       = $false

        # In PS 5.1, event handlers run on background threads and cannot access local variables reliably.
        # Using a script-scoped variable ensures it's accessible across threads.
        $script:StemRip_Q = New-Object System.Collections.Concurrent.ConcurrentQueue[string]

        $process = New-Object System.Diagnostics.Process
        $process.StartInfo = $pinfo
        $process.EnableRaisingEvents = $true

        # PS 5.1 FIX: Use Register-ObjectEvent instead of .add_*DataReceived()
        $outEvt = Register-ObjectEvent -InputObject $process -EventName OutputDataReceived -Action {
            if ($null -ne $EventArgs.Data) { $script:StemRip_Q.Enqueue($EventArgs.Data) }
        }
        $errEvt = Register-ObjectEvent -InputObject $process -EventName ErrorDataReceived -Action {
            if ($null -ne $EventArgs.Data) { $script:StemRip_Q.Enqueue($EventArgs.Data) }
        }

        $process.Start() | Out-Null
        $process.BeginOutputReadLine()
        $process.BeginErrorReadLine()

        Update-UniDash -Step 1 -Status 'Separating stems...'

        $lastChangeStopwatch = [System.Diagnostics.Stopwatch]::StartNew()
        $stallWarningShown   = $false
        [string]$dline = ''

        while (-not $process.WaitForExit(120)) {
            $changed = $false
            while ($script:StemRip_Q.TryDequeue([ref]$dline)) {
                $changed = $true
                # tqdm progress: "100%|████| 1/1 [00:23<00:00]"
                if ($dline -match '(\d+)%\|') {
                    Update-UniDash -Percent ([double]$Matches[1]) -Status 'Separating stems...'
                } elseif ($dline -match 'Separated|Saving|Writing') {
                    Update-UniDash -Status 'Finalizing output...'
                } else {
                    Spin-UniDash
                }
                Write-Log $dline
            }
            if ($changed) {
                $lastChangeStopwatch.Restart()
                $stallWarningShown = $false
            }
            Spin-UniDash
            if ($lastChangeStopwatch.Elapsed.TotalSeconds -ge 30 -and -not $stallWarningShown) {
                Update-UniDash -Status 'Working... (this can take several minutes)'
                Write-Log "WARNING: No progress for 30 seconds"
                $stallWarningShown = $true
            }
        }
        Start-Sleep -Milliseconds 150
        while ($script:StemRip_Q.TryDequeue([ref]$dline)) { Write-Log $dline }
        if ($process -and -not $process.HasExited) { $process.WaitForExit() }
        # Cleanup event subscriptions
        Unregister-Event -SourceIdentifier $outEvt.Name -ErrorAction SilentlyContinue
        Unregister-Event -SourceIdentifier $errEvt.Name -ErrorAction SilentlyContinue
        Remove-Job -Id $outEvt.Id -Force -ErrorAction SilentlyContinue
        Remove-Job -Id $errEvt.Id -Force -ErrorAction SilentlyContinue
        $exitCode = $process.ExitCode
    }
    catch [System.Management.Automation.PipelineStoppedException] {
        # Ctrl+C pressed
        Close-UniDash -Success $false -Message 'Cancelled by user.'
        
        if ($process -and -not $process.HasExited) {
            $process.Kill()
            $process.WaitForExit(5000)
        }
        
        Write-Log "CANCELLED: User interrupted after $([int]$sw.Elapsed.TotalSeconds)s"
        
        return $false
    }
    catch {
        Close-UniDash -Success $false -Message $_.Exception.Message
        Write-Log "ERROR: $($_.Exception.Message)"
        if ($process -and -not $process.HasExited) { $process.Kill() }
        return $false
    }
    
    $sw.Stop()
    $duration = $sw.Elapsed
    
    Update-UniDash -Step 2 -Status "Organizing output files..."
    Write-Log "Finished: Duration $($duration.ToString('mm\:ss')) | Exit code: $exitCode"
    
    if ($exitCode -eq 0) {
        # Find and rename output files
        # Demucs outputs to: TempDir/htdemucs/TempBaseName
        # We start by locating this folder
        $tempBaseName = [IO.Path]::GetFileNameWithoutExtension($FilePath)
        $demucsOutput = Join-Path $TEMP_DIR "htdemucs\$tempBaseName"
        
        if (Test-Path -LiteralPath $demucsOutput) {
            Write-Host ""
            Write-Host "[SUCCESS] " -NoNewline -ForegroundColor Green
            
            if ($InstrumentalMode) {
                # Instrumental mode: keep no_vocals.wav, convert to MP3
                Write-Host "Creating instrumental..." -ForegroundColor White
                
                $noVocalsFile = Get-ChildItem -LiteralPath $demucsOutput -Filter "no_vocals.*" | Select-Object -First 1
                $vocalsFile = Get-ChildItem -LiteralPath $demucsOutput -Filter "vocals.*" | Select-Object -First 1
                if ($noVocalsFile) {
                    $instrumentalMp3 = "$OriginalBaseName instrumental.mp3"
                    $destPath = Join-Path $INSTRUMENTAL_OUTPUT $instrumentalMp3
                    $cleanedNoVocalsPath = Join-Path $demucsOutput "no_vocals.cleaned.wav"
                    $instrumentalSourcePath = Invoke-StemRipInstrumentalCleanup -NoVocalsPath $noVocalsFile.FullName -VocalsPath $vocalsFile.FullName -OutputPath $cleanedNoVocalsPath
                    
                    # Convert to MP3 using FFmpeg
                    $ffmpegArgs = "-i `"$instrumentalSourcePath`" -acodec libmp3lame -q:a 2 -n `"$destPath`""
                    $pinfo = New-Object System.Diagnostics.ProcessStartInfo
                    $pinfo.FileName = $FFMPEG_PATH
                    $pinfo.Arguments = $ffmpegArgs
                    $pinfo.UseShellExecute = $false
                    $pinfo.CreateNoWindow = $true
                    $proc = New-Object System.Diagnostics.Process
                    $proc.StartInfo = $pinfo
                    $proc.Start() | Out-Null
                    $proc.WaitForExit()
                    
                    if ($proc.ExitCode -eq 0 -and (Test-Path -LiteralPath $destPath)) {
                        Write-Host "  Files created:" -ForegroundColor DarkGray
                        Write-Host "    - $instrumentalMp3" -ForegroundColor DarkGray
                        Write-Log "SUCCESS: Instrumental created at $destPath"
                    }
                    else {
                        Write-Host "[ERROR] Failed to convert to MP3" -ForegroundColor Red
                        Write-Log "ERROR: FFmpeg conversion failed"
                    }
                }
                else {
                    Write-Host "[ERROR] no_vocals file not found" -ForegroundColor Red
                    Write-Log "ERROR: no_vocals not found in $demucsOutput"
                }
            }
            else {
                # Normal mode: publish only requested stems. Demucs two-stem mode
                # also creates a no_<stem> companion that should remain temporary.
                Write-Host "Processing stems..." -ForegroundColor White
                Write-Host "  Files created:" -ForegroundColor DarkGray

                $publishAllStems = Test-StemRipAllStemsRequested $StemsWanted
                $publishedCount = 0
                Get-ChildItem -LiteralPath $demucsOutput -File | Where-Object {
                    $stemName = [IO.Path]::GetFileNameWithoutExtension($_.Name).ToLowerInvariant()
                    $publishAllStems -or ($StemsWanted -contains $stemName)
                } | ForEach-Object {
                    $newName = "$OriginalBaseName $($_.Name)"
                    $destPath = Join-Path $DEFAULT_OUTPUT $newName
                    Move-Item -LiteralPath $_.FullName -Destination $destPath -Force
                    if ($env:UNIRIPPER_JOB_DIR) { try { [System.IO.File]::AppendAllText((Join-Path $env:UNIRIPPER_JOB_DIR 'unirip-output.txt'), "$destPath`n") } catch {} }
                    $publishedCount++
                    Write-Host "    - $newName" -ForegroundColor DarkGray
                }
                if ($publishedCount -eq 0) {
                    Write-Host "[ERROR] Requested stem output not found" -ForegroundColor Red
                    Write-Log "ERROR: Requested stems not found in $demucsOutput"
                    return $false
                }
                Write-Log "SUCCESS: Files moved to $DEFAULT_OUTPUT"
            }
            
            # UniHub History Log
            try {
                $histFile = Join-Path $profile.History 'history.log'
                $ts = [DateTime]::Now.ToString('o')
                $historyOutputPath = if ($InstrumentalMode -and $destPath) { $destPath } elseif ($InstrumentalMode) { $INSTRUMENTAL_OUTPUT } else { $DEFAULT_OUTPUT }
                $json = @{ timestamp = $ts; tool = 'StemRip'; file = $FilePath; status = 'Success'; output_path = $historyOutputPath; source_sha256 = $sourceHash } | ConvertTo-Json -Compress
                [System.IO.File]::AppendAllText($histFile, "$json`n")
            }
            catch {}

            Close-UniDash -Success $true
            Invoke-SuccessChime

            Remove-Item -LiteralPath $demucsOutput -Force -Recurse -ErrorAction SilentlyContinue
            $htDemucsTemp = Join-Path $TEMP_DIR "htdemucs"
            if ((Get-ChildItem -LiteralPath $htDemucsTemp -ErrorAction SilentlyContinue).Count -eq 0) {
                Remove-Item -LiteralPath $htDemucsTemp -Force -ErrorAction SilentlyContinue
            }
        }
        else {
            Write-Host "[WARNING] Output folder not found - checked $demucsOutput" -ForegroundColor Yellow
            Write-Log "FAILED: Demucs exited successfully but produced no output folder at $demucsOutput"
            Close-UniDash -Success $false -Message "Demucs output folder missing"
            return $false
        }
        return $true
    }
    else {
        Close-UniDash -Success $false -Message "Demucs failed (exit $exitCode)"
        Write-Log "FAILED: Exit code $exitCode"
        return $false
    }
}

# ============================================
# Main
# ============================================
try {
# Check if bundled Python and Demucs are available
if (-not (Test-Path -LiteralPath $BUNDLED_PYTHON)) {
    Write-Host "[ERROR] Bundled Python not found at: $BUNDLED_PYTHON" -ForegroundColor Red
        Write-Host "Run install_demucs.cmd in Tools\Demucs first." -ForegroundColor Yellow
        Exit-WithPause 1
    }

    & $DEMUCS_CMD -m demucs --help 2>&1 | Out-Null
    if ($LASTEXITCODE -ne 0) {
    Write-Host "[ERROR] Demucs not installed in bundled Python." -ForegroundColor Red
        Write-Host "Run install_demucs.cmd in Tools\Demucs first." -ForegroundColor Yellow
        Exit-WithPause 1
    }

    # Check for input files
    if (-not $InputFiles -or $InputFiles.Count -eq 0) {
        Write-Header
        Write-Host "[ERROR] No files provided." -ForegroundColor Red
        Write-Host ""
        Write-Host "Usage:" -ForegroundColor Yellow
        Write-Host "  StemRip.ps1 <file> [preset]" -ForegroundColor White
        Write-Host ""
        Write-Host "Supports audio (.mp3, .wav, .flac, .m4a, .aac) and video (.mp4, .mkv, .avi, .mov)" -ForegroundColor DarkGray
        Write-Host ""
        Write-Host "Presets:" -ForegroundColor Yellow
        Write-Host "  1                    All 4 stems" -ForegroundColor DarkGray
        Write-Host "  2                    Vocals only" -ForegroundColor DarkGray
        Write-Host "  vocals drums bass    Specific stems" -ForegroundColor DarkGray
        Write-Host ""
        Exit-WithPause 1
    }

    # Ensure output directory exists
    if (-not (Test-Path -LiteralPath $DEFAULT_OUTPUT)) {
        New-Item -ItemType Directory -Path $DEFAULT_OUTPUT -Force | Out-Null
    }

    # Show header and file list
    Write-Header
    Write-Host "Files to process:" -ForegroundColor Yellow
    foreach ($file in $InputFiles) {
        $name = Split-Path (Get-NormalizedPath $file) -Leaf
        $isVideo = Test-IsVideoFile (Get-NormalizedPath $file)
        if ($isVideo) { $typeTag = " [VIDEO]" } else { $typeTag = "" }
        Write-Host "  - $name$typeTag" -ForegroundColor White
    }
    Write-Host ""

    # Check for command line preset
    if ($StemPreset) { $presetRef = $StemPreset[0].ToLower().Trim() } else { $presetRef = "" }
    $parsedPreset = ConvertTo-StemPreset $StemPreset

    if ($presetRef -eq "3" -or $presetRef -eq "instrumental") {
        $stemsToRip = @("vocals")
        $instrumentalMode = $true
        Write-Host "Preset: " -NoNewline -ForegroundColor Cyan
        Write-Host "Instrumental (strip vocals)" -ForegroundColor White
        Write-Host ""
    }
    elseif ($parsedPreset) {
        $stemsToRip = $parsedPreset
        $instrumentalMode = $false
        $stemDisplay = $stemsToRip -replace "other", "instruments"
        Write-Host "Preset: " -NoNewline -ForegroundColor Cyan
        Write-Host ($stemDisplay -join ", ") -ForegroundColor White
        Write-Host ""
    }
    else {
        # No preset - show interactive menu
        $instrumentalMode = $false
        while (-not $stemsToRip) {
            Show-MainMenu
            $mainChoice = Read-Host "Enter choice"
            
            if ($mainChoice -eq 'Q' -or $mainChoice -eq 'q') {
                Write-Host "Cancelled." -ForegroundColor Yellow
                exit 0
            }
            
            switch ($mainChoice) {
                "1" {
                    # Vocals only
                    $stemsToRip = @("vocals")
                }
                "2" {
                    # All 4 stems
                    $stemsToRip = $ALL_STEMS
                }
                "3" {
                    # Instrumental (strip vocals) - special mode
                    $stemsToRip = @("vocals")  # Use two-stems mode
                    $instrumentalMode = $true
                }
                "4" {
                    # Pick specific stems
                    $pickerDone = $false
                    while (-not $pickerDone) {
                        Show-StemPicker
                        $stemInput = Read-Host "Enter stem numbers (or B to go back)"
                        
                        if ($stemInput -eq 'B' -or $stemInput -eq 'b') {
                            Write-Header
                            Write-Host "Files to process:" -ForegroundColor Yellow
                            foreach ($file in $InputFiles) {
                                $name = Split-Path (Get-NormalizedPath $file) -Leaf
                                Write-Host "  - $name" -ForegroundColor White
                            }
                            Write-Host ""
                            $pickerDone = $true
                        }
                        else {
                            $parsed = Get-StemSelection $stemInput
                            if ($parsed -and $parsed.Count -gt 0) {
                                $stemsToRip = $parsed
                                $pickerDone = $true
                            }
                            else {
                                Write-Host "Invalid input. Enter numbers 1-4 (e.g., 13 for vocals+bass)" -ForegroundColor Red
                            }
                        }
                    }
                }
                default {
                    Write-Host "Invalid choice. Try again." -ForegroundColor Red
                }
            }
        }
    }
    # Confirm selection
    if ($instrumentalMode) {
        Write-Host ""
        Write-Host "Mode: " -NoNewline -ForegroundColor Cyan
        Write-Host "Instrumental (strip vocals, output as MP3)" -ForegroundColor White
    }
    else {
        $stemDisplay = $stemsToRip -replace "other", "instruments"
        Write-Host ""
        Write-Host "Ripping: " -NoNewline -ForegroundColor Cyan
        Write-Host ($stemDisplay -join ", ") -ForegroundColor White
    }

    # Process each file
    $successCount = 0
    $totalCount = $InputFiles.Count

    foreach ($file in $InputFiles) {
        $normalizedPath = Get-NormalizedPath $file
        $tempAudioToCleanup = $null
        $audioToProcess = $normalizedPath
            
        # If video file, extract audio first
        if (Test-IsVideoFile $normalizedPath) {
            $tempAudioToCleanup = Get-AudioFromVideo $normalizedPath
            if (-not $tempAudioToCleanup) {
                Write-Host "[ERROR] Failed to extract audio from video" -ForegroundColor Red
                continue
            }
            $audioToProcess = $tempAudioToCleanup
        }
            
        # Process the audio file
        $originalBaseName = [IO.Path]::GetFileNameWithoutExtension($normalizedPath)
        $result = Invoke-StemSeparation -FilePath $audioToProcess -StemsWanted $stemsToRip -OriginalBaseName $originalBaseName -InstrumentalMode:$instrumentalMode
        if ($result) { $successCount++ }
            
        # Cleanup temp audio if extracted from video
        if ($tempAudioToCleanup -and (Test-Path -LiteralPath $tempAudioToCleanup)) {
            Remove-Item -LiteralPath $tempAudioToCleanup -Force -ErrorAction SilentlyContinue
            Write-Host "  [CLEANUP] Removed temp audio" -ForegroundColor DarkGray
        }
    }

    # Summary
    Write-Host ""
    Write-Host "============================================" -ForegroundColor Cyan
    Write-Host "Completed: $successCount / $totalCount files" -ForegroundColor $(if ($successCount -eq $totalCount) { "Green" } else { "Yellow" })
    if ($instrumentalMode) { $outputFolder = $INSTRUMENTAL_OUTPUT } else { $outputFolder = $DEFAULT_OUTPUT }
    Write-Host "Output: $outputFolder" -ForegroundColor White
    Write-Host "============================================" -ForegroundColor Cyan
    Write-Host ""
    
    if (-not $NoOpen) {
        Write-Host "[OPEN] Opening output folder..." -ForegroundColor Cyan
        Open-StemRipOutputFolder $outputFolder
    }
    
    # Success: auto-close (no pause)
}
catch {
    Write-Host ""
    Write-Host "============================================" -ForegroundColor Red
    Write-Host "FATAL ERROR" -ForegroundColor Red
    Write-Host "============================================" -ForegroundColor Red
    Write-Host "$($_.Exception.Message)" -ForegroundColor Red
    Write-Host ""
    Write-Host "Location: $($_.InvocationInfo.ScriptName):$($_.InvocationInfo.ScriptLineNumber)" -ForegroundColor DarkGray
    Write-Host ""
    Exit-WithPause 1
}
