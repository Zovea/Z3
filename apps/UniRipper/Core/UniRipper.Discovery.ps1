function Get-UniRipperDiscoveryTokens {
    param([string] $Value)
    if ([string]::IsNullOrWhiteSpace($Value)) { return @() }
    $base = [IO.Path]::GetFileNameWithoutExtension($Value).ToLowerInvariant()
    $tokens = @($base -split '[^a-z0-9]+' | Where-Object { $_.Length -gt 1 -and $_ -notin @('the','and','official','audio','video','lyrics','lyric') } | Select-Object -Unique)
    return [string[]]$tokens
}

function Get-UniRipperDiscoveryScore {
    param([string] $Query, [string] $Title)
    $queryTokens = @(Get-UniRipperDiscoveryTokens $Query)
    if ($queryTokens.Count -eq 0) { return 0.0 }
    $titleTokens = @(Get-UniRipperDiscoveryTokens $Title)
    $matched = @($queryTokens | Where-Object { $titleTokens -contains $_ }).Count
    $coverage = [double]$matched / [double]$queryTokens.Count
    $precision = if ($titleTokens.Count -gt 0) { [double]$matched / [double]$titleTokens.Count } else { 0.0 }
    $normalizedQuery = ($queryTokens -join ' ')
    $normalizedTitle = ($titleTokens -join ' ')
    $exactBonus = if ($normalizedTitle -eq $normalizedQuery) { 0.15 } else { 0.0 }
    return [Math]::Min(1.0, [Math]::Round(($coverage * 0.65) + ($precision * 0.20) + $exactBonus, 4))
}

function ConvertTo-UniRipperDiscoveryQuery {
    param([string] $InputValue)
    $value = $InputValue.Trim('"').Trim("'").Trim()
    if ($value -match '^(?i)(query|search|song|track|album|lp):\s*(.+)$') { return $Matches[2].Trim() }
    if ($value -match '^(?i)(ytsearch\d*|ytsearchdate\d*|scsearch\d*):(.+)$') { return $Matches[2].Trim() }
    return $value
}

function Get-UniRipperLocalDiscoveryCandidates {
    param(
        [Parameter(Mandatory = $true)][string] $Query,
        [Parameter(Mandatory = $true)] $Config
    )
    if (-not $Config.discovery.localFirst) { return @() }
    $limit = [Math]::Max(1, [int]$Config.discovery.candidateCount)
    $maxFiles = if ($Config.discovery.maxLocalFiles) { [Math]::Max($limit, [int]$Config.discovery.maxLocalFiles) } else { 5000 }
    $roots = New-Object System.Collections.Generic.List[string]
    foreach ($configuredRoot in @($Config.discovery.localRoots)) {
        $resolved = Resolve-UniRipperPath -Value ([string]$configuredRoot) -BasePath $env:USERPROFILE
        if ($resolved -and (Test-Path -LiteralPath $resolved -PathType Container)) { $roots.Add($resolved) }
    }
    if ($roots.Count -eq 0) {
        $audioRoot = Resolve-UniRipperOutputPath -Config $Config -Kind audio
        if ($audioRoot -and (Test-Path -LiteralPath $audioRoot -PathType Container)) { $roots.Add($audioRoot) }
    }

    $extensions = @('.mp3','.m4a','.aac','.flac','.wav','.ogg','.opus','.mp4','.mkv','.mov','.webm')
    $candidates = New-Object System.Collections.Generic.List[object]
    $seen = 0
    foreach ($root in @($roots | Select-Object -Unique)) {
        try {
            foreach ($file in [IO.Directory]::EnumerateFiles($root, '*', [IO.SearchOption]::AllDirectories)) {
                $seen++
                if ($seen -gt $maxFiles) { break }
                if ([IO.Path]::GetExtension($file).ToLowerInvariant() -notin $extensions) { continue }
                $title = [IO.Path]::GetFileNameWithoutExtension($file)
                $score = Get-UniRipperDiscoveryScore -Query $Query -Title $title
                if ($score -le 0) { continue }
                $candidates.Add((New-UniRipperDiscoveryCandidate -Provider local -Source $file -Title $title -Confidence $score -Reason "Local-library token match ($([Math]::Round($score * 100))%)."))
            }
        }
        catch { continue }
        if ($seen -gt $maxFiles) { break }
    }
    return @($candidates | Sort-Object Confidence -Descending | Select-Object -First $limit)
}

