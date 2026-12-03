param(
    [Parameter(Position = 0)][string] $Command,
    [string] $OutputPath,
    [switch] $NoOpen,
    [Parameter(ValueFromRemainingArguments = $true)][string[]] $Arguments
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'Core\UniRipper.Common.ps1')
. (Join-Path $PSScriptRoot 'Core\UniRipper.Contracts.ps1')
. (Join-Path $PSScriptRoot 'Core\UniRipper.Discovery.ps1')
. (Join-Path $PSScriptRoot 'Core\UniRipper.Jobs.ps1')

$remaining = @($Arguments | Where-Object { $null -ne $_ -and -not [string]::IsNullOrWhiteSpace([string]$_) })
if ([string]::IsNullOrWhiteSpace($Command) -and $remaining.Count -gt 0) {
    $Command = [string]$remaining[0]
    $Arguments = if ($remaining.Count -gt 1) { [string[]]($remaining | Select-Object -Skip 1) } else { @() }
}
else { $Arguments = [string[]]$remaining }

$profile = Initialize-UniRipperProfile
$config = Get-UniRipperConfig

function ConvertTo-UniRipperToggle([string] $Value) {
    if ($Value -match '^(?i)(on|true|1|yes)$') { return $true }
    if ($Value -match '^(?i)(off|false|0|no)$') { return $false }
    throw "Expected on or off, received: $Value"
}

if ($Command -eq 'config') {
    Write-Host $profile.ConfigPath
    if (-not $NoOpen) { Start-Process notepad.exe -ArgumentList @($profile.ConfigPath) | Out-Null }
    exit 0
}

if ($Command -eq 'runtime') {
    Write-Host $profile.Root
    exit 0
}

if ($Command -eq 'doctor') {
    $capabilities = Test-UniRipperCapabilities $config
    $capabilities | Format-Table -AutoSize
    if (@($capabilities | Where-Object { -not $_.available }).Count -gt 0) { exit 1 }
    exit 0
}

if ($Command -eq 'settings') {
    $setting = if (@($Arguments).Count -gt 0) { [string]$Arguments[0] } else { '' }
    if ([string]::IsNullOrWhiteSpace($setting)) {
        [pscustomobject]@{
            openOutputFolder = [bool]$config.behavior.openOutputFolder
            holdOnError = [bool]$config.behavior.holdOnError
            closeOnSuccess = $true
            configPath = $profile.ConfigPath
        } | Format-List
        exit 0
    }
    if (@($Arguments).Count -lt 2) { Write-Error 'Usage: uniripper settings <open-folder|hold-on-error> <on|off>'; exit 1 }
    $enabled = ConvertTo-UniRipperToggle ([string]$Arguments[1])
    switch ($setting.ToLowerInvariant()) {
        'open-folder' { $config.behavior.openOutputFolder = $enabled }
        'hold-on-error' { $config.behavior.holdOnError = $enabled }
        default { Write-Error "Unknown setting: $setting"; exit 1 }
    }
    Write-UniRipperJsonAtomic -Value $config -Path $profile.ConfigPath
    Write-Host "$setting = $($enabled.ToString().ToLowerInvariant())"
    exit 0
}

if ($Command -eq 'jobs') {
    Get-UniRipperJobs | Format-Table id,status,operation,createdAtUtc,requestFingerprint -AutoSize
    exit 0
}

if ($Command -eq 'job') {
    $id = if (@($Arguments).Count -gt 0) { [string]$Arguments[0] } else { '' }
    if ([string]::IsNullOrWhiteSpace($id)) { Write-Error 'Usage: uniripper job <id-or-prefix>'; exit 1 }
    Get-UniRipperJobRecord -Id $id | ConvertTo-Json -Depth 12
    exit 0
}

if ($Command -eq 'discover') {
    $query = (@($Arguments) -join ' ').Trim()
    if ([string]::IsNullOrWhiteSpace($query)) { Write-Error 'Usage: uniripper discover <path|url|search text>'; exit 1 }
    Resolve-UniRipperDiscovery -InputValue $query -Config $config | ConvertTo-Json -Depth 10
    exit 0
}

if ([string]::IsNullOrWhiteSpace($Command) -or $Command -in @('help','-h','--help','/?')) {
    & (Join-Path $PSScriptRoot 'UniRipper.Dispatcher.ps1') help
    exit $LASTEXITCODE
}

$knownOperations = @('rip','mp4','mp3','audio','stem','instrumental','vocals','drums','bass','instruments','videostem','remux')
$operation = $Command.ToLowerInvariant()
$mediaInput = @($Arguments)
$implicitRip = $operation -notin $knownOperations
if ($implicitRip) {
    $mediaInput = @($Command) + @($Arguments)
    $operation = 'rip'
}

