function New-UniRipperMediaIntent {
    param(
        [Parameter(Mandatory = $true)][ValidateSet('rip','mp4','mp3','audio','stem','instrumental','vocals','drums','bass','instruments','videostem','remux')][string] $Operation,
        [Parameter(Mandatory = $true)][string[]] $OriginalInput,
        [string[]] $RequestedStems = @(),
        [string] $OutputOverride,
        [string] $QualityProfile = 'compatible',
        [switch] $NoOpen
    )
    $cleanInput = @($OriginalInput | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
    if ($cleanInput.Count -eq 0) { throw 'MediaIntent requires at least one non-empty input.' }
    return [pscustomobject][ordered]@{
        contract = 'MediaIntent'
        schemaVersion = 1
        operation = $Operation.ToLowerInvariant()
        originalInput = [string[]]$cleanInput
        requestedStems = [string[]]@($RequestedStems | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
        outputOverride = if ([string]::IsNullOrWhiteSpace($OutputOverride)) { $null } else { $OutputOverride }
        qualityProfile = $QualityProfile
        noOpen = [bool]$NoOpen
    }
}

function New-UniRipperDiscoveryCandidate {
    param(
        [string] $Id,
        [Parameter(Mandatory = $true)][string] $Provider,
        [Parameter(Mandatory = $true)][string] $Source,
        [string] $Title,
        [string] $Artist,
        [Nullable[double]] $DurationSeconds,
        [ValidateRange(0,1)][double] $Confidence = 0,
        [string] $Reason,
        [ValidateSet('candidate','selected','rejected')][string] $Disposition = 'candidate'
    )
    if ([string]::IsNullOrWhiteSpace($Id)) {
        $sha = [Security.Cryptography.SHA256]::Create()
        try {
            $bytes = [Text.Encoding]::UTF8.GetBytes("$Provider|$Source")
            $Id = ([BitConverter]::ToString($sha.ComputeHash($bytes))).Replace('-', '').Substring(0, 16).ToLowerInvariant()
        }
        finally { $sha.Dispose() }
    }
    return [pscustomobject][ordered]@{
        contract = 'DiscoveryCandidate'; schemaVersion = 1; id = $Id; provider = $Provider; source = $Source
        title = $Title; artist = $Artist; durationSeconds = $DurationSeconds; confidence = $Confidence
        reason = $Reason; disposition = $Disposition
    }
}

function New-UniRipperJob {
    param([Parameter(Mandatory = $true)] $Intent, [string] $Id)
    if ($Intent.contract -ne 'MediaIntent') { throw 'Job requires a MediaIntent.' }
    if ([string]::IsNullOrWhiteSpace($Id)) { $Id = [Guid]::NewGuid().ToString('N') }
    $now = [DateTime]::UtcNow.ToString('o')
    $fingerprintFields = [ordered]@{
        operation = [string]$Intent.operation
        input = [string[]]@($Intent.originalInput | ForEach-Object { Get-UniRipperFingerprintInput ([string]$_) })
        requestedStems = [string[]]@($Intent.requestedStems | Sort-Object)
        outputOverride = [string]$Intent.outputOverride
        qualityProfile = [string]$Intent.qualityProfile
    }
    $requestFingerprint = Get-UniRipperTextFingerprint ($fingerprintFields | ConvertTo-Json -Compress -Depth 5)
    return [pscustomobject][ordered]@{
        contract = 'Job'; schemaVersion = 2; id = $Id; requestFingerprint = $requestFingerprint; intent = $Intent; discovery = $null; selectedCandidate = $null
        status = 'running'; createdAtUtc = $now; updatedAtUtc = $now; retryCount = 0; cancelRequested = $false
    }
}

function New-UniRipperJobResult {
    param(
        [Parameter(Mandatory = $true)][string] $JobId,
        [Parameter(Mandatory = $true)][ValidateSet('succeeded','failed','cancelled')][string] $Status,
        [string[]] $OutputFiles = @(),
        [string[]] $Warnings = @(),
        [string[]] $Errors = @(),
        [hashtable] $ToolVersions = @{},
        [int] $ExitCode = 0,
        $ToolEvidence = $null,
        [string] $EndReason = ''
    )
    if ($Status -eq 'succeeded' -and @($OutputFiles).Count -eq 0) {
        $Warnings = @($Warnings) + 'Compatibility engine did not report output paths to the job layer.'
    }
    $storedWarnings = [string[]]@($Warnings | ForEach-Object { Protect-UniRipperTextForRecord ([string]$_) })
    $storedErrors = [string[]]@($Errors | ForEach-Object { Protect-UniRipperTextForRecord ([string]$_) })
    $errorFingerprint = $null
    if ($Status -eq 'failed') {
        $signature = "exit=$ExitCode|" + ((@($storedErrors) -join "`n") -replace '(?i)https?://\S+', '[url]' -replace '[A-Z]:\\[^\r\n]+', '[path]')
        $errorFingerprint = Get-UniRipperTextFingerprint $signature
    }
    $reason = $EndReason
    if ([string]::IsNullOrWhiteSpace($reason) -and $ToolEvidence -and $ToolEvidence.endReason) {
        $reason = [string]$ToolEvidence.endReason
    }
    if (-not [string]::IsNullOrWhiteSpace($reason)) {
        $reason = Protect-UniRipperTextForRecord $reason
    }
    $result = [ordered]@{
        contract = 'JobResult'; schemaVersion = 2; jobId = $JobId; status = $Status; exitCode = $ExitCode; errorFingerprint = $errorFingerprint
        outputFiles = [string[]]$OutputFiles; warnings = $storedWarnings; errors = $storedErrors
        toolVersions = $ToolVersions; completedAtUtc = [DateTime]::UtcNow.ToString('o')
    }
    if (-not [string]::IsNullOrWhiteSpace($reason)) { $result['endReason'] = $reason }
    if ($null -ne $ToolEvidence) { $result['toolEvidence'] = $ToolEvidence }
    return [pscustomobject]$result
}