function Get-UniRipperRemoteDiscoveryCandidates {
    param(
        [Parameter(Mandatory = $true)][string] $Query,
        [Parameter(Mandatory = $true)] $Config
    )
    if ($Config.discovery.enumerateRemote -eq $false) { return [pscustomobject]@{ Candidates = @(); Warnings = @('Remote enumeration is disabled by configuration.') } }
    $limit = [Math]::Max(1, [int]$Config.discovery.candidateCount)
    $ytDlp = Resolve-UniRipperToolPath -Name 'yt-dlp.exe' -Config $Config
    if (-not (Test-Path -LiteralPath $ytDlp -PathType Leaf)) { return [pscustomobject]@{ Candidates = @(); Warnings = @("yt-dlp not found: $ytDlp") } }
    $lastWarning = $null
    for ($attempt = 1; $attempt -le 2; $attempt++) {
        try {
            $jsonLines = & $ytDlp '--flat-playlist' '--dump-single-json' '--no-warnings' "ytsearch$limit`:$Query" 2>$null
            if ($LASTEXITCODE -ne 0 -or -not $jsonLines) {
                $lastWarning = "Remote enumeration attempt $attempt failed with yt-dlp exit code $LASTEXITCODE."
                continue
            }
            $payload = ($jsonLines -join "`n") | ConvertFrom-Json
            $candidates = @()
            foreach ($entry in @($payload.entries)) {
                if (-not $entry) { continue }
                $source = [string]$entry.webpage_url
                if ([string]::IsNullOrWhiteSpace($source)) {
                    $raw = [string]$entry.url
                    $source = if ($raw -match '^https?://') { $raw } elseif (-not [string]::IsNullOrWhiteSpace($raw)) { "https://www.youtube.com/watch?v=$raw" } else { $null }
                }
                if ([string]::IsNullOrWhiteSpace($source)) { continue }
                $title = [string]$entry.title
                $score = Get-UniRipperDiscoveryScore -Query $Query -Title $title
                $candidates += New-UniRipperDiscoveryCandidate -Provider youtube -Source $source -Title $title -Artist ([string]$entry.channel) -DurationSeconds $entry.duration -Confidence $score -Reason "Remote title token match ($([Math]::Round($score * 100))%)."
            }
            $sorted = @($candidates | Sort-Object Confidence -Descending | Select-Object -First $limit)
            if ($sorted.Count -gt 0) { return [pscustomobject]@{ Candidates = $sorted; Warnings = @() } }
            $lastWarning = "Remote enumeration attempt $attempt returned no usable candidates."
        }
        catch { $lastWarning = "Remote enumeration attempt $attempt failed: $($_.Exception.Message)" }
    }
    return [pscustomobject]@{ Candidates = @(); Warnings = @($lastWarning) }
}

function Resolve-UniRipperDiscovery {
    param(
        [Parameter(Mandatory = $true)][string] $InputValue,
        [Parameter(Mandatory = $true)] $Config,
        [switch] $SkipRemote
    )
    $original = $InputValue.Trim('"').Trim("'").Trim()
    $query = ConvertTo-UniRipperDiscoveryQuery $original
    $candidates = New-Object System.Collections.Generic.List[object]
    $warnings = New-Object System.Collections.Generic.List[string]
    $decision = $null

    if ($original -match '^(?i)unirip://') {
        $selected = New-UniRipperDiscoveryCandidate -Provider protocol -Source $original -Title $original -Confidence 1 -Reason 'UniRipper protocol URL supplied.' -Disposition selected
        $candidates.Add($selected); $decision = 'direct-protocol'
    }
    elseif ($original -match '^https?://') {
        $selected = New-UniRipperDiscoveryCandidate -Provider direct-url -Source $original -Title $original -Confidence 1 -Reason 'Direct URL supplied.' -Disposition selected
        $candidates.Add($selected); $decision = 'direct-url'
    }
    elseif (Test-Path -LiteralPath $original -PathType Leaf) {
        $resolved = (Resolve-Path -LiteralPath $original).Path
        $selected = New-UniRipperDiscoveryCandidate -Provider local -Source $resolved -Title ([IO.Path]::GetFileNameWithoutExtension($resolved)) -Confidence 1 -Reason 'Existing local file supplied.' -Disposition selected
        $candidates.Add($selected); $decision = 'direct-local'
    }
    else {
        $local = @(Get-UniRipperLocalDiscoveryCandidates -Query $query -Config $Config)
        foreach ($candidate in $local) { $candidates.Add($candidate) }
        $threshold = [double]$Config.discovery.minimumAutoSelectConfidence
        $selected = @($local | Where-Object { $_.confidence -ge $threshold } | Select-Object -First 1)
        if ($selected.Count -gt 0) {
            $selected = $selected[0]
            $selected.disposition = 'selected'
            $decision = 'local-auto'
        }
        else {
            if ($SkipRemote -or $original -match '^(?i)(album|lp|ytsearch|ytsearchdate|scsearch)') {
                $remote = @()
            }
            else {
                $remoteResult = Get-UniRipperRemoteDiscoveryCandidates -Query $query -Config $Config
                $remote = @($remoteResult.Candidates)
                foreach ($warning in @($remoteResult.Warnings)) { if ($warning) { $warnings.Add([string]$warning) } }
            }
            foreach ($candidate in $remote) { $candidates.Add($candidate) }
            if ($remote.Count -gt 0) {
                $selected = $remote[0]
                $selected.disposition = 'selected'
                $decision = if ($selected.confidence -ge $threshold) { 'remote-auto' } else { 'remote-auto-low-confidence' }
            }
            else {
                $selected = New-UniRipperDiscoveryCandidate -Provider compatibility-search -Source $original -Title $query -Confidence 0.25 -Reason 'No enumerated candidate; compatibility engine will resolve the original search text.' -Disposition selected
                $candidates.Add($selected)
                $decision = 'compatibility-fallback'
            }
        }
        foreach ($candidate in $candidates) {
            if ($candidate.id -ne $selected.id -and $candidate.disposition -eq 'candidate') { $candidate.disposition = 'rejected' }
        }
    }

    return [pscustomobject][ordered]@{
        contract = 'DiscoveryManifest'; schemaVersion = 1; originalInput = $original; normalizedQuery = $query
        decision = $decision; selectedCandidate = $selected; candidates = [object[]]$candidates.ToArray()
        warnings = [string[]]$warnings.ToArray()
        createdAtUtc = [DateTime]::UtcNow.ToString('o')
    }
}
