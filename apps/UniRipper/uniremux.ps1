<#
UniRemux.ps1 - Standalone DCD Remuxer functionality in PowerShell
Direct execution: powershell -ExecutionPolicy Bypass -File "UniRemux.ps1" [args]
Based on dcd-remuxer-cli.js but adapted for UniRipper integration
Canonical compatibility engine inside UniRipper App.
#>

param(
  [Parameter(ValueFromRemainingArguments = $true, Position = 0)]
  [string[]] $InputPaths,
  [switch] $Help,
  [string] $OutputPath,
  [switch] $NoOpen
)

$ErrorActionPreference = 'Stop'

# Version and configuration
. (Join-Path $PSScriptRoot 'Core\UniRipper.Common.ps1')
$config = Get-UniRipperConfig
$profile = Initialize-UniRipperProfile
$SCRIPT_VERSION = '1.1.2'
$FFMPEG_TOOLS_DIR = Resolve-UniRipperToolRoot $config

function Resolve-UniRemuxOutputPath {
  param([string] $PathValue)
  if ([string]::IsNullOrWhiteSpace($PathValue)) { return $null }
  $expanded = [Environment]::ExpandEnvironmentVariables($PathValue.Trim('"').Trim("'").Trim())
  if ([IO.Path]::IsPathRooted($expanded)) { return $expanded }
  return $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($expanded)
}

$outputOverride = Resolve-UniRemuxOutputPath $OutputPath
if ($outputOverride -and -not (Test-Path -LiteralPath $outputOverride)) {
  New-Item -ItemType Directory -Path $outputOverride -Force | Out-Null
}

# Logging
$logDir = Join-Path $profile.Logs 'UniRemux'
if (-not (Test-Path -LiteralPath $logDir)) { New-Item -ItemType Directory -Path $logDir -Force | Out-Null }
$logFile = Join-Path $logDir "uniremux_$([DateTime]::Now.ToString('yyyy-MM-dd'))_$PID.log"

function Write-Log {
  param([string] $Level, [string] $Message)
  $timestamp = [DateTime]::Now.ToString('yyyy-MM-dd HH:mm:ss')
  $logEntry = "[$timestamp] [$Level] $Message"
  Write-Host $logEntry
  [IO.File]::AppendAllText($logFile, "$logEntry`r`n", [Text.Encoding]::UTF8)
}

function Get-ToolPath {
  param([string] $ToolName)
  $toolPath = Join-Path $FFMPEG_TOOLS_DIR $ToolName
  if (-not ([System.IO.File]::Exists($toolPath))) {
    throw "$ToolName not found at $toolPath. Ensure it's in $FFMPEG_TOOLS_DIR"
  }
  return $toolPath
}

function Test-MediaValid {
  param([string] $FilePath)
  
  # Validate media file using ffprobe (~50-100ms, reads header only)
  $ffprobePath = Join-Path $FFMPEG_TOOLS_DIR 'ffprobe.exe'
  if (-not [IO.File]::Exists($ffprobePath)) { return $true }
  
  try {
    $result = & $ffprobePath -v error -show_entries format=duration -of csv=p=0 $FilePath 2>&1
    if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($result)) { return $false }
    return $true
  }
  catch { return $false }
}

function Get-SanitizedFilename {
  param([string] $Name)
  if ([string]::IsNullOrWhiteSpace($Name)) { return 'invalid_filename' }

  # Standard invalid chars (including colon)
  $pattern = '[<>:"/\\|?*\x00-\x1F]'

  # Replace invalid chars, full-width colon, clean spaces/dots
  $sanitized = $Name -replace $pattern, '_' `
    -replace '\uFF1A', '_' `
    -replace '\s+', ' ' `
    -replace '^\.+|\.+$', '' `
    -replace '^\s+|\s+$', ''

  if ([string]::IsNullOrWhiteSpace($sanitized)) { return 'invalid_filename' }
  return $sanitized.Substring(0, [Math]::Min(180, $sanitized.Length))
}

function Get-NormalizedInputPath {
  param([string] $InputPath)
  if ([string]::IsNullOrWhiteSpace($InputPath)) { throw 'Invalid input path' }
  $normalized = $InputPath -replace '^"|"$', '' -replace '\\+', '\' -replace '^\s+|\s+$', ''
  if (-not [IO.Path]::IsPathRooted($normalized)) {
    $resolved = Resolve-Path -LiteralPath $normalized -ErrorAction SilentlyContinue
    if ($resolved) { $normalized = $resolved.Path } else { $normalized = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($InputPath) }
  }
  return $normalized
}

