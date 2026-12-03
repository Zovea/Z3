<#
UniRipper.YtdlpProgress.ps1 - machine-readable yt-dlp progress, stall watchdog, live gate, failure evidence.
Dot-sourced by UniRip.ps1 and offline Tests. No network I/O in this file.
#>

$script:UniRipYtdlpProgressPrefix = 'UNIRIPPROG'

function Get-UniRipYtdlpProgressTemplateArgs {
    $prefix = $script:UniRipYtdlpProgressPrefix
    # status|downloaded|total|estimate|speed|eta|fragIndex|fragCount
    $dl = "${prefix}|dl|%(progress.status)s|%(progress.downloaded_bytes)s|%(progress.total_bytes)s|%(progress.total_bytes_estimate)s|%(progress.speed)s|%(progress.eta)s|%(progress.fragment_index)s|%(progress.fragment_count)s"
    $pp = "${prefix}|pp|%(progress.status)s||||||||"
    return @(
        '--newline',
        '--progress',
        '--progress-template', "download:$dl",
        '--progress-template', "postprocess:$pp"
    )
}

function New-UniRipYtdlpProgressState {
    return [pscustomobject]@{
        Phase              = 'extracting'
        Status             = ''
        Percent            = [double]::NaN
        PercentEstimated   = $false
        DownloadedBytes    = $null
        TotalBytes         = $null
        EstimatedBytes     = $null
        SpeedBytesPerSec   = $null
        SpeedText          = ''
        EtaSeconds         = $null
        EtaText            = ''
        FragmentIndex      = $null
        FragmentCount      = $null
        LastLine           = ''
        LastMeaningfulLine = ''
        UpdatedAtUtc       = [datetime]::MinValue
        BytesOrFragAtUtc   = [datetime]::UtcNow
        EndReason          = ''
    }
}

function ConvertTo-UniRipYtdlpNullableInt64 {
    param([string] $Value)
    if ([string]::IsNullOrWhiteSpace($Value)) { return $null }
    $t = $Value.Trim()
    if ($t -eq 'NA' -or $t -eq 'None' -or $t -eq 'null' -or $t -eq '-') { return $null }
    $n = 0L
    if ([long]::TryParse($t, [ref]$n)) { return $n }
    return $null
}

function ConvertTo-UniRipYtdlpNullableDouble {
    param([string] $Value)
    if ([string]::IsNullOrWhiteSpace($Value)) { return $null }
    $t = $Value.Trim()
    if ($t -eq 'NA' -or $t -eq 'None' -or $t -eq 'null' -or $t -eq '-') { return $null }
    $n = 0.0
    if ([double]::TryParse($t, [Globalization.NumberStyles]::Float, [Globalization.CultureInfo]::InvariantCulture, [ref]$n)) { return $n }
    return $null
}

function ConvertTo-UniRipYtdlpNullableInt {
    param([string] $Value)
    if ([string]::IsNullOrWhiteSpace($Value)) { return $null }
    $t = $Value.Trim()
    if ($t -eq 'NA' -or $t -eq 'None' -or $t -eq 'null' -or $t -eq '-') { return $null }
    $n = 0
    if ([int]::TryParse($t, [ref]$n)) { return $n }
    return $null
}

function ConvertFrom-UniRipYtdlpByteSizeText {
    param([string] $Value)
    if ([string]::IsNullOrWhiteSpace($Value)) { return $null }
    $t = $Value.Trim() -replace ',', ''
    if ($t -notmatch '^(?<n>[\d.]+)\s*(?<u>B|KiB|MiB|GiB|TiB|KB|MB|GB|TB)?$') { return $null }
    $n = [double]::Parse($Matches.n, [Globalization.CultureInfo]::InvariantCulture)
    switch ($Matches.u) {
        'KiB' { $n *= 1024 }
        'MiB' { $n *= 1024 * 1024 }
        'GiB' { $n *= 1024 * 1024 * 1024 }
        'TiB' { $n *= 1024L * 1024 * 1024 * 1024 }
        'KB'  { $n *= 1000 }
        'MB'  { $n *= 1000 * 1000 }
        'GB'  { $n *= 1000 * 1000 * 1000 }
        'TB'  { $n *= 1000L * 1000 * 1000 * 1000 }
    }
    return [long][Math]::Round($n)
}

