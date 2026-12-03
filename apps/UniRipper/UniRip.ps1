<#
UniRip.ps1 - UniRipper compatibility media engine
#>

param(
  [switch] $Audio,
  [switch] $NoOpen,
  [string] $OutputPath,
  [Parameter(ValueFromRemainingArguments = $true, Position = 0)]
  [string[]] $Inputs
)

$ErrorActionPreference = 'Stop'

# Dashboard TUI
. "$PSScriptRoot\UniRipperDash.ps1"
. "$PSScriptRoot\Core\UniRipper.Common.ps1"
. "$PSScriptRoot\Core\UniRipper.YtdlpProgress.ps1"

$config = Get-UniRipperConfig
$profile = Initialize-UniRipperProfile
$toolsDir = Resolve-UniRipperToolRoot $config
$ytDlp = Resolve-UniRipperToolPath -Name 'yt-dlp.exe' -Config $config
$ffmpeg = Resolve-UniRipperToolPath -Name 'ffmpeg.exe' -Config $config

$videoOut = Resolve-UniRipperOutputPath -Config $config -Kind video
$musicOut = Resolve-UniRipperOutputPath -Config $config -Kind audio
$instrumentalOut = Resolve-UniRipperOutputPath -Config $config -Kind instrumental
$logsOut = $profile.Logs
$dataOut = $profile.History

function Resolve-UniRipOutputPath {
  param([string] $PathValue)
  if ([string]::IsNullOrWhiteSpace($PathValue)) { return $null }
  $expanded = [Environment]::ExpandEnvironmentVariables($PathValue.Trim('"').Trim("'").Trim())
  if ([IO.Path]::IsPathRooted($expanded)) { return $expanded }
  return $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($expanded)
}

$outputOverride = Resolve-UniRipOutputPath $OutputPath
if ($outputOverride -and -not (Test-Path -LiteralPath $outputOverride)) {
  New-Item -ItemType Directory -Path $outputOverride -Force | Out-Null
}

# Runtime files stay outside the shareable app folder.
# Also ensure configured media output roots exist (video/audio/instrumental).
$localTemp = $profile.Temp
foreach ($dir in @($localTemp, $logsOut, $dataOut, $videoOut, $musicOut, $instrumentalOut)) {
  if (-not [string]::IsNullOrWhiteSpace($dir) -and -not (Test-Path -LiteralPath $dir)) {
    New-Item -ItemType Directory -Path $dir -Force | Out-Null
  }
}

$script:UniRip_LogFile = Join-Path $logsOut ("unirip_{0}.log" -f ([DateTime]::Now.ToString('yyyy-MM-dd')))

function UniRip_Log($level, $text) {
  $text = Protect-UniRipperTextForRecord ([string]$text)
  $line = "[$([DateTime]::Now.ToString('s'))] [$level] $text"
  try { [System.IO.File]::AppendAllText($script:UniRip_LogFile, "$line`n") } catch {}
  if ($script:UD_Active) {
    if ($level -eq 'ERROR' -or $level -eq 'FATAL') {
      Update-UniDash -Status "Error: $text"
    }
    # INFO/DEBUG silently consumed - dashboard shows status
    return
  }
  Write-Host $line
}

# The dashboard swallows ERROR lines, so failures also go to the log file and the job folder.
function UniRip_RecordError([string] $text) {
  $text = Protect-UniRipperTextForRecord $text
  if ($script:UD_Active) { try { [System.IO.File]::AppendAllText($script:UniRip_LogFile, "[$([DateTime]::Now.ToString('s'))] [ERROR] $text`n") } catch {} }
  if ($env:UNIRIPPER_JOB_DIR) { try { [System.IO.File]::WriteAllText((Join-Path $env:UNIRIPPER_JOB_DIR 'unirip-error.txt'), $text) } catch {} }
}

function UniRip_PauseOnError([int] $code = 1) {
  if ($env:UNIRIPPER_JOB_LAUNCHER -ne '1' -and [bool]$config.behavior.holdOnError -and $env:UNIRIPPER_NO_DASH -ne '1' -and $Host -and $Host.UI -and $Host.UI.RawUI) {
    Write-Host "Error occurred. Press Enter to continue..."
    try { [Console]::ReadLine() } catch {}
  }
  exit $code
}

function UniRip_SafeName([string] $name) {
  if ([string]::IsNullOrWhiteSpace($name)) { return 'download' }
  # Single regex replace is faster than StringBuilder loop
  $safe = ($name -replace '[<>:"/\\|?*\x00-\x1F]', ' ' -replace '\s+', ' ').Trim()
  if ([string]::IsNullOrWhiteSpace($safe)) { return 'download' }
  return $safe.Substring(0, [Math]::Min(180, $safe.Length))
}

function UniRip_ResolveConflict($base, $ext) {
  $n = 0; $cand = "$base.$ext"
  # [IO.File]::Exists is faster than Test-Path cmdlet
  while ([System.IO.File]::Exists($cand)) { $n++; $cand = "${base}_$n.$ext" }
  return $cand
}

function UniRip_ValidateMedia([string]$path) {
  # Validate media file using ffprobe (~50-100ms, reads header only)
  $ffprobe = Resolve-UniRipperToolPath -Name 'ffprobe.exe' -Config $config
  if (-not [IO.File]::Exists($ffprobe)) { return $true }
  
  try {
    $result = & $ffprobe -v error -show_entries format=duration -of csv=p=0 $path 2>&1
    if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($result)) { return $false }
    return $true
  }
  catch { return $false }
}

function Invoke-SuccessChime {
  Invoke-UniRipperSuccessChime
}