function Get-MediaInfo {
  param([string] $FilePath)
  $normalizedPath = Get-NormalizedInputPath $FilePath
  $ffprobePath = Get-ToolPath 'ffprobe.exe'
  
  $ffprobeArgs = @(
    '-v', 'error',
    '-show_entries', 'stream=codec_name,width,height,avg_frame_rate,duration,codec_type,bit_rate',
    '-show_entries', 'format=duration',
    '-of', 'json', $normalizedPath
  )
  
  try {
    $result = & $ffprobePath @ffprobeArgs 2>&1
    if ($LASTEXITCODE -ne 0) {
      throw "ffprobe failed for $(Split-Path $normalizedPath -Leaf) (code $LASTEXITCODE)"
    }
    
    $info = $result | ConvertFrom-Json
    $videoStream = if ($info.streams) { $info.streams | Where-Object { $_.codec_type -eq 'video' } | Select-Object -First 1 } else { $null }
    $audioStream = if ($info.streams) { $info.streams | Where-Object { $_.codec_type -eq 'audio' } | Select-Object -First 1 } else { $null }
    $duration = if ($videoStream) { [double]$videoStream.duration } elseif ($info.format.duration) { [double]$info.format.duration } else { 0 }
    
    return @{
      Video    = $videoStream
      Audio    = $audioStream
      Duration = $duration
    }
  }
  catch {
    throw "Failed to parse ffprobe output for $(Split-Path $FilePath -Leaf): $($_.Exception.Message)"
  }
}

function Get-VideoEncoderArgs {
  # Check for AMD AMF support (fast + quality on AMD GPUs)
  $ffmpegPath = Join-Path $FFMPEG_TOOLS_DIR 'ffmpeg.exe'
  $hasAmf = (& $ffmpegPath -hide_banner -encoders 2>&1) -match 'h264_amf'
  
  if ($hasAmf) {
    Write-Log "INFO" "[Encoder] Using AMD AMF hardware acceleration"
    return @('-c:v', 'h264_amf', '-quality', 'quality', '-rc', 'cqp', '-qp_i', '25', '-qp_p', '25', '-pix_fmt', 'yuv420p')
  }
  
  # Fallback: fast CPU encoding (works on Intel/any system)
  Write-Log "INFO" "[Encoder] Using libx264 CPU encoding (fast preset)"
  return @('-c:v', 'libx264', '-preset', 'fast', '-crf', '30', '-pix_fmt', 'yuv420p', '-profile:v', 'high', '-level', '4.0')
}

function Get-GlobalPresetArgs {
  return (Get-VideoEncoderArgs) + @('-vf', 'pad=ceil(iw/2)*2:ceil(ih/2)*2', '-c:a', 'aac', '-b:a', '192k', '-movflags', 'faststart')
}