function ConvertFrom-UniRipYtdlpSpeedText {
    param([string] $Value)
    if ([string]::IsNullOrWhiteSpace($Value)) { return $null }
    $t = $Value.Trim()
    if ($t -eq 'Unknown' -or $t -eq 'NA') { return $null }
    if ($t -match '^(?<n>[\d.]+)\s*(?<u>B|KiB|MiB|GiB|KB|MB|GB)/s$') {
        $bytes = ConvertFrom-UniRipYtdlpByteSizeText ("$($Matches.n)$($Matches.u)")
        if ($null -ne $bytes) { return [double]$bytes }
    }
    return $null
}

function ConvertFrom-UniRipYtdlpEtaText {
    param([string] $Value)
    if ([string]::IsNullOrWhiteSpace($Value)) { return $null }
    $t = $Value.Trim()
    if ($t -eq 'Unknown' -or $t -eq 'NA' -or $t -eq '--:--') { return $null }
    if ($t -match '^(?<h>\d+):(?<m>\d{2}):(?<s>\d{2})$') {
        return ([int]$Matches.h * 3600) + ([int]$Matches.m * 60) + [int]$Matches.s
    }
    if ($t -match '^(?<m>\d+):(?<s>\d{2})$') {
        return ([int]$Matches.m * 60) + [int]$Matches.s
    }
    $n = 0
    if ([int]::TryParse($t, [ref]$n)) { return $n }
    return $null
}

function Format-UniRipYtdlpByteSize {
    param($Bytes)
    if ($null -eq $Bytes) { return '' }
    $b = [double]$Bytes
    if ($b -ge 1024L * 1024 * 1024) { return ('{0:0.##}GiB' -f ($b / (1024L * 1024 * 1024))) }
    if ($b -ge 1024 * 1024) { return ('{0:0.##}MiB' -f ($b / (1024 * 1024))) }
    if ($b -ge 1024) { return ('{0:0.##}KiB' -f ($b / 1024)) }
    return ('{0:0}B' -f $b)
}

function Format-UniRipYtdlpSpeed {
    param($BytesPerSec)
    if ($null -eq $BytesPerSec -or $BytesPerSec -le 0) { return '' }
    return "$(Format-UniRipYtdlpByteSize $BytesPerSec)/s"
}

function Format-UniRipYtdlpEta {
    param($Seconds)
    if ($null -eq $Seconds -or $Seconds -lt 0) { return '' }
    $s = [int]$Seconds
    $h = [Math]::Floor($s / 3600)
    $m = [Math]::Floor(($s % 3600) / 60)
    $r = $s % 60
    if ($h -gt 0) { return ('{0}:{1:00}:{2:00}' -f $h, $m, $r) }
    return ('{0}:{1:00}' -f $m, $r)
}

