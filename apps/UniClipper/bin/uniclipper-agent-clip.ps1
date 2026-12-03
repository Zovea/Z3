[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string] $Source,

    [Parameter(Mandatory = $true)]
    [string] $Start,

    [Parameter(Mandatory = $true)]
    [string] $End,

    [string] $OutputPath,

    [string] $ManifestPath,

    [switch] $Audio,

    [switch] $NoManifest
)

$ErrorActionPreference = 'Stop'

function ConvertTo-ClipSeconds {
    param([string] $Value)

    $text = $Value.Trim()
    $culture = [Globalization.CultureInfo]::InvariantCulture
    $number = 0.0
    if ([double]::TryParse($text, [Globalization.NumberStyles]::Float, $culture, [ref] $number)) {
        return $number
    }

    $parts = $text.Split(':')
    if ($parts.Count -eq 3) {
        return ([double]::Parse($parts[0], $culture) * 3600.0) +
               ([double]::Parse($parts[1], $culture) * 60.0) +
               [double]::Parse($parts[2], $culture)
    }
    if ($parts.Count -eq 2) {
        return ([double]::Parse($parts[0], $culture) * 60.0) +
               [double]::Parse($parts[1], $culture)
    }

    throw "Invalid timestamp '$Value'. Use seconds, MM:SS.mmm, or HH:MM:SS.mmm."
}

function Format-ClipTime {
    param([double] $Seconds)

    $clamped = [Math]::Max(0.0, $Seconds)
    $hours = [Math]::Floor($clamped / 3600.0)
    $minutes = [Math]::Floor(($clamped % 3600.0) / 60.0)
    $secs = $clamped % 60.0
    return ('{0:00}:{1:00}:{2:00.000}' -f $hours, $minutes, $secs)
}