function Invoke-RemuxFile {
  param([string] $InputPath)
  
  $normalizedPath = Get-NormalizedInputPath $InputPath
  
  # Validate input file before processing
  if (-not (Test-MediaValid $normalizedPath)) {
    Write-Log "ERROR" "Invalid or corrupt media file: $(Split-Path $normalizedPath -Leaf)"
    return $false
  }
  
  Write-Log "INFO" "--- Starting Remux: $(Split-Path $normalizedPath -Leaf) ---"
  Write-Log "INFO" "Press Ctrl+C to abort safely."
  
  $outputDir = if ($outputOverride) { $outputOverride } else { Split-Path $normalizedPath -Parent }
  $baseName = [IO.Path]::GetFileNameWithoutExtension($normalizedPath)
  $outputFilenameBase = "$(Get-SanitizedFilename $baseName)_remuxed"
  $outputPath = Join-Path $outputDir "$outputFilenameBase.mp4"
  
  $counter = 0
  while ([IO.File]::Exists($outputPath)) {
    $counter++
    $outputPath = Join-Path $outputDir "$outputFilenameBase`_$counter.mp4"
  }
  
  # NOTE: Cleanup is handled locally within this function's catch block.
  # We do NOT use a global variable because that pattern is dangerous:
  # if something unrelated fails later, a global handler might delete a completed file.
  
  try {
    # Get media info
    $mediaInfo = $null
    $duration = 0
    try {
      $mediaInfo = Get-MediaInfo $normalizedPath
      $duration = $mediaInfo.Duration
      
      if ($mediaInfo.Video) {
        if ($mediaInfo.Video.avg_frame_rate) {
          $parts = $mediaInfo.Video.avg_frame_rate -split '/'
          if ($parts.Count -eq 2) {
            $fps = [math]::Round([int]$parts[0] / [int]$parts[1], 2)
          }
          else { $fps = 'N/A' }
        }
        else { $fps = 'N/A' }
        $videoInfo = "$($mediaInfo.Video.codec_name) ($($mediaInfo.Video.width)x$($mediaInfo.Video.height) @ ${fps}fps), Duration: $($duration.ToString('F1'))s"
        Write-Log "INFO" "[Input Info] Video: $videoInfo"
      }
      
      if ($mediaInfo.Audio) {
        if ($mediaInfo.Audio.bit_rate) { $bitrate = [math]::Round([int]$mediaInfo.Audio.bit_rate / 1000, 0) } else { $bitrate = 'N/A' }
        Write-Log "INFO" "[Input Info] Audio: $($mediaInfo.Audio.codec_name) (${bitrate}kbps)"
      }
    }
    catch {
      Write-Log "WARN" "[FFprobe] Could not get detailed info for $(Split-Path $normalizedPath -Leaf): $($_.Exception.Message)"
    }
    
    # FIX: Explicitly add quotes around paths to handle spaces in PowerShell 5.1 Start-Process
    $ffmpegArgs = @('-i', "`"$normalizedPath`"") + (Get-GlobalPresetArgs) + @('-y', "`"$outputPath`"")

    $ffmpegPath = Get-ToolPath 'ffmpeg.exe'
    Write-Log "INFO" "[FFmpeg] Running command: $ffmpegPath $($ffmpegArgs -join ' ')"
    
    # Real-time progress tracking
    try {
      $pinfo = New-Object System.Diagnostics.ProcessStartInfo
      $pinfo.FileName = $ffmpegPath
      $pinfo.Arguments = $ffmpegArgs -join ' '
      $pinfo.RedirectStandardError = $true
      $pinfo.RedirectStandardOutput = $false
      $pinfo.UseShellExecute = $false
      $pinfo.CreateNoWindow = $true
      
      $process = New-Object System.Diagnostics.Process
      $process.StartInfo = $pinfo
      $process.Start() | Out-Null
      
      $lastPercent = -1
      $stderrBuilder = New-Object System.Text.StringBuilder
      
      while (-not $process.HasExited) {
        $line = $process.StandardError.ReadLine()
        if ($line) {
          [void]$stderrBuilder.AppendLine($line)
          
          # Parse time= from ffmpeg output (format: time=00:01:23.45)
          if ($line -match 'time=(\d{2}):(\d{2}):(\d{2})\.(\d{2})' -and $duration -gt 0) {
            $hours = [int]$Matches[1]
            $mins = [int]$Matches[2]
            $secs = [int]$Matches[3]
            $currentTime = $hours * 3600 + $mins * 60 + $secs
            $percent = [math]::Min(100, [math]::Round(($currentTime / $duration) * 100))
            
            if ($percent -ne $lastPercent) {
              $lastPercent = $percent
              $progressBar = ('=' * [math]::Floor($percent / 5)).PadRight(20)
              Write-Host "`r  Progress: [$progressBar] $percent%  " -NoNewline
            }
          }
        }
      }
      
      # Read any remaining stderr
      $remaining = $process.StandardError.ReadToEnd()
      if ($remaining) { [void]$stderrBuilder.Append($remaining) }
      
      Write-Host ""  # New line after progress bar
      
      $stderrOutput = $stderrBuilder.ToString()
        
      if ($process.ExitCode -eq 0) {
        Write-Log "INFO" "--- Successfully remuxed $(Split-Path $normalizedPath -Leaf) to $(Split-Path $outputPath -Leaf) ---"
        return $outputPath
      }
      else {
        Write-Log "ERROR" "--- Remuxing FAILED for $(Split-Path $normalizedPath -Leaf) (Code: $($process.ExitCode)) ---"
        Write-Log "ERROR" "FFmpeg Stderr:`n$stderrOutput"
        throw "FFmpeg remuxing failed. Exit code $($process.ExitCode)"
      }
    }
    catch {
      throw
    }
  }
  catch {
  Write-Log "WARN" "Aborted/Failed. Cleaning up partial file: $outputPath"
  if (Test-Path -LiteralPath $outputPath) { Remove-Item -LiteralPath $outputPath -Force -ErrorAction SilentlyContinue }
  Write-Log "ERROR" "--- Error processing $(Split-Path $InputPath -Leaf) ---"
  throw $_
  }}

function Show-Help {
  Write-Host "uniremux.ps1 v$SCRIPT_VERSION"
  Write-Host "Usage: .\uniremux.ps1 <input_video_path(s)> [options]"
  Write-Host ""
  Write-Host "Options:"
  Write-Host "  -Help       Show this help message"
  Write-Host "  -OutputPath <folder>  Write remuxed files to this folder"
  Write-Host ""
  Write-Host "Examples:"
  Write-Host "  .\uniremux.ps1 `"C:\Videos\my_clip.mp4`""
  Write-Host "  .\uniremux.ps1 `"C:\Videos\clip1.mkv`" `"C:\Videos\clip2.webm`""
}

function Invoke-SuccessChime {
  Invoke-UniRipperSuccessChime
}

# Main execution
try {
  if ($Help) {
    Show-Help
    exit 0
  }
  
  if (-not $InputPaths -or $InputPaths.Count -eq 0) {
    Write-Host "Usage: .\UniRemux.ps1 <input_video_path(s)>"
    Write-Host "Example: .\UniRemux.ps1 `"C:\Videos\my_clip.mp4`""
    exit 1
  }
  
  Write-Log "INFO" "--- UniRemux.ps1 v$SCRIPT_VERSION ---"
  Write-Log "INFO" "Using Global Preset (H.264/AAC, Original Dimensions)"
  Write-Log "INFO" "Input Files: $($InputPaths.ForEach({ Split-Path (Get-NormalizedInputPath $_) -Leaf }) -join ', ')"
  
  # Validate tools
  $ffmpegPath = Get-ToolPath 'ffmpeg.exe'
  $ffprobePath = Get-ToolPath 'ffprobe.exe'
  Write-Log "INFO" "Tools validated: ffmpeg.exe, ffprobe.exe"
  
  $hadErrors = $false
  
  foreach ($inputPath in $InputPaths) {
    try {
      $normalizedPath = Get-NormalizedInputPath $inputPath
      
      if (-not (Test-Path -LiteralPath $normalizedPath)) {
        Write-Log "ERROR" "Error: Input file not found: $normalizedPath"
        $hadErrors = $true
        continue
      }
      
      if (-not (Test-Path -LiteralPath $normalizedPath -PathType Leaf)) {
        Write-Log "ERROR" "Error: Path is not a file: $normalizedPath"
        $hadErrors = $true
        continue
      }
      
      $result = Invoke-RemuxFile $inputPath
      if ($result) {
        Write-Log "INFO" "Completed: $result"
        # Play success chime INSIDE the per-file handler so any chime failure
        # doesn't bubble up to the global catch and cause unrelated issues
        try { Invoke-SuccessChime } catch { <# ignore chime errors #> }
      }
      else {
        $hadErrors = $true
      }
    }
    catch {
      Write-Log "ERROR" "Failed to remux $(Split-Path $inputPath -Leaf): $($_.Exception.Message)"
      $hadErrors = $true
    }
  }
  
  Write-Log "INFO" "--- Session End ---"
  if ($hadErrors) {
    Write-Log "ERROR" "Some operations failed."
    exit 1
  }
  else {
    Write-Log "INFO" "All completed successfully."
    # Chime already played per-file; no need for final chime
    exit 0
  }
}
catch {
  # Global catch: only for truly unexpected script-level errors (e.g., tool validation failure)
  # File-level cleanup is handled in Invoke-RemuxFile's own catch block.
  # We do NOT attempt to clean up files here because we have no reliable context.
  Write-Log "ERROR" "Critical error: $($_.Exception.Message)"
  exit 1
}