function ConvertFrom-UniRipYtdlpProgressLine {
    param([Parameter(Mandatory = $true)][string] $Line)

    if ([string]::IsNullOrWhiteSpace($Line)) { return $null }
    $raw = $Line.TrimEnd()
    $prefix = $script:UniRipYtdlpProgressPrefix

    # Machine template: UNIRIPPROG|dl|status|down|total|est|speed|eta|fragI|fragC
    if ($raw.StartsWith("${prefix}|", [StringComparison]::Ordinal)) {
        $parts = $raw.Split('|')
        if ($parts.Count -lt 3) { return $null }
        $kind = $parts[1]
        $status = if ($parts.Count -gt 2) { $parts[2] } else { '' }
        $downloaded = if ($parts.Count -gt 3) { ConvertTo-UniRipYtdlpNullableInt64 $parts[3] } else { $null }
        $total = if ($parts.Count -gt 4) { ConvertTo-UniRipYtdlpNullableInt64 $parts[4] } else { $null }
        $estimate = if ($parts.Count -gt 5) { ConvertTo-UniRipYtdlpNullableInt64 $parts[5] } else { $null }
        $speed = if ($parts.Count -gt 6) { ConvertTo-UniRipYtdlpNullableDouble $parts[6] } else { $null }
        $eta = if ($parts.Count -gt 7) { ConvertTo-UniRipYtdlpNullableInt $parts[7] } else { $null }
        $fragI = if ($parts.Count -gt 8) { ConvertTo-UniRipYtdlpNullableInt $parts[8] } else { $null }
        $fragC = if ($parts.Count -gt 9) { ConvertTo-UniRipYtdlpNullableInt $parts[9] } else { $null }

        $phase = 'downloading'
        if ($kind -eq 'pp' -or $status -match '^(?i)finished|processing') { $phase = 'post-processing' }
        elseif ($status -match '^(?i)downloading') { $phase = 'downloading' }
        elseif ($status -match '^(?i)error') { $phase = 'error' }

        $percent = [double]::NaN
        $estimated = $false
        $denom = $null
        if ($null -ne $total -and $total -gt 0) { $denom = [double]$total }
        elseif ($null -ne $estimate -and $estimate -gt 0) { $denom = [double]$estimate; $estimated = $true }
        if ($null -ne $downloaded -and $null -ne $denom -and $denom -gt 0) {
            $percent = [Math]::Min(100.0, ($downloaded / $denom) * 100.0)
        }

        return [pscustomobject]@{
            Kind             = $kind
            Phase            = $phase
            Status           = $status
            Percent          = $percent
            PercentEstimated = $estimated
            DownloadedBytes  = $downloaded
            TotalBytes       = $total
            EstimatedBytes   = $estimate
            SpeedBytesPerSec = $speed
            SpeedText        = Format-UniRipYtdlpSpeed $speed
            EtaSeconds       = $eta
            EtaText          = Format-UniRipYtdlpEta $eta
            FragmentIndex    = $fragI
            FragmentCount    = $fragC
            Meaningful       = $true
            Raw              = $raw
        }
    }

    # Fallback: classic DASH / HLS percent line.
    # Exact: [download]  45.2% of  12.34MiB at  1.23MiB/s ETA 00:08
    # HLS:   [download]   3.2% of ~  3.87GiB at  512.00KiB/s ETA 01:23:45 (frag 40/1250)
    if ($raw -match '\[download\]\s+([\d.]+)%\s+of\s+(~)?\s*([\d.,]+\s*\S+)(?:\s+at\s+(\S+)\s+ETA\s+(\S+))?') {
        $pct = [double]::Parse($Matches[1], [Globalization.CultureInfo]::InvariantCulture)
        $estimated = -not [string]::IsNullOrEmpty($Matches[2])
        $totalBytes = ConvertFrom-UniRipYtdlpByteSizeText $Matches[3]
        $downloaded = $null
        if ($null -ne $totalBytes) { $downloaded = [long][Math]::Round($totalBytes * ($pct / 100.0)) }
        $speedText = if ($Matches[4]) { [string]$Matches[4] } else { '' }
        $etaText = if ($Matches[5]) { [string]$Matches[5] } else { '' }
        # ETA group may swallow a trailing "(frag" token when no space discipline; trim.
        if ($etaText -match '^(?<eta>[0-9:]+|Unknown|NA)') { $etaText = $Matches.eta }
        $fragI = $null; $fragC = $null
        if ($raw -match '\(frag\s+(\d+)/(\d+)\)') {
            $fragI = [int]$Matches[1]
            $fragC = [int]$Matches[2]
        }
        return [pscustomobject]@{
            Kind             = 'fallback'
            Phase            = 'downloading'
            Status           = 'downloading'
            Percent          = $pct
            PercentEstimated = $estimated
            DownloadedBytes  = $downloaded
            TotalBytes       = if ($estimated) { $null } else { $totalBytes }
            EstimatedBytes   = if ($estimated) { $totalBytes } else { $null }
            SpeedBytesPerSec = ConvertFrom-UniRipYtdlpSpeedText $speedText
            SpeedText        = $speedText
            EtaSeconds       = ConvertFrom-UniRipYtdlpEtaText $etaText
            EtaText          = $etaText
            FragmentIndex    = $fragI
            FragmentCount    = $fragC
            Meaningful       = $true
            Raw              = $raw
        }
    }

    if ($raw -match '\[Merger\]|\[ffmpeg\] Merging|Merging formats') {
        return [pscustomobject]@{ Kind = 'phase'; Phase = 'merging'; Status = 'merging'; Percent = [double]::NaN; PercentEstimated = $false; DownloadedBytes = $null; TotalBytes = $null; EstimatedBytes = $null; SpeedBytesPerSec = $null; SpeedText = ''; EtaSeconds = $null; EtaText = ''; FragmentIndex = $null; FragmentCount = $null; Meaningful = $true; Raw = $raw }
    }
    if ($raw -match '\[ExtractAudio\]|Extracting audio') {
        return [pscustomobject]@{ Kind = 'phase'; Phase = 'post-processing'; Status = 'extracting-audio'; Percent = [double]::NaN; PercentEstimated = $false; DownloadedBytes = $null; TotalBytes = $null; EstimatedBytes = $null; SpeedBytesPerSec = $null; SpeedText = ''; EtaSeconds = $null; EtaText = ''; FragmentIndex = $null; FragmentCount = $null; Meaningful = $true; Raw = $raw }
    }
    if ($raw -match '\[download\] Destination:') {
        return [pscustomobject]@{ Kind = 'phase'; Phase = 'downloading'; Status = 'downloading'; Percent = [double]::NaN; PercentEstimated = $false; DownloadedBytes = $null; TotalBytes = $null; EstimatedBytes = $null; SpeedBytesPerSec = $null; SpeedText = ''; EtaSeconds = $null; EtaText = ''; FragmentIndex = $null; FragmentCount = $null; Meaningful = $true; Raw = $raw }
    }
    if ($raw -match 'Extracting URL|\[info\]|Downloading webpage|Downloading API JSON|Downloading m3u8') {
        return [pscustomobject]@{ Kind = 'phase'; Phase = 'extracting'; Status = 'extracting'; Percent = [double]::NaN; PercentEstimated = $false; DownloadedBytes = $null; TotalBytes = $null; EstimatedBytes = $null; SpeedBytesPerSec = $null; SpeedText = ''; EtaSeconds = $null; EtaText = ''; FragmentIndex = $null; FragmentCount = $null; Meaningful = $true; Raw = $raw }
    }
    if ($raw -match '(?i)^ERROR:') {
        return [pscustomobject]@{ Kind = 'error'; Phase = 'error'; Status = 'error'; Percent = [double]::NaN; PercentEstimated = $false; DownloadedBytes = $null; TotalBytes = $null; EstimatedBytes = $null; SpeedBytesPerSec = $null; SpeedText = ''; EtaSeconds = $null; EtaText = ''; FragmentIndex = $null; FragmentCount = $null; Meaningful = $true; Raw = $raw }
    }

    return [pscustomobject]@{
        Kind             = 'other'
        Phase            = $null
        Status           = ''
        Percent          = [double]::NaN
        PercentEstimated = $false
        DownloadedBytes  = $null
        TotalBytes       = $null
        EstimatedBytes   = $null
        SpeedBytesPerSec = $null
        SpeedText        = ''
        EtaSeconds       = $null
        EtaText          = ''
        FragmentIndex    = $null
        FragmentCount    = $null
        Meaningful       = $false
        Raw              = $raw
    }
}