function Test-LocalClipSource {
    param([string] $Value)

    $v = $Value.Trim()
    return $v.StartsWith('file://', [StringComparison]::OrdinalIgnoreCase) -or
           $v.StartsWith('\\', [StringComparison]::Ordinal) -or
           $v.StartsWith('/', [StringComparison]::Ordinal) -or
           $v.StartsWith('.\', [StringComparison]::Ordinal) -or
           $v.StartsWith('./', [StringComparison]::Ordinal) -or
           ($v.Length -ge 3 -and $v[1] -eq ':' -and ($v[2] -eq '\' -or $v[2] -eq '/'))
}

function Resolve-ClipLocalPath {
    param([string] $Value)

    if ($Value.StartsWith('file://', [StringComparison]::OrdinalIgnoreCase)) {
        $uri = [Uri] $Value
        return $uri.LocalPath
    }
    return (Resolve-Path -LiteralPath $Value).Path
}

function Get-SafeClipName {
    param([string] $Value)

    $name = if ([string]::IsNullOrWhiteSpace($Value)) { 'clip' } else { $Value }
    foreach ($char in [IO.Path]::GetInvalidFileNameChars()) {
        $name = $name.Replace($char, '_')
    }
    $name = ($name -replace '\s+', ' ').Trim()
    if ($name.Length -gt 80) { $name = $name.Substring(0, 80).Trim() }
    if ([string]::IsNullOrWhiteSpace($name)) { return 'clip' }
    return $name
}

function Invoke-ClipProcess {
    param(
        [Parameter(Mandatory = $true)] [string] $FilePath,
        [Parameter(Mandatory = $true)] [string[]] $Arguments
    )

    $quotedArgs = ($Arguments | ForEach-Object {
        $arg = [string] $_
        if ($arg -notmatch '[\s"]') {
            $arg
        }
        else {
            '"' + ($arg -replace '"', '\"') + '"'
        }
    }) -join ' '

    $stdoutPath = [IO.Path]::GetTempFileName()
    $stderrPath = [IO.Path]::GetTempFileName()
    try {
        $process = Start-Process -FilePath $FilePath -ArgumentList $quotedArgs -RedirectStandardOutput $stdoutPath -RedirectStandardError $stderrPath -NoNewWindow -Wait -PassThru
        return [pscustomobject]@{
            Code = $process.ExitCode
            Stdout = [IO.File]::ReadAllText($stdoutPath)
            Stderr = [IO.File]::ReadAllText($stderrPath)
            Args = $Arguments
        }
    }
    finally {
        Remove-Item -LiteralPath $stdoutPath -ErrorAction SilentlyContinue
        Remove-Item -LiteralPath $stderrPath -ErrorAction SilentlyContinue
    }
}

function Assert-Tool {
    param([string] $Path)

    if (-not [IO.File]::Exists($Path)) {
        throw "Required tool not found: $Path"
    }
}

function Assert-MediaOutput {
    param(
        [string] $FfprobePath,
        [string] $Path
    )

    if (-not [IO.File]::Exists($Path)) {
        throw "Expected output was not created: $Path"
    }

    $probe = Invoke-ClipProcess -FilePath $FfprobePath -Arguments @(
        '-v', 'error',
        '-show_entries', 'format=duration',
        '-of', 'default=noprint_wrappers=1:nokey=1',
        $Path
    )
    if ($probe.Code -ne 0) {
        throw "ffprobe failed for output: $($probe.Stderr.Trim())"
    }

    $duration = 0.0
    if (-not [double]::TryParse($probe.Stdout.Trim(), [Globalization.NumberStyles]::Float, [Globalization.CultureInfo]::InvariantCulture, [ref] $duration) -or $duration -le 0.0) {
        throw "Output duration is invalid: $($probe.Stdout.Trim())"
    }

    return $duration
}

function Get-DefaultOutputPath {
    param(
        [string] $SourceValue,
        [bool] $SourceIsLocal,
        [string] $StartValue,
        [string] $EndValue,
        [bool] $AudioOnly
    )

    $outputDir = Join-Path $env:USERPROFILE 'Downloads'
    $settingsPath = Join-Path $env:APPDATA 'electronclipper\settings.json'
    if (Test-Path -LiteralPath $settingsPath) {
        $saved = (Get-Content -LiteralPath $settingsPath -Raw | ConvertFrom-Json).clipFolder
        if ($saved) { $outputDir = $saved }
    }
    if (-not [IO.Directory]::Exists($outputDir)) {
        [IO.Directory]::CreateDirectory($outputDir) | Out-Null
    }

    $sourceId = $null
    if ($SourceIsLocal) {
        $base = [IO.Path]::GetFileNameWithoutExtension((Resolve-ClipLocalPath $SourceValue))
    }
    else {
        try {
            $uri = [Uri] $SourceValue
            $base = "$($uri.Host)$($uri.AbsolutePath)"
            if ($uri.Host -match '(^|\.)youtube\.com$') {
                $videoMatch = [regex]::Match($uri.Query, '(?:^\?|&)v=([A-Za-z0-9_-]+)')
                if ($videoMatch.Success) { $sourceId = $videoMatch.Groups[1].Value }
            }
        }
        catch {
            $base = 'remote-clip'
        }
    }
    if (-not $sourceId) {
        # No video ID in the URL: the first 8 hex of the SHA-256 of the full source keeps two different videos from sharing a name.
        $sha = [Security.Cryptography.SHA256]::Create()
        try { $sourceId = ([BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($SourceValue.Trim()))) -replace '-', '').Substring(0, 8).ToLowerInvariant() }
        finally { $sha.Dispose() }
    }

    $startLabel = (Format-ClipTime (ConvertTo-ClipSeconds $StartValue)).Replace(':', '-')
    $endLabel = (Format-ClipTime (ConvertTo-ClipSeconds $EndValue)).Replace(':', '-')
    $ext = if ($AudioOnly) { '.mp3' } else { '.mp4' }
    return Join-Path $outputDir ("{0}_{1}_{2}_{3}{4}" -f (Get-SafeClipName $base), (Get-SafeClipName $sourceId), $startLabel, $endLabel, $ext)
}

try {
    $binDir = $PSScriptRoot
    $ffmpegPath = Join-Path $binDir 'ffmpeg.exe'
    $ffprobePath = Join-Path $binDir 'ffprobe.exe'
    $ytDlpPath = Join-Path $binDir 'yt-dlp.exe'

    Assert-Tool $ffmpegPath
    Assert-Tool $ffprobePath

    $startSeconds = ConvertTo-ClipSeconds $Start
    $endSeconds = ConvertTo-ClipSeconds $End
    $durationSeconds = $endSeconds - $startSeconds
    if ($durationSeconds -le 0.0) {
        throw "Invalid clip range: start=$Start end=$End"
    }

    $sourceIsLocal = Test-LocalClipSource $Source
    $input = $Source
    if ($sourceIsLocal) {
        $input = Resolve-ClipLocalPath $Source
        if (-not [IO.File]::Exists($input)) {
            throw "Local source not found: $input"
        }
    }
    else {
        Assert-Tool $ytDlpPath
    }

    $defaultName = [string]::IsNullOrWhiteSpace($OutputPath)
    if ($defaultName) {
        $OutputPath = Get-DefaultOutputPath -SourceValue $Source -SourceIsLocal $sourceIsLocal -StartValue $Start -EndValue $End -AudioOnly ([bool] $Audio)
    }
    $OutputPath = [IO.Path]::GetFullPath($OutputPath)
    $outputDir = [IO.Path]::GetDirectoryName($OutputPath)
    if (-not [IO.Directory]::Exists($outputDir)) {
        [IO.Directory]::CreateDirectory($outputDir) | Out-Null
    }

    $steps = New-Object System.Collections.Generic.List[object]
    $tempSegment = $null
    $tempSegmentRemoved = $false
    $partOutput = $null

    # Reuse: the same source and range returns the file already there. ffmpeg writes a part file and never overwrites.
    $reused = $false
    if ([IO.File]::Exists($OutputPath)) {
        if (-not $defaultName) { throw "Output already exists and is not overwritten: $OutputPath" }
        $reused = $true
        $steps.Add([pscustomobject]@{ name = 'reuse existing output'; output_path = $OutputPath })
    }

    if (-not $reused) {
        if (-not $sourceIsLocal) {
            $tempSegment = Join-Path ([IO.Path]::GetTempPath()) ("electronclipper-agent-{0}.mp4" -f ([Guid]::NewGuid().ToString('N')))
            $paddedStart = [Math]::Max(0.0, $startSeconds - 5.0)
            $paddedEnd = $endSeconds + 5.0
            $sectionArg = '*' + (Format-ClipTime $paddedStart) + '-' + (Format-ClipTime $paddedEnd)
            $downloadArgs = @(
                '--download-sections', $sectionArg,
                '--merge-output-format', 'mp4',
                '--remux-video', 'mp4',
                '--force-overwrite',
                '--no-continue',
                '--embed-metadata',
                '--xattrs',
                '-f', 'b/bv*+ba/b',
                '--js-runtimes', 'deno',
                '--js-runtimes', 'node',
                '-o', $tempSegment,
                $Source
            )

            $download = Invoke-ClipProcess -FilePath $ytDlpPath -Arguments $downloadArgs
            if ($download.Code -ne 0) {
                $steps.Add([pscustomobject]@{ name = 'yt-dlp download'; code = $download.Code; stderr = $download.Stderr.Trim() })
                $update = Invoke-ClipProcess -FilePath $ytDlpPath -Arguments @('-U')
                $steps.Add([pscustomobject]@{ name = 'yt-dlp update'; code = $update.Code; stdout = $update.Stdout.Trim(); stderr = $update.Stderr.Trim() })
                $download = Invoke-ClipProcess -FilePath $ytDlpPath -Arguments $downloadArgs
            }
            if ($download.Code -ne 0) {
                throw "Segment download failed: $($download.Stderr.Trim())"
            }

            $steps.Add([pscustomobject]@{ name = 'yt-dlp download'; code = $download.Code; section = $sectionArg; temp_path = $tempSegment })
            $input = $tempSegment
            $seekIntoSegment = $startSeconds - $paddedStart
            $ffmpegArgs = @(
                '-ss', ('{0:0.000000}' -f $seekIntoSegment),
                '-i', $input,
                '-t', ('{0:0.000000}' -f $durationSeconds)
            )
        }
        else {
            $preSeek = [Math]::Max(0.0, $startSeconds - 2.0)
            $fineSeek = $startSeconds - $preSeek
            $ffmpegArgs = @(
                '-ss', ('{0:0.000000}' -f $preSeek),
                '-i', $input,
                '-ss', ('{0:0.000000}' -f $fineSeek),
                '-t', ('{0:0.000000}' -f $durationSeconds)
            )
        }

        if ($Audio) {
            $ffmpegArgs += @('-vn', '-acodec', 'libmp3lame', '-q:a', '0', '-af', 'loudnorm=I=-14:LRA=11:TP=-1.0')
        }
        else {
            $ffmpegArgs += @('-c:v', 'libx264', '-preset', 'faster', '-crf', '30', '-c:a', 'aac')
        }
        # No -y: ffmpeg writes a part file beside the target and the target name is only taken by the move below.
        $partOutput = Join-Path $outputDir ('{0}.part{1}' -f [Guid]::NewGuid().ToString('N'), [IO.Path]::GetExtension($OutputPath))
        $ffmpegArgs += @('-avoid_negative_ts', 'make_zero', $partOutput)

        $ffmpeg = Invoke-ClipProcess -FilePath $ffmpegPath -Arguments $ffmpegArgs
        $ffmpegStep = [ordered]@{ name = 'ffmpeg cut'; code = $ffmpeg.Code; output_path = $OutputPath }
        if ($ffmpeg.Code -ne 0) {
            $ffmpegStep.stderr = $ffmpeg.Stderr.Trim()
        }
        $steps.Add([pscustomobject]$ffmpegStep)
        if ($ffmpeg.Code -ne 0) {
            throw "FFmpeg failed: $($ffmpeg.Stderr.Trim())"
        }

        [void](Assert-MediaOutput -FfprobePath $ffprobePath -Path $partOutput)
        [IO.File]::Move($partOutput, $OutputPath)
        $partOutput = $null
    }

    $actualDuration = Assert-MediaOutput -FfprobePath $ffprobePath -Path $OutputPath
    if ($tempSegment) {
        Remove-Item -LiteralPath $tempSegment -ErrorAction SilentlyContinue
        $tempSegmentRemoved = -not [IO.File]::Exists($tempSegment)
    }

    if ([string]::IsNullOrWhiteSpace($ManifestPath)) {
        $ManifestPath = "$OutputPath.manifest.json"
    }
    $ManifestPath = [IO.Path]::GetFullPath($ManifestPath)

    $result = [pscustomobject]@{
        status = 'ok'
        created_at = [DateTime]::UtcNow.ToString('o')
        source = $Source
        source_type = if ($sourceIsLocal) { 'local' } else { 'remote' }
        resolved_input = if ($sourceIsLocal) { $input } else { $null }
        intermediate_path = if ($sourceIsLocal) { $null } else { $tempSegment }
        intermediate_removed = if ($sourceIsLocal) { $null } else { $tempSegmentRemoved }
        start = Format-ClipTime $startSeconds
        end = Format-ClipTime $endSeconds
        start_seconds = $startSeconds
        end_seconds = $endSeconds
        requested_duration_seconds = $durationSeconds
        output_duration_seconds = $actualDuration
        audio_only = [bool] $Audio
        output_path = $OutputPath
        manifest_path = if ($NoManifest) { $null } else { $ManifestPath }
        toolchain = [pscustomobject]@{
            ffmpeg = $ffmpegPath
            ffprobe = $ffprobePath
            yt_dlp = if ($sourceIsLocal) { $null } else { $ytDlpPath }
        }
        steps = $steps
    }

    $json = $result | ConvertTo-Json -Depth 8
    if (-not $NoManifest) {
        $manifestDir = [IO.Path]::GetDirectoryName($ManifestPath)
        if (-not [IO.Directory]::Exists($manifestDir)) {
            [IO.Directory]::CreateDirectory($manifestDir) | Out-Null
        }
        [IO.File]::WriteAllText($ManifestPath, $json, (New-Object System.Text.UTF8Encoding($false)))
    }
    Write-Output $json
}
catch {
    if ($tempSegment -and [IO.File]::Exists($tempSegment)) {
        Remove-Item -LiteralPath $tempSegment -ErrorAction SilentlyContinue
    }
    if ($partOutput -and [IO.File]::Exists($partOutput)) {
        Remove-Item -LiteralPath $partOutput -ErrorAction SilentlyContinue
    }
    $errorResult = [pscustomobject]@{
        status = 'error'
        created_at = [DateTime]::UtcNow.ToString('o')
        source = $Source
        start = $Start
        end = $End
        output_path = $OutputPath
        error = $_.Exception.Message
    }
    Write-Output ($errorResult | ConvertTo-Json -Depth 5)
    exit 1
}