$requestedStems = if ($operation -eq 'stem') { @($Arguments | Where-Object { $_ -in @('vocals','drums','bass','instruments','other') }) } elseif ($operation -in @('vocals','drums','bass','instruments')) { @($operation) } else { @() }
$intentInput = if ($operation -eq 'stem' -and $mediaInput.Count -gt 0) { @($mediaInput[0]) } else { $mediaInput }
$effectiveNoOpen = [bool]$NoOpen -or -not [bool]$config.behavior.openOutputFolder
$intent = New-UniRipperMediaIntent -Operation $operation -OriginalInput $intentInput -RequestedStems $requestedStems -OutputOverride $OutputPath -NoOpen:$effectiveNoOpen
$discoveryInput = if ($implicitRip) { (@($mediaInput) -join ' ') } else { [string]$mediaInput[0] }
$discovery = Resolve-UniRipperDiscovery -InputValue $discoveryInput -Config $config
$handle = Start-UniRipperJob -Intent $intent -Discovery $discovery
$exitCode = 1
$errorText = @()
$result = $null
$previousJobLauncher = $env:UNIRIPPER_JOB_LAUNCHER
$previousJobDir = $env:UNIRIPPER_JOB_DIR

try {
    $env:UNIRIPPER_JOB_LAUNCHER = '1'
    $env:UNIRIPPER_JOB_DIR = $handle.Directory
    $dispatch = New-Object System.Collections.Generic.List[string]
    $selectedSource = [string]$discovery.selectedCandidate.source
    if ($implicitRip) {
        $dispatch.Add($selectedSource)
    }
    else {
        $dispatch.Add($Command)
        $argumentIndex = 0
        foreach ($item in @($Arguments)) {
            if ($argumentIndex -eq 0) { $dispatch.Add($selectedSource) } else { $dispatch.Add($item) }
            $argumentIndex++
        }
    }
    if (-not [string]::IsNullOrWhiteSpace($OutputPath)) { $dispatch.Add('-OutputPath'); $dispatch.Add($OutputPath) }
    if ($effectiveNoOpen) { $dispatch.Add('-NoOpen') }
    $dispatcher = Join-Path $PSScriptRoot 'UniRipper.Dispatcher.ps1'
    & powershell.exe -NoProfile -ExecutionPolicy Bypass -File $dispatcher @($dispatch.ToArray())
    # [int]$null becomes 0 and falsely marks a failed child as succeeded.
    if ($null -eq $LASTEXITCODE) {
        $exitCode = 1
        $errorText = @('Compatibility engine returned no exit code.')
    }
    else {
        $exitCode = [int]$LASTEXITCODE
        if ($exitCode -ne 0) { $errorText = @("Compatibility engine exited with code $exitCode.") }
    }
}
catch {
    $errorText = @($_.Exception.Message)
    Write-Host (Protect-UniRipperTextForRecord $_.Exception.Message) -ForegroundColor Red
    $exitCode = 1
}
finally {
    if ($null -eq $previousJobLauncher) { Remove-Item Env:\UNIRIPPER_JOB_LAUNCHER -ErrorAction SilentlyContinue }
    else { $env:UNIRIPPER_JOB_LAUNCHER = $previousJobLauncher }
    if ($null -eq $previousJobDir) { Remove-Item Env:\UNIRIPPER_JOB_DIR -ErrorAction SilentlyContinue }
    else { $env:UNIRIPPER_JOB_DIR = $previousJobDir }

    $endReason = ''
    $evidencePath = Join-Path $handle.Directory 'ytdlp-evidence.json'
    if ($exitCode -ne 0 -and (Test-Path -LiteralPath $evidencePath -PathType Leaf)) {
        try {
            $ev = Get-Content -LiteralPath $evidencePath -Raw | ConvertFrom-Json
            if ($ev.endReason) {
                $endReason = [string]$ev.endReason
                $errorText = @($endReason) + @($errorText)
            }
        } catch { }
    }
    $childErrorPath = Join-Path $handle.Directory 'unirip-error.txt'
    if ($exitCode -ne 0 -and (Test-Path -LiteralPath $childErrorPath -PathType Leaf)) {
        $childError = @((Get-Content -LiteralPath $childErrorPath -Raw) -split "`r?`n" | ForEach-Object { $_.Trim() } | Where-Object { $_ -and $_.TrimEnd(':') -ne $endReason } | Select-Object -First 3)
        if ($childError.Count) { $errorText = $childError + @($errorText) }
    }
    $outputListPath = Join-Path $handle.Directory 'unirip-output.txt'
    $outputFiles = @(if (Test-Path -LiteralPath $outputListPath -PathType Leaf) { Get-Content -LiteralPath $outputListPath | Where-Object { $_.Trim() } })
    $result = Complete-UniRipperJob -Handle $handle -ExitCode $exitCode -OutputFiles $outputFiles -Errors $errorText -EndReason $endReason
}

if ($exitCode -ne 0 -and [bool]$config.behavior.holdOnError -and $env:UNIRIPPER_NO_DASH -ne '1' -and $Host -and $Host.UI -and $Host.UI.RawUI) {
    Write-Host "Job $($handle.Job.id) failed. Error fingerprint: $($result.errorFingerprint)" -ForegroundColor Red
    Write-Host 'Press Enter to close.'
    try { [Console]::ReadLine() | Out-Null } catch { }
}

exit $exitCode