function Update-UniRipYtdlpProgressState {
    param(
        [Parameter(Mandatory = $true)] $State,
        [Parameter(Mandatory = $true)] $Parsed,
        [datetime] $UtcNow = [datetime]::UtcNow
    )

    $State.LastLine = [string]$Parsed.Raw
    $State.UpdatedAtUtc = $UtcNow

    if ($Parsed.Meaningful) {
        $safe = if (Get-Command Protect-UniRipperTextForRecord -ErrorAction SilentlyContinue) {
            Protect-UniRipperTextForRecord ([string]$Parsed.Raw)
        } else {
            [string]$Parsed.Raw
        }
        $State.LastMeaningfulLine = $safe
    }

    if ($Parsed.Phase) { $State.Phase = [string]$Parsed.Phase }
    if ($Parsed.Status) { $State.Status = [string]$Parsed.Status }

    if (-not [double]::IsNaN([double]$Parsed.Percent)) {
        $State.Percent = [double]$Parsed.Percent
        $State.PercentEstimated = [bool]$Parsed.PercentEstimated
    }
    elseif ($null -ne $Parsed.PercentEstimated) {
        # keep prior percent; still honor estimated flag when provided with bytes
    }

    $bytesMoved = $false
    if ($null -ne $Parsed.DownloadedBytes) {
        if ($null -eq $State.DownloadedBytes -or [long]$Parsed.DownloadedBytes -ne [long]$State.DownloadedBytes) {
            $bytesMoved = $true
        }
        $State.DownloadedBytes = $Parsed.DownloadedBytes
    }
    if ($null -ne $Parsed.TotalBytes) { $State.TotalBytes = $Parsed.TotalBytes }
    if ($null -ne $Parsed.EstimatedBytes) {
        $State.EstimatedBytes = $Parsed.EstimatedBytes
        if ($null -eq $State.TotalBytes) { $State.PercentEstimated = $true }
    }
    if ($null -ne $Parsed.SpeedBytesPerSec) {
        $State.SpeedBytesPerSec = $Parsed.SpeedBytesPerSec
        $State.SpeedText = Format-UniRipYtdlpSpeed $Parsed.SpeedBytesPerSec
    }
    elseif ($Parsed.SpeedText) {
        $State.SpeedText = [string]$Parsed.SpeedText
        $parsedSpeed = ConvertFrom-UniRipYtdlpSpeedText $Parsed.SpeedText
        if ($null -ne $parsedSpeed) { $State.SpeedBytesPerSec = $parsedSpeed }
    }
    if ($null -ne $Parsed.EtaSeconds) {
        $State.EtaSeconds = $Parsed.EtaSeconds
        $State.EtaText = Format-UniRipYtdlpEta $Parsed.EtaSeconds
    }
    elseif ($Parsed.EtaText) {
        $State.EtaText = [string]$Parsed.EtaText
        $parsedEta = ConvertFrom-UniRipYtdlpEtaText $Parsed.EtaText
        if ($null -ne $parsedEta) { $State.EtaSeconds = $parsedEta }
    }

    if ($null -ne $Parsed.FragmentIndex) {
        if ($null -eq $State.FragmentIndex -or [int]$Parsed.FragmentIndex -ne [int]$State.FragmentIndex) {
            $bytesMoved = $true
        }
        $State.FragmentIndex = $Parsed.FragmentIndex
    }
    if ($null -ne $Parsed.FragmentCount) { $State.FragmentCount = $Parsed.FragmentCount }

    if ($bytesMoved) { $State.BytesOrFragAtUtc = $UtcNow }
    return [bool]$bytesMoved
}

