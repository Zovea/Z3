function Start-UniRipperJob {
    param([Parameter(Mandatory = $true)] $Intent, $Discovery, [string] $RuntimeRoot)
    $profile = Initialize-UniRipperProfile $RuntimeRoot
    $job = New-UniRipperJob -Intent $Intent
    $persistedIntent = $Intent | ConvertTo-Json -Depth 8 | ConvertFrom-Json
    $persistedIntent.originalInput = [string[]]@($persistedIntent.originalInput | ForEach-Object { Protect-UniRipperInputForRecord ([string]$_) })
    $job.intent = $persistedIntent
    if ($Discovery) {
        $persistedDiscovery = $Discovery | ConvertTo-Json -Depth 10 | ConvertFrom-Json
        $persistedDiscovery.originalInput = Protect-UniRipperInputForRecord ([string]$persistedDiscovery.originalInput)
        $persistedDiscovery.normalizedQuery = Protect-UniRipperTextForRecord (Protect-UniRipperInputForRecord ([string]$persistedDiscovery.normalizedQuery))
        $persistedDiscovery.warnings = [string[]]@($persistedDiscovery.warnings | ForEach-Object { Protect-UniRipperTextForRecord ([string]$_) })
        foreach ($candidate in @($persistedDiscovery.candidates)) {
            $candidate.source = Protect-UniRipperInputForRecord ([string]$candidate.source)
            $candidate.title = Protect-UniRipperTextForRecord (Protect-UniRipperInputForRecord ([string]$candidate.title))
        }
        if ($persistedDiscovery.selectedCandidate) {
            $persistedDiscovery.selectedCandidate.source = Protect-UniRipperInputForRecord ([string]$persistedDiscovery.selectedCandidate.source)
            $persistedDiscovery.selectedCandidate.title = Protect-UniRipperTextForRecord (Protect-UniRipperInputForRecord ([string]$persistedDiscovery.selectedCandidate.title))
        }
        $job.discovery = $persistedDiscovery
        $job.selectedCandidate = $persistedDiscovery.selectedCandidate
    }
    $jobDirectory = Join-Path $profile.Jobs $job.id
    New-Item -ItemType Directory -Path $jobDirectory -Force | Out-Null
    Write-UniRipperJsonAtomic -Value $job -Path (Join-Path $jobDirectory 'job.json')
    if ($Discovery) { Write-UniRipperJsonAtomic -Value $job.discovery -Path (Join-Path $jobDirectory 'discovery.json') }
    return [pscustomobject]@{ Job = $job; Directory = $jobDirectory }
}

function Complete-UniRipperJob {
    param(
        [Parameter(Mandatory = $true)] $Handle,
        [Parameter(Mandatory = $true)][int] $ExitCode,
        [string[]] $OutputFiles = @(),
        [string[]] $Warnings = @(),
        [string[]] $Errors = @(),
        $ToolEvidence = $null,
        [string] $EndReason = ''
    )
    $status = if ($ExitCode -eq 0) { 'succeeded' } else { 'failed' }
    $Handle.Job.status = $status
    $Handle.Job.updatedAtUtc = [DateTime]::UtcNow.ToString('o')

    $evidence = $ToolEvidence
    $evidencePath = Join-Path $Handle.Directory 'ytdlp-evidence.json'
    if ($null -eq $evidence -and (Test-Path -LiteralPath $evidencePath -PathType Leaf)) {
        try { $evidence = Get-Content -LiteralPath $evidencePath -Raw | ConvertFrom-Json } catch { $evidence = $null }
    }

    # Successful runs only keep tool evidence when privacy.retainToolOutput is true.
    if ($status -eq 'succeeded') {
        $retain = $false
        try {
            $cfg = Get-UniRipperConfig
            $retain = [bool]$cfg.privacy.retainToolOutput
        } catch { }
        if (-not $retain) {
            $evidence = $null
            if (Test-Path -LiteralPath $evidencePath -PathType Leaf) {
                Remove-Item -LiteralPath $evidencePath -Force -ErrorAction SilentlyContinue
            }
        }
    }

    $result = New-UniRipperJobResult -JobId $Handle.Job.id -Status $status -OutputFiles $OutputFiles -Warnings $Warnings -Errors $Errors -ExitCode $ExitCode -ToolEvidence $evidence -EndReason $EndReason
    Write-UniRipperJsonAtomic -Value $Handle.Job -Path (Join-Path $Handle.Directory 'job.json')
    Write-UniRipperJsonAtomic -Value $result -Path (Join-Path $Handle.Directory 'result.json')
    return $result
}

function Get-UniRipperJobs {
    param([int] $Limit = 20, [string] $RuntimeRoot)
    $profile = Initialize-UniRipperProfile $RuntimeRoot
    $items = New-Object System.Collections.Generic.List[object]
    foreach ($directory in @(Get-ChildItem -LiteralPath $profile.Jobs -Directory -ErrorAction SilentlyContinue | Sort-Object LastWriteTimeUtc -Descending | Select-Object -First $Limit)) {
        $jobPath = Join-Path $directory.FullName 'job.json'
        if (-not (Test-Path -LiteralPath $jobPath -PathType Leaf)) { continue }
        try {
            $job = Get-Content -LiteralPath $jobPath -Raw | ConvertFrom-Json
            $items.Add([pscustomobject]@{
                id = $job.id; status = $job.status; operation = $job.intent.operation
                createdAtUtc = $job.createdAtUtc; requestFingerprint = $job.requestFingerprint
            })
        }
        catch { }
    }
    return [object[]]$items.ToArray()
}

function Get-UniRipperJobRecord {
    param([Parameter(Mandatory = $true)][string] $Id, [string] $RuntimeRoot)
    if ($Id -notmatch '^[a-fA-F0-9]{4,32}$') { throw 'Job ID must be a hexadecimal ID or prefix.' }
    $profile = Initialize-UniRipperProfile $RuntimeRoot
    $matches = @(Get-ChildItem -LiteralPath $profile.Jobs -Directory -ErrorAction SilentlyContinue | Where-Object { $_.Name -like "$Id*" })
    if ($matches.Count -eq 0) { throw "Job not found: $Id" }
    if ($matches.Count -gt 1) { throw "Job prefix is ambiguous: $Id" }
    $jobPath = Join-Path $matches[0].FullName 'job.json'
    $resultPath = Join-Path $matches[0].FullName 'result.json'
    return [pscustomobject][ordered]@{
        job = Get-Content -LiteralPath $jobPath -Raw | ConvertFrom-Json
        result = if (Test-Path -LiteralPath $resultPath -PathType Leaf) { Get-Content -LiteralPath $resultPath -Raw | ConvertFrom-Json } else { $null }
        directory = $matches[0].FullName
    }
}