function UniRip_GetExplorerLocationUrl {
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

function UniRip_FindExplorerWindowForFolder {
  param(
    [object] $Shell,
    [string] $FolderPath
  )

  $targetUrl = UniRip_GetExplorerLocationUrl $FolderPath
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

function UniRip_FocusExplorerWindow {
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

function UniRip_OpenOutputFolder {
  param(
    [string] $FolderPath,
    [string] $SelectPath
  )

  if ([string]::IsNullOrWhiteSpace($FolderPath) -or -not (Test-Path -LiteralPath $FolderPath -PathType Container)) { return $false }

  try {
    $shell = New-Object -ComObject Shell.Application
    $existingWindow = UniRip_FindExplorerWindowForFolder $shell $FolderPath
    if ($null -ne $existingWindow) {
      UniRip_FocusExplorerWindow $existingWindow
      return $true
    }
  }
  catch { }

  if (-not [string]::IsNullOrWhiteSpace($SelectPath) -and (Test-Path -LiteralPath $SelectPath)) {
    Start-Process -FilePath 'explorer.exe' -ArgumentList @('/select,', $SelectPath) | Out-Null
  }
  else {
    Start-Process -FilePath 'explorer.exe' -ArgumentList @($FolderPath) | Out-Null
  }

  return $true
}

function UniRip_RevealOutput([string]$path) {
  if ([string]::IsNullOrWhiteSpace($path) -or -not (Test-Path -LiteralPath $path)) { return }
  try {
    # PS 5.1: Split-Path -LiteralPath + -Parent is an ambiguous parameter set (throws after a successful rip).
    $folderPath = if (Test-Path -LiteralPath $path -PathType Container) {
      $path
    }
    else {
      [IO.Path]::GetDirectoryName($path)
    }
    if ([string]::IsNullOrWhiteSpace($folderPath)) { return }
    [void](UniRip_OpenOutputFolder -FolderPath $folderPath -SelectPath $path)
  }
  catch {
    UniRip_Log "WARNING" "Could not reveal output in Explorer: $path :: $($_.Exception.Message)"
  }
}

# StartsWith is faster than regex for simple prefix checks
function UniRip_IsUrl([string]$s) { return -not [string]::IsNullOrWhiteSpace($s) -and ($s.StartsWith('http://', [StringComparison]::OrdinalIgnoreCase) -or $s.StartsWith('https://', [StringComparison]::OrdinalIgnoreCase)) }

function UniRip_LooksLikeLocalPath([string]$s) {
  if ([string]::IsNullOrWhiteSpace($s)) { return $false }
  $v = $s.Trim('"').Trim("'").Trim()
  try {
    if ([IO.Path]::IsPathRooted($v)) { return $true }
    if ($v.StartsWith('.\', [StringComparison]::Ordinal) -or $v.StartsWith('./', [StringComparison]::Ordinal)) { return $true }
    if ($v.StartsWith('..\', [StringComparison]::Ordinal) -or $v.StartsWith('../', [StringComparison]::Ordinal)) { return $true }
    if ($v.StartsWith('~\', [StringComparison]::Ordinal) -or $v.StartsWith('~/', [StringComparison]::Ordinal)) { return $true }
    if ($v.Contains('\')) { return $true }

    $ext = [IO.Path]::GetExtension($v)
    if ($ext -match '^\.[A-Za-z0-9]{1,5}$') { return $true }
  }
  catch {
    return $false
  }
  return $false
}

function UniRip_ResolveSearchInput([string]$s) {
  if ([string]::IsNullOrWhiteSpace($s)) { return $null }
  $q = $s.Trim('"').Trim("'").Trim()
  if ([string]::IsNullOrWhiteSpace($q)) { return $null }
  if (UniRip_IsUrl $q) { return $null }
  if (Test-Path -LiteralPath $q) { return $null }
  if (UniRip_LooksLikeLocalPath $q) { return $null }

  $kind = 'search'
  if ($q -match '^(?i)(ytsearch\d*|ytsearchdate\d*|scsearch\d*):(.+)$') {
    $queryUrl = $q
    $queryText = $Matches[2].Trim()
    $kind = 'raw'
  }
  elseif ($q -match '^(?i)(?:album|lp):\s*(.+)$') {
    $queryText = ($Matches[1].Trim() + ' full album')
    $queryUrl = 'ytsearch1:' + $queryText
    $kind = 'album'
  }
  elseif ($q -match '^(?i)(?:song|track):\s*(.+)$') {
    $queryText = ($Matches[1].Trim() + ' official audio')
    $queryUrl = 'ytsearch1:' + $queryText
    $kind = 'song'
  }
  elseif ($q -match '^(?i)(?:query|search):\s*(.+)$') {
    $queryText = $Matches[1].Trim()
    $queryUrl = 'ytsearch1:' + $queryText
    $kind = 'query'
  }
  else {
    $queryText = $q
    $queryUrl = 'ytsearch1:' + $queryText
  }

  if ([string]::IsNullOrWhiteSpace($queryText)) { return $null }
  return @{ QueryUrl = $queryUrl; Query = $queryText; Kind = $kind }
}

function UniRip_ParseProtocol([string]$arg) {
  if ([string]::IsNullOrWhiteSpace($arg)) { return $null }
  $u = $arg.Trim().Trim('"').Trim("'")
  if ($u -match '^(?:unirip):///*(.*)$') {
    $rest = $Matches[1]
    $mode = $null
    $payload = $rest
    if ($rest -match '^(?i)(mp4|audio|mp3|instrumental|stem|vocals|drums|bass|instruments|videostem|remux|rip)/(.*)$') {
      $mode = $Matches[1].ToLowerInvariant()
      $payload = $Matches[2]
      if ($mode -eq 'mp3') { $mode = 'audio' }
    }

    $qp = @{}
    if ($mode -in @('vocals', 'drums', 'bass', 'instruments')) {
      $qp['stems'] = $mode
      $mode = 'stem'
    }

    # Extract protocol-level query params (?stems=..., ?referer=..., ?mode=..., ?format=...)
    while ($payload -match '(?i)[?&](stems|referer|mode|format|output|outputpath)=([^&]+)$') {
      $key = $Matches[1].ToLowerInvariant()
      $val = [Uri]::UnescapeDataString($Matches[2])
      $qp[$key] = $val
      $payload = $payload.Substring(0, $payload.Length - $Matches[0].Length)
    }

    # If payload is percent-encoded, unescape it
    $decoded = [Uri]::UnescapeDataString($payload)
    while ($decoded -match '(?i)[?&](stems|referer|mode|format|output|outputpath)=([^&]+)$') {
      $key = $Matches[1].ToLowerInvariant()
      if (-not $qp.ContainsKey($key)) {
        $qp[$key] = [Uri]::UnescapeDataString($Matches[2])
      }
      $decoded = $decoded.Substring(0, $decoded.Length - $Matches[0].Length)
    }

    return @{ Mode = $mode; Url = $decoded; Query = $qp }
  }
  return $null
}

function ConvertTo-UniRipStemPreset {
  param($Protocol)

  if ($Protocol -and $Protocol.Mode -eq 'instrumental') { return @('3') }
  if (-not $Protocol -or -not $Protocol.Query -or -not $Protocol.Query.stems) { return @('1') }

  $selected = New-Object System.Collections.Generic.List[string]
  foreach ($stem in ([string]$Protocol.Query.stems).Split(',')) {
    $normalized = $stem.Trim().ToLowerInvariant()
    if ($normalized -eq 'other') { $normalized = 'instruments' }
    if ($normalized -in @('vocals', 'drums', 'bass', 'instruments')) {
      if (-not $selected.Contains($normalized)) { $selected.Add($normalized) }
    }
  }

  if ($selected.Count -eq 0) { return @('1') }
  return [string[]]$selected.ToArray()
}

function Split-UniRipInlineOptions {
  param([string[]] $RawInputs)

  $media = New-Object System.Collections.Generic.List[string]
  $i = 0
  while ($i -lt $RawInputs.Count) {
    $current = [string]$RawInputs[$i]
    if ($current -eq '-OutputPath') {
      if (($i + 1) -lt $RawInputs.Count) {
        $script:OutputPath = [string]$RawInputs[$i + 1]
        $i += 2
        continue
      }
      $i++
      continue
    }
    elseif ($current -match '^-OutputPath\s+(.+)$') {
      $script:OutputPath = $Matches[1].Trim('"').Trim("'").Trim()
      $i++
      continue
    }
    elseif ($current -eq '-NoOpen') {
      $script:NoOpen = $true
      $i++
      continue
    }
    elseif ($current -eq '-Audio') {
      $script:UniRip_InlineAudio = $true
      $i++
      continue
    }
    $media.Add($current)
    $i++
  }

  return [string[]]$media.ToArray()
}

function UniRip_ApplyYtdlpLineToDash($parsed, $state) {
  if (-not $parsed) { return }
  $step = 1
  switch -Regex ($state.Phase) {
    'extracting' { $step = 0 }
    'downloading' { $step = 1 }
    'merging' { $step = 2 }
    'post-processing' { $step = 2 }
    'error' { $step = 1 }
    default { $step = 1 }
  }
  $status = Format-UniRipYtdlpDashStatus -State $state
  $progressText = Format-UniRipYtdlpDashProgressText -State $state
  $pct = if ([double]::IsNaN([double]$state.Percent)) { [double]::NaN } else { [double]$state.Percent }
  $speed = if ($state.SpeedText) { [string]$state.SpeedText } else { $null }
  $eta = if ($state.EtaText) { [string]$state.EtaText } else { $null }
  Update-UniDash -Step $step -Status $status -Percent $pct -Speed $speed -ETA $eta -ProgressText $progressText
}

function UniRip_WriteYtdlpFailureEvidence($allOutput, $state, [string]$endReason) {
  $state.EndReason = $endReason
  $evidence = Get-UniRipYtdlpFailureEvidence -Lines $allOutput -State $state -EndReason $endReason
  [void](Write-UniRipYtdlpJobEvidence -Evidence $evidence)
  return $evidence
}

function UniRip_ProbeLiveMetadata([string]$ytDlpPath, [string[]]$commonPrefix, [string]$url, [string]$workDir) {
  $probeArgs = @($commonPrefix) + @(
    '--skip-download',
    '--no-playlist',
    '--no-warnings',
    '--print', '%(is_live)s|%(live_status)s'
  ) + @($url)

  $argStr = ($probeArgs | ForEach-Object {
    if ($_ -match '[ \t"\\]') { '"' + ($_ -replace '"', '\"') + '"' } else { $_ }
  }) -join ' '

  $psi = New-Object System.Diagnostics.ProcessStartInfo
  $psi.FileName = $ytDlpPath
  $psi.Arguments = $argStr
  $psi.WorkingDirectory = $workDir
  $psi.RedirectStandardOutput = $true
  $psi.RedirectStandardError = $true
  $psi.UseShellExecute = $false
  $psi.CreateNoWindow = $true
  $pathParts = @($toolsDir, (Join-Path $toolsDir 'deno')) + @($env:PATH -split ';' | Where-Object { $_ })
  $psi.EnvironmentVariables['PATH'] = (($pathParts | Select-Object -Unique) -join ';')

  $p = New-Object System.Diagnostics.Process
  $p.StartInfo = $psi
  $null = $p.Start()
  try {
    # Drain both pipes concurrently; a blocking read would bypass the deadline.
    $stdoutTask = $p.StandardOutput.ReadToEndAsync()
    $stderrTask = $p.StandardError.ReadToEndAsync()
    $deadline = [datetime]::UtcNow.AddSeconds(60)
    while (-not ($p.HasExited -and $stdoutTask.IsCompleted -and $stderrTask.IsCompleted)) {
      if ([datetime]::UtcNow -ge $deadline) {
        Stop-UniRipProcessTree -Process $p
        throw 'Live-metadata probe timed out after 60s.'
      }
      Start-Sleep -Milliseconds 100
    }
    $stdout = $stdoutTask.GetAwaiter().GetResult()
    $stderr = $stderrTask.GetAwaiter().GetResult()
    $probeExitCode = $p.ExitCode
  }
  finally {
    if (-not $p.HasExited) { Stop-UniRipProcessTree -Process $p }
    $p.Dispose()
  }
  $line = (($stdout -split "`r?`n") | Where-Object { -not [string]::IsNullOrWhiteSpace($_) } | Select-Object -Last 1)
  if ($probeExitCode -ne 0) {
    $err = Protect-UniRipperTextForRecord (($stderr -split "`r?`n" | Select-Object -Last 3) -join ' ')
    throw "Live-metadata probe failed (exit ${probeExitCode}): $err"
  }
  if ([string]::IsNullOrWhiteSpace($line)) {
    return [pscustomobject]@{ IsLive = 'NA'; LiveStatus = ''; IsLiveSource = $false }
  }
  return ConvertFrom-UniRipYtdlpLiveProbeLine -Line $line
}

function UniRip_YtdlpDash([string]$ytDlpPath, [string[]]$dlArgs, [string]$workDir, $watchSettings = $null) {
  if (-not $watchSettings) { $watchSettings = Get-UniRipYtdlpDownloadWatchSettings -Config $config }

  # Ensure machine-readable progress templates are present (caller may already add them).
  $effectiveArgs = [System.Collections.Generic.List[string]]@($dlArgs)
  if (-not ($effectiveArgs -contains '--progress-template')) {
    foreach ($a in (Get-UniRipYtdlpProgressTemplateArgs)) { $effectiveArgs.Add($a) }
  }

  # Build argument string from the array (child still receives an argv array at the PS layer).
  $argStr = ($effectiveArgs | ForEach-Object {
    if ($_ -match '[ \t"\\]') { '"' + ($_ -replace '"', '\"') + '"' } else { $_ }
  }) -join ' '

  $psi = New-Object System.Diagnostics.ProcessStartInfo
  $psi.FileName             = $ytDlpPath
  $psi.Arguments            = $argStr
  $psi.WorkingDirectory     = $workDir
  $psi.RedirectStandardOutput = $true
  $psi.RedirectStandardError  = $true
  $psi.UseShellExecute        = $false
  $psi.CreateNoWindow         = $true
  $pathParts = @($toolsDir, (Join-Path $toolsDir 'deno')) + @($env:PATH -split ';' | Where-Object { $_ })
  $psi.EnvironmentVariables['PATH'] = (($pathParts | Select-Object -Unique) -join ';')

  $p = New-Object System.Diagnostics.Process
  $p.StartInfo = $psi
  $p.EnableRaisingEvents = $true

  # PS 5.1 FIX: Use Register-ObjectEvent instead of .add_OutputDataReceived()
  # In PS 5.1, .add_*() event handlers run in a separate runspace where $script: is inaccessible.
  # Event actions have their own module scope; pass the shared queue explicitly.
  $script:UniRip_Q = New-Object System.Collections.Concurrent.ConcurrentQueue[string]
  $allOutput = New-Object System.Collections.Generic.List[string]
  $state = New-UniRipYtdlpProgressState
  $startedUtc = [datetime]::UtcNow
  $stallNoted = $false
  $endReason = ''

  $outEvent = Register-ObjectEvent -InputObject $p -EventName OutputDataReceived -MessageData $script:UniRip_Q -Action {
    if ($null -ne $EventArgs.Data) { $Event.MessageData.Enqueue($EventArgs.Data) }
  }
  $errEvent = Register-ObjectEvent -InputObject $p -EventName ErrorDataReceived -MessageData $script:UniRip_Q -Action {
    if ($null -ne $EventArgs.Data) { $Event.MessageData.Enqueue($EventArgs.Data) }
  }

  $p.Start() | Out-Null
  $p.BeginOutputReadLine()
  $p.BeginErrorReadLine()

  Update-UniDash -Step 0 -Status 'extracting  |  connecting to source...'

  try {
    [string]$line = ''

    # Poll every 120ms to drain output; spinner animates on its own slower interval.
    while (-not $p.WaitForExit(120)) {
      $now = [datetime]::UtcNow
      while ($script:UniRip_Q.TryDequeue([ref]$line)) {
        $allOutput.Add($line)
        $parsed = ConvertFrom-UniRipYtdlpProgressLine -Line $line
        if ($parsed) {
          [void](Update-UniRipYtdlpProgressState -State $state -Parsed $parsed -UtcNow $now)
          if ($parsed.Meaningful) {
            UniRip_ApplyYtdlpLineToDash -parsed $parsed -state $state
            $stallNoted = $false
          }
        }
      }

      $stall = Test-UniRipYtdlpStall -State $state -UtcNow $now -WarnSeconds ([int]$watchSettings.StallWarnSeconds) -AbortSeconds ([int]$watchSettings.StallAbortSeconds)
      if ($stall.Abort) {
        $endReason = "stalled - no data for $($stall.IdleSeconds)s (limit $($stall.AbortSeconds)s); stopped yt-dlp"
        $state.EndReason = $endReason
        Update-UniDash -Status $endReason
        Stop-UniRipProcessTree -Process $p
        break
      }
      if ($stall.Stalled -and -not $stallNoted) {
        $stallNoted = $true
        Update-UniDash -Status ("stalled - no data for {0}s" -f $stall.IdleSeconds)
      }

      $liveCap = [int]$watchSettings.LiveMaxDurationSeconds
      if ($liveCap -gt 0 -and ($now - $startedUtc).TotalSeconds -ge $liveCap) {
        $endReason = "live duration cap reached (${liveCap}s); stopped yt-dlp"
        $state.EndReason = $endReason
        Update-UniDash -Status $endReason
        Stop-UniRipProcessTree -Process $p
        break
      }

      Spin-UniDash
    }
  }
  finally {
    # Final flush
    Start-Sleep -Milliseconds 150
    while ($script:UniRip_Q.TryDequeue([ref]$line)) {
      $allOutput.Add($line)
      $parsed = ConvertFrom-UniRipYtdlpProgressLine -Line $line
      if ($parsed) {
        [void](Update-UniRipYtdlpProgressState -State $state -Parsed $parsed)
        if ($parsed.Meaningful) { UniRip_ApplyYtdlpLineToDash -parsed $parsed -state $state }
      }
    }
    if ($p -and -not $p.HasExited) { $p.WaitForExit(5000) | Out-Null }
    if ($p -and -not $p.HasExited) { Stop-UniRipProcessTree -Process $p }
    # Cleanup event subscriptions
    Unregister-Event -SourceIdentifier $outEvent.Name -ErrorAction SilentlyContinue
    Unregister-Event -SourceIdentifier $errEvent.Name -ErrorAction SilentlyContinue
    Remove-Job -Id $outEvent.Id -Force -ErrorAction SilentlyContinue
    Remove-Job -Id $errEvent.Id -Force -ErrorAction SilentlyContinue
  }

  $exitCode = if ($p -and $p.HasExited) { [int]$p.ExitCode } else { -1 }
  $retainToolOutput = $false
  try { $retainToolOutput = [bool]$config.privacy.retainToolOutput } catch { }

  if ($endReason) {
    $evidence = UniRip_WriteYtdlpFailureEvidence -allOutput $allOutput -state $state -endReason $endReason
    throw ("yt-dlp stopped: {0}`nLast progress: {1}" -f $endReason, (Format-UniRipYtdlpDashProgressText -State $state))
  }

  if ($exitCode -ne 0) {
    $errorStr = ($allOutput | Where-Object { $_ -match 'ERROR:|error:' }) -join "`n"
    if ($errorStr -match 'Sign in to confirm your age') {
      $errorStr = "ERROR: Content is age-restricted. Configure a private cookies file with 'uniripper config' or use a browser to acquire the file."
    }
    elseif (-not $errorStr) {
      $errorStr = ($allOutput | Select-Object -Last 5) -join "`n"
    }
    $endReason = "yt-dlp failed (exit $exitCode)"
    [void](UniRip_WriteYtdlpFailureEvidence -allOutput $allOutput -state $state -endReason $endReason)
    throw "${endReason}:`n$errorStr"
  }

  if ($retainToolOutput -and $env:UNIRIPPER_JOB_DIR) {
    $okEvidence = Get-UniRipYtdlpFailureEvidence -Lines $allOutput -State $state -EndReason 'succeeded' -TailCount 200
    [void](Write-UniRipYtdlpJobEvidence -Evidence $okEvidence)
  }

  return $exitCode
}

function UniRip_Download([string]$url, [string]$workDir, [string]$referer = '', [switch]$audioOnly) {
  $jsRuntime = Resolve-UniRipperJsRuntimeSpec -Config $config
  $commonPrefix = @('--ffmpeg-location', $toolsDir)
  if ($jsRuntime) {
    $commonPrefix = @('--js-runtimes', $jsRuntime) + $commonPrefix
  }
  else {
    UniRip_Log "WARNING" "No JS runtime found (bundled tools\\deno or PATH deno/node/bun). YouTube may fail with 403."
  }

  $watchSettings = Get-UniRipYtdlpDownloadWatchSettings -Config $config
  $progressArgs = Get-UniRipYtdlpProgressTemplateArgs

  # Live gate: probe metadata before download. Fail closed unless a duration cap is configured.
  Update-UniDash -Step 0 -Status 'extracting  |  checking whether source is live...'
  $liveProbe = UniRip_ProbeLiveMetadata -ytDlpPath $ytDlp -commonPrefix $commonPrefix -url $url -workDir $workDir
  if ($liveProbe.IsLiveSource) {
    if ([int]$watchSettings.LiveMaxDurationSeconds -le 0) {
      $msg = "Live source refused (is_live=$($liveProbe.IsLive), live_status=$($liveProbe.LiveStatus)). Set download.liveMaxDurationSeconds > 0 to allow a capped live capture."
      $probeState = New-UniRipYtdlpProgressState
      $probeState.Phase = 'extracting'
      $probeState.LastMeaningfulLine = Protect-UniRipperTextForRecord $msg
      [void](UniRip_WriteYtdlpFailureEvidence -allOutput @($msg) -state $probeState -endReason $msg)
      throw $msg
    }
    UniRip_Log "INFO" "Live source allowed with duration cap $($watchSettings.LiveMaxDurationSeconds)s."
    Update-UniDash -Status ("extracting  |  live source; cap {0}s" -f $watchSettings.LiveMaxDurationSeconds)
  }

  if ($audioOnly) {
    # Audio-only download - extract and convert to MP3
    $dlArgs = $commonPrefix + @(
      '-x',
      '--audio-format', 'mp3',
      '--audio-quality', '0',
      '--embed-metadata',
      '--xattrs',
      '--no-playlist',
      '--no-mtime',
      '--retries', '5',
      '--fragment-retries', '5',
      '-o', '%(title)s.%(ext)s'
    ) + $progressArgs
  }
  else {
    # Prefer h264/aac for direct MP4 compatibility to avoid transcoding
    # Fallback to best video+best audio merged to mp4 if specific codecs aren't available
    $formatSpec = "bv*[vcodec^=avc]+ba[acodec^=mp4a]/b[ext=mp4]/bv*+ba/best"
    
    $dlArgs = $commonPrefix + @(
      '-f', $formatSpec,
      '--merge-output-format', 'mp4',
      '-N', '4',
      '--throttled-rate', '100K',
      '--buffer-size', '16K',
      '--retries', '5',
      '--fragment-retries', '5',
      '--embed-metadata',
      '--xattrs',
      '--no-playlist',
      '--no-mtime',
      '-o', '%(title)s.%(ext)s'
    ) + $progressArgs
  }
  
  # Add referer if provided (helps with 403 errors on protected streams)
  if ($referer) {
    $dlArgs += @('--referer', $referer)
  }
  
  # Credentials are private runtime configuration and never live in the app folder.
  $cookiePath = $null
  if ($config.credentials -and -not [string]::IsNullOrWhiteSpace([string]$config.credentials.cookiesFile)) {
      $cookiePath = Resolve-UniRipperPath -Value ([string]$config.credentials.cookiesFile) -BasePath $profile.Root
  }
  if ($cookiePath) {
      if (-not (Test-Path -LiteralPath $cookiePath -PathType Leaf)) { throw "Configured cookies file not found: $cookiePath" }
      UniRip_Log "INFO" "Using configured private cookies file."
      $dlArgs += @('--cookies', $cookiePath)
  }
  
  $dlArgs += $url
  
  $ytdlpFailed = $false
  $ec = -1
  $ytdlpError = $null
  try {
    $ec = UniRip_YtdlpDash -ytDlpPath $ytDlp -dlArgs $dlArgs -workDir $workDir -watchSettings $watchSettings
    if ($ec -ne 0) { $ytdlpFailed = $true }
  }
  catch {
    $ytdlpFailed = $true
    $ytdlpError = [string]$_.Exception.Message
    if ($ytdlpError -match 'exit (-?\d+)') { $ec = [int]$Matches[1] }
  }

  # === TWITTER FALLBACK ==
  if ($ytdlpFailed -and ($url -match "https?://(?:www\.)?(?:twitter|x)\.com/")) {
      UniRip_Log "WARNING" "yt-dlp failed on Twitter URL. Triggering vxtwitter fallback..."
      try {
          $vxUrl = $url -replace "https?://(?:www\.)?(?:twitter|x)\.com/", "https://api.vxtwitter.com/"
          $response = Invoke-RestMethod -Uri $vxUrl -ErrorAction Stop
          
          if ($response.hasMedia -and $response.media_extended -and $response.media_extended.Count -gt 0) {
              $media = $response.media_extended | Where-Object { $_.type -eq "video" } | Select-Object -First 1
              if ($media) {
                  $remoteUrl = $media.url
                  $fileName = ($response.user_screen_name + "_" + $response.tweetID + ".mp4")
                  $downloadPath = Join-Path $workDir $fileName
                  
                  UniRip_Log "INFO" "Direct MP4 found! Downloading..."
                  Invoke-WebRequest -Uri $remoteUrl -OutFile $downloadPath -ErrorAction Stop
                  UniRip_Log "INFO" "Downloaded file: $downloadPath"
                  return @{ Path = $downloadPath; SafeName = [IO.Path]::GetFileNameWithoutExtension($fileName) }
              }
          }
          UniRip_Log "ERROR" "API Fallback found no valid video in the tweet."
      } catch {
          UniRip_Log "ERROR" "vxtwitter API fallback failed: $_"
      }
  }

  if ($ytdlpFailed) {
    if ($ytdlpError) { throw $ytdlpError }
    throw "yt-dlp failed (exit $ec)"
  }
  
  $media = Get-ChildItem -LiteralPath $workDir -File | Where-Object { $_.Extension -match '^\.(mp4|mkv|webm|m4a|mp3|aac|ogg)$' } | Sort-Object LastWriteTime -Descending | Select-Object -First 1
  if (-not $media) { $listing = (Get-ChildItem -LiteralPath $workDir -Force | Select-Object Name, Length, LastWriteTime | Out-String); UniRip_Log "ERROR" "No media files found. Listing:`n$listing"; throw "No downloaded media" }
  UniRip_Log "INFO" "Downloaded file: $($media.FullName)"
  # Return both path and safe name extracted from the actual downloaded filename
  return @{ Path = $media.FullName; SafeName = [IO.Path]::GetFileNameWithoutExtension($media.Name) }
}

function UniRip_Remux($inputFile, $final, [switch]$audio, $format) {
  # Optimization: If not extracting audio, and input is already MP4, just copy it.
  if (-not $audio -and ($inputFile -match '\.mp4$')) {
    UniRip_Log "INFO" "Input is already MP4. Skipping transcoding (Copying)."
    Copy-Item -LiteralPath $inputFile -Destination $final -Force
    if (Test-Path -LiteralPath $final) {
      UniRip_Log "INFO" "Success: $final"
      return
    }
    else {
      throw "Copy failed."
    }
  }
  
  # Optimization: If audio mode, input is already MP3, just copy it.
  if ($audio -and ($inputFile -match '\.mp3$') -and ($format -eq 'mp3' -or $final -match '\.mp3$')) {
    UniRip_Log "INFO" "Input is already MP3. Skipping transcoding (Copying)."
    Copy-Item -LiteralPath $inputFile -Destination $final -Force
    if (Test-Path -LiteralPath $final) {
      UniRip_Log "INFO" "Success: $final"
      return
    }
    else {
      throw "Copy failed."
    }
  }

  UniRip_Log "INFO" "Transcoding -> $final"
  UniRip_Log "INFO" "Press Ctrl+C to abort safely."

  if ($audio) {
    # Extract audio from video file
    if ($format -eq 'mp3') {
      $ffmpegArgs = @(
        '-y', '-hide_banner', '-loglevel', 'warning',
        '-i', $inputFile,
        '-vn',
        '-acodec', 'libmp3lame', '-q:a', '2',
        '-f', 'mp3',
        $final
      )
    }
    else {
      $ffmpegArgs = @(
        '-y', '-hide_banner', '-loglevel', 'warning',
        '-i', $inputFile,
        '-vn',
        '-codec:a', 'aac', '-b:a', '192k',
        $final
      )
    }
  }
  else {
    # Optimized Settings (CRF 28 / Medium) - Faster encoding with good quality
    $ffmpegArgs = @('-y', '-hide_banner', '-loglevel', 'error', '-i', $inputFile,
      '-c:v', 'libx264', '-preset', 'medium', '-crf', '28', '-threads', '0',
      '-pix_fmt', 'yuv420p', '-profile:v', 'high', '-level', '4.0',
      '-c:a', 'aac', '-b:a', '192k', '-movflags', 'faststart', $final)
  }

  $fferrFile = Join-Path $profile.Temp ("fferr_{0}.tmp" -f [Guid]::NewGuid().ToString('N'))

  try {
    & $ffmpeg @ffmpegArgs 2> $fferrFile
    $ec = $LASTEXITCODE

  # Check output existence and size
  $outExists = $false
  try {
    if (Test-Path -LiteralPath $final) {
      $fi = Get-Item -LiteralPath $final -ErrorAction SilentlyContinue
      if ($fi -and $fi.Length -gt 0) { $outExists = $true }
    }
  }
  catch {}

    if ($outExists) {
      UniRip_Log "INFO" "ffmpeg exit code: $ec (output exists: $final, size: $([Math]::Round((Get-Item -LiteralPath $final).Length/1MB,2)) MB)"
    }
    else {
      $err = ''
      try { $err = Get-Content $fferrFile -Raw -ErrorAction SilentlyContinue } catch {}
      UniRip_Log "ERROR" "ffmpeg failed (exit $ec). stderr: $err"
      throw "ffmpeg failed($ec): $err"
    }
  }
  finally {
    Remove-Item -LiteralPath $fferrFile -ErrorAction SilentlyContinue
  }
}

# --- main ---
try {
  $allInputs = @()
  if ($Inputs -and $Inputs.Count -gt 0) { $allInputs = $Inputs } else { $allInputs = $args }
  $allInputs = Split-UniRipInlineOptions $allInputs
  if ($script:UniRip_InlineAudio) { $Audio = $true }
  $outputOverride = Resolve-UniRipOutputPath $OutputPath
  if ($outputOverride -and -not (Test-Path -LiteralPath $outputOverride)) {
    New-Item -ItemType Directory -Path $outputOverride -Force | Out-Null
  }

  if (-not $allInputs -or $allInputs.Count -eq 0) { Write-Host "Usage: unirip [-Audio] <url-or-file>"; exit 1 }

  $hadErrors = $false
  foreach ($raw in $allInputs) {
    $src = $null
    $final = $null
    $tmp = $null
    $requestUrl = $null
    $queryText = $null
    $queryKind = $null
    try {
      $argRaw = [string]$raw
      $arg = $argRaw.Trim()
      while ((($arg.StartsWith('"') -and $arg.EndsWith('"') -and $arg.Length -ge 2) -or ($arg.StartsWith("'") -and $arg.EndsWith("'") -and $arg.Length -ge 2))) {
        $arg = $arg.Substring(1, $arg.Length - 2).Trim()
      }
      $arg = $arg.Trim('"').Trim("'").Trim()
      UniRip_Log "INFO" "Input: $(Protect-UniRipperInputForRecord $argRaw)"

      # Fix for encoded URLs (e.g. https%3A%2F%2F...)
      if ($arg -match '^(?i)https?%3A') {
        $arg = [Uri]::UnescapeDataString($arg)
      }

      $protocol = UniRip_ParseProtocol $arg
      $isUrl = $false; $modeProto = $null
      $queryText = $null
      $queryKind = $null
      if ($protocol) {
        $modeProto = $protocol.Mode
        $arg = $protocol.Url
        if (UniRip_IsUrl $arg) {
          $isUrl = $true
        }
        else {
          $queryResolution = UniRip_ResolveSearchInput $arg
          if ($queryResolution) {
            $queryText = $queryResolution.Query
            $queryKind = $queryResolution.Kind
            $arg = $queryResolution.QueryUrl
            $isUrl = $true
            UniRip_Log "INFO" "Search input resolved via yt-dlp: kind=$queryKind query=$queryText source=$arg"
          }
        }
      }
      elseif (UniRip_IsUrl $arg) {
        $isUrl = $true
      }
      else {
        $queryResolution = UniRip_ResolveSearchInput $arg
        if ($queryResolution) {
          $queryText = $queryResolution.Query
          $queryKind = $queryResolution.Kind
          $arg = $queryResolution.QueryUrl
          $isUrl = $true
          UniRip_Log "INFO" "Search input resolved via yt-dlp: kind=$queryKind query=$queryText source=$arg"
        }
      }
      $requestUrl = if ($isUrl) { $arg } else { $null }
      UniRip_Log "INFO" "Resolved input: mode=$modeProto is_url=$isUrl value=$(Protect-UniRipperInputForRecord $arg)"

      if ($isUrl) {
        # Extract referer from protocol query params if available
        if ($protocol -and $protocol.Query -and $protocol.Query.referer) { $refererParam = $protocol.Query.referer } else { $refererParam = '' }

        # Determine mode label for dashboard
        $audioOnlyDownload = ($Audio -or $modeProto -eq 'stem' -or $modeProto -eq 'instrumental' -or $modeProto -eq 'audio')
        if ($audioOnlyDownload) { $modeLabel = 'AUDIO -> MP3' } else { $modeLabel = 'VIDEO -> MP4' }
        
        try {
            Initialize-UniDash -Mode $modeLabel -Steps @('FETCH', 'DOWNLOAD', 'PROCESS', 'DONE')
        } catch {
            Write-Host "WARNING: Dashboard failed to initialize. Falling back to console logging."
            $script:UD_Active = $false
        }

        # Use yt-dlp for all URLs
        $tmp = Join-Path $localTemp ('uniripper_' + [Guid]::NewGuid())
        New-Item -ItemType Directory -Path $tmp -Force | Out-Null

        $dlResult = UniRip_Download $arg $tmp $refererParam -audioOnly:$audioOnlyDownload
        $src = $dlResult.Path
        $safe = UniRip_SafeName $dlResult.SafeName
      }
      else {
        if (-not (Test-Path -LiteralPath $arg)) { throw "Local input not found: $arg" }
        $src = (Resolve-Path -LiteralPath $arg).Path
        $safe = UniRip_SafeName ([IO.Path]::GetFileNameWithoutExtension($src))
      }

      $audioMode = $false
      $af = $null
      if ($Audio) { $audioMode = $true; $af = 'mp3' }
      if ($protocol -and $protocol.Query) {
        if ($protocol.Query.mode -eq 'audio') { $audioMode = $true }
        if ($protocol.Query.format) { $af = $protocol.Query.format }
      }
      if ($modeProto -eq 'audio') { $audioMode = $true }
      if ($modeProto -eq 'stem' -or $modeProto -eq 'instrumental') { 
        $audioMode = $true
      }

      if ($audioMode) {
        if ($outputOverride) {
          $dest = $outputOverride
        }
        else {
          $dest = if ($modeProto -eq 'instrumental') { $instrumentalOut } else { $musicOut }
        }
        $finalBase = Join-Path $dest $safe
        $ext = 'mp3'
      }
      else {
        $dest = if ($outputOverride) { $outputOverride } else { $videoOut }
        $finalBase = Join-Path $dest $safe
        $ext = 'mp4'
      }

      $final = UniRip_ResolveConflict $finalBase $ext
      Update-UniDash -Step 2 -Status 'Processing...' -Percent -1

      # Validate media before remuxing
      if (-not (UniRip_ValidateMedia $src)) {
        throw "Invalid or corrupt media file: $src"
      }

      UniRip_Remux -inputFile $src -final $final -audio:($audioMode) -format $af
      Set-ItemProperty -LiteralPath $final -Name LastWriteTime -Value (Get-Date) -ErrorAction SilentlyContinue
      if ($env:UNIRIPPER_JOB_DIR) { try { [System.IO.File]::AppendAllText((Join-Path $env:UNIRIPPER_JOB_DIR 'unirip-output.txt'), "$final`n") } catch {} }
      Close-UniDash -Success $true

      # UniHub History Log
      try {
        $histFile = Join-Path $dataOut 'history.log'
        $ts = [DateTime]::Now.ToString('o')
        $json = @{
          timestamp = $ts
          tool = 'UniRip'
          status = 'Success'
          original_input = Protect-UniRipperInputForRecord $argRaw
          request_url = Protect-UniRipperInputForRecord $requestUrl
          protocol_mode = $modeProto
          search_query = $queryText
          search_kind = $queryKind
          file = $src
          output_path = $final
          output_override = $outputOverride
        } | ConvertTo-Json -Compress
        [System.IO.File]::AppendAllText($histFile, "$json`n")
      }
      catch {}

      if (-not $NoOpen -and -not $audioMode -and $modeProto -ne 'stem' -and $modeProto -ne 'instrumental') {
        UniRip_RevealOutput $final
      }

      # Post-processing: Stem Separation (if requested via protocol)
      if ($modeProto -eq 'stem' -or $modeProto -eq 'instrumental') {
        UniRip_Log "INFO" "Starting Stem Separation..."
        $stemPreset = ConvertTo-UniRipStemPreset $protocol
        $stemRipScript = Join-Path $PSScriptRoot 'StemRip.ps1'
        
        $stemArgs = @($final) + $stemPreset
        if ($NoOpen) { $stemArgs += '-NoOpen' }
        if ($outputOverride) { $stemArgs += @('-OutputPath', $outputOverride) }
        $previousNoDash = $env:UNIRIPPER_NO_DASH
        try {
          $env:UNIRIPPER_NO_DASH = '1'
          & $stemRipScript @stemArgs
        }
        finally {
          if ($null -eq $previousNoDash) { Remove-Item Env:\UNIRIPPER_NO_DASH -ErrorAction SilentlyContinue }
          else { $env:UNIRIPPER_NO_DASH = $previousNoDash }
        }
        if ($LASTEXITCODE -ne 0) { throw "StemRip failed (exit $LASTEXITCODE)" }
      }
    }
    catch {
      $hadErrors = $true
      $errMsg = $_.ToString()
      UniRip_RecordError $errMsg
      if ($script:UD_Active) {
        Close-UniDash -Success $false -Message $errMsg
      } else {
        UniRip_Log "ERROR" $errMsg
      }
      try {
        $histFile = Join-Path $dataOut 'history.log'
        $ts = [DateTime]::Now.ToString('o')
        $json = @{
          timestamp = $ts
          tool = 'UniRip'
          status = 'Error'
          original_input = Protect-UniRipperInputForRecord $argRaw
          request_url = Protect-UniRipperInputForRecord $requestUrl
          protocol_mode = $modeProto
          search_query = $queryText
          search_kind = $queryKind
          file = $src
          output_path = $final
          error = Protect-UniRipperTextForRecord $errMsg
          output_override = $outputOverride
        } | ConvertTo-Json -Compress
        [System.IO.File]::AppendAllText($histFile, "$json`n")
      }
      catch {}
    }
    finally {
      try { if ($tmp -and ([System.IO.Directory]::Exists($tmp))) { Remove-Item -LiteralPath $tmp -Recurse -Force -ErrorAction SilentlyContinue } } catch {}
    }
  }

  if ($hadErrors) { UniRip_PauseOnError 1 } 
  else { 
    Invoke-SuccessChime
    exit 0 
  }
}
catch {
  UniRip_RecordError $_.ToString()
  if ($script:UD_Active) { Close-UniDash -Success $false -Message $_.ToString() }
  else { UniRip_Log "FATAL" $_.ToString() }
  UniRip_PauseOnError 1
}