function Test-UniRipYtdlpStall {
    param(
        [Parameter(Mandatory = $true)] $State,
        [datetime] $UtcNow = [datetime]::UtcNow,
        [int] $WarnSeconds = 30,
        [int] $AbortSeconds = 120
    )
    if ($WarnSeconds -lt 1) { $WarnSeconds = 1 }
    if ($AbortSeconds -lt $WarnSeconds) { $AbortSeconds = $WarnSeconds }
    $idle = ($UtcNow - [datetime]$State.BytesOrFragAtUtc).TotalSeconds
    if ($idle -lt 0) { $idle = 0 }
    return [pscustomobject]@{
        IdleSeconds = [int][Math]::Floor($idle)
        Stalled     = ($idle -ge $WarnSeconds)
        Abort       = ($idle -ge $AbortSeconds)
        WarnSeconds = $WarnSeconds
        AbortSeconds = $AbortSeconds
    }
}

function Test-UniRipYtdlpIsLive {
    param(
        $IsLive,
        $LiveStatus
    )
    $status = if ($null -eq $LiveStatus) { '' } else { [string]$LiveStatus }
    # was_live VODs are finished recordings - not live. Only is_live / is_upcoming fail closed.
    if ($status -match '^(?i)was_live$') { return $false }
    if ($status -match '^(?i)(is_live|is_upcoming)$') { return $true }
    if ($null -eq $IsLive) { return $false }
    if ($IsLive -is [bool]) { return [bool]$IsLive }
    $text = [string]$IsLive
    if ($text -match '^(?i)true|1|yes$') { return $true }
    if ($text -match '^(?i)false|0|no|NA|None|null|$') { return $false }
    return $false
}

function ConvertFrom-UniRipYtdlpLiveProbeLine {
    param([Parameter(Mandatory = $true)][string] $Line)
    # Expected: is_live|live_status   (from --print)
    $t = $Line.Trim()
    if ($t -match '^(?<live>[^|]*)\|(?<status>.*)$') {
        return [pscustomobject]@{
            IsLive = $Matches.live.Trim()
            LiveStatus = $Matches.status.Trim()
            IsLiveSource = (Test-UniRipYtdlpIsLive -IsLive $Matches.live.Trim() -LiveStatus $Matches.status.Trim())
        }
    }
    return [pscustomobject]@{
        IsLive = $t
        LiveStatus = ''
        IsLiveSource = (Test-UniRipYtdlpIsLive -IsLive $t -LiveStatus '')
    }
}

function Format-UniRipYtdlpDashStatus {
    param(
        [Parameter(Mandatory = $true)] $State,
        [string] $StallMessage = ''
    )
    if ($StallMessage) { return $StallMessage }
    $phase = if ($State.Phase) { [string]$State.Phase } else { 'working' }
    $detail = [string]$State.LastMeaningfulLine
    if ($detail.Length -gt 90) { $detail = $detail.Substring(0, 87) + '...' }
    if ($detail) { return "$phase  |  $detail" }
    return $phase
}

function Format-UniRipYtdlpDashProgressText {
    param([Parameter(Mandatory = $true)] $State)

    $parts = New-Object System.Collections.Generic.List[string]
    if (-not [double]::IsNaN([double]$State.Percent)) {
        $pct = '{0:0.0}%' -f [double]$State.Percent
        if ($State.PercentEstimated) { $pct = '~' + $pct }
        $parts.Add($pct)
    }
    $done = Format-UniRipYtdlpByteSize $State.DownloadedBytes
    $total = if ($null -ne $State.TotalBytes) {
        Format-UniRipYtdlpByteSize $State.TotalBytes
    } elseif ($null -ne $State.EstimatedBytes) {
        '~' + (Format-UniRipYtdlpByteSize $State.EstimatedBytes)
    } else { '' }
    if ($done -and $total) { $parts.Add("$done/$total") }
    elseif ($done) { $parts.Add($done) }
    elseif ($total) { $parts.Add($total) }

    if ($State.SpeedText) { $parts.Add([string]$State.SpeedText) }
    if ($State.EtaText) { $parts.Add("ETA $($State.EtaText)") }
    if ($null -ne $State.FragmentIndex -and $null -ne $State.FragmentCount) {
        $parts.Add("frag $($State.FragmentIndex)/$($State.FragmentCount)")
    }
    elseif ($null -ne $State.FragmentIndex) {
        $parts.Add("frag $($State.FragmentIndex)")
    }
    return ($parts -join '  ')
}

function Get-UniRipYtdlpFailureEvidence {
    param(
        [Parameter(Mandatory = $true)][System.Collections.IEnumerable] $Lines,
        [Parameter(Mandatory = $true)] $State,
        [string] $EndReason,
        [int] $TailCount = 50
    )
    $all = @($Lines | ForEach-Object { [string]$_ })
    if ($all.Count -gt $TailCount) {
        $tail = $all[($all.Count - $TailCount)..($all.Count - 1)]
    } else {
        $tail = $all
    }
    $redacted = @($tail | ForEach-Object {
        if (Get-Command Protect-UniRipperTextForRecord -ErrorAction SilentlyContinue) {
            Protect-UniRipperTextForRecord $_
        } else { $_ }
    })
    $reason = if ($EndReason) { $EndReason } elseif ($State.EndReason) { [string]$State.EndReason } else { 'yt-dlp failed' }
    return [pscustomobject][ordered]@{
        endReason = $reason
        progress  = [ordered]@{
            phase            = [string]$State.Phase
            status           = [string]$State.Status
            percent          = if ([double]::IsNaN([double]$State.Percent)) { $null } else { [double]$State.Percent }
            percentEstimated = [bool]$State.PercentEstimated
            downloadedBytes  = $State.DownloadedBytes
            totalBytes       = $State.TotalBytes
            estimatedBytes   = $State.EstimatedBytes
            speedText        = [string]$State.SpeedText
            etaText          = [string]$State.EtaText
            fragmentIndex    = $State.FragmentIndex
            fragmentCount    = $State.FragmentCount
            lastMeaningfulLine = [string]$State.LastMeaningfulLine
        }
        toolOutputTail = [string[]]$redacted
        capturedAtUtc  = [datetime]::UtcNow.ToString('o')
    }
}

function Write-UniRipYtdlpJobEvidence {
    param(
        [Parameter(Mandatory = $true)] $Evidence,
        [string] $JobDirectory = $env:UNIRIPPER_JOB_DIR
    )
    if ([string]::IsNullOrWhiteSpace($JobDirectory)) { return $null }
    if (-not (Test-Path -LiteralPath $JobDirectory)) {
        New-Item -ItemType Directory -Path $JobDirectory -Force | Out-Null
    }
    $path = Join-Path $JobDirectory 'ytdlp-evidence.json'
    if (Get-Command Write-UniRipperJsonAtomic -ErrorAction SilentlyContinue) {
        Write-UniRipperJsonAtomic -Value $Evidence -Path $path
    } else {
        ($Evidence | ConvertTo-Json -Depth 8) | Set-Content -LiteralPath $path -Encoding UTF8
    }
    return $path
}

function Stop-UniRipProcessTree {
    param(
        [Parameter(Mandatory = $true)][System.Diagnostics.Process] $Process,
        [int] $WaitMs = 3000
    )
    if ($null -eq $Process) { return }
    try {
        if ($Process.HasExited) { return }
        $childProcessId = $Process.Id
        # /T kills the whole tree yt-dlp may have spawned (ffmpeg, etc.)
        & taskkill.exe @('/PID', "$childProcessId", '/T', '/F') 2>$null | Out-Null
        if (-not $Process.WaitForExit($WaitMs)) {
            try { $Process.Kill() } catch { }
        }
    }
    catch {
        try { if (-not $Process.HasExited) { $Process.Kill() } } catch { }
    }
}

function Get-UniRipYtdlpDownloadWatchSettings {
    param($Config)
    $warn = 30
    $abort = 120
    $liveCap = 0
    if ($Config -and $Config.download) {
        if ($null -ne $Config.download.stallWarnSeconds) {
            [void][int]::TryParse([string]$Config.download.stallWarnSeconds, [ref]$warn)
        }
        if ($null -ne $Config.download.stallAbortSeconds) {
            [void][int]::TryParse([string]$Config.download.stallAbortSeconds, [ref]$abort)
        }
        if ($null -ne $Config.download.liveMaxDurationSeconds) {
            [void][int]::TryParse([string]$Config.download.liveMaxDurationSeconds, [ref]$liveCap)
        }
    }
    if ($warn -lt 5) { $warn = 5 }
    if ($abort -lt $warn) { $abort = $warn }
    if ($liveCap -lt 0) { $liveCap = 0 }
    return [pscustomobject]@{
        StallWarnSeconds = $warn
        StallAbortSeconds = $abort
        LiveMaxDurationSeconds = $liveCap
    }
}
