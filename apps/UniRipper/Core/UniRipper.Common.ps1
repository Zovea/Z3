function Get-UniRipperAppRoot {
    return [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
}

function Get-UniRipperRuntimeRoot {
    param([string] $Override)

    if (-not [string]::IsNullOrWhiteSpace($Override)) {
        return [IO.Path]::GetFullPath([Environment]::ExpandEnvironmentVariables($Override))
    }
    if (-not [string]::IsNullOrWhiteSpace($env:UNIRIPPER_RUNTIME_ROOT)) {
        return [IO.Path]::GetFullPath([Environment]::ExpandEnvironmentVariables($env:UNIRIPPER_RUNTIME_ROOT))
    }
    $local = [Environment]::GetFolderPath([Environment+SpecialFolder]::LocalApplicationData)
    if ([string]::IsNullOrWhiteSpace($local)) { $local = $env:LOCALAPPDATA }
    return Join-Path $local 'UniRipper'
}

function Get-UniRipperRuntimePath {
    param(
        [Parameter(Mandatory = $true)][ValidateSet('logs','history','jobs','cache','temp','state')][string] $Kind,
        [string] $RuntimeRoot
    )
    return Join-Path (Get-UniRipperRuntimeRoot $RuntimeRoot) $Kind
}

function Initialize-UniRipperProfile {
    param([string] $RuntimeRoot)

    $root = Get-UniRipperRuntimeRoot $RuntimeRoot
    foreach ($path in @($root, 'logs', 'history', 'jobs', 'cache', 'temp', 'state')) {
        $resolved = if ($path -eq $root) { $root } else { Join-Path $root $path }
        if (-not (Test-Path -LiteralPath $resolved)) {
            New-Item -ItemType Directory -Path $resolved -Force | Out-Null
        }
    }

    $configPath = Join-Path $root 'config.json'
    if (-not (Test-Path -LiteralPath $configPath)) {
        $defaultPath = Join-Path (Get-UniRipperAppRoot) 'defaults\settings.default.json'
        if (-not (Test-Path -LiteralPath $defaultPath)) { throw "Missing default configuration: $defaultPath" }
        Copy-Item -LiteralPath $defaultPath -Destination $configPath
    }

    return [pscustomobject]@{
        Root = $root
        ConfigPath = $configPath
        Logs = Join-Path $root 'logs'
        History = Join-Path $root 'history'
        Jobs = Join-Path $root 'jobs'
        Cache = Join-Path $root 'cache'
        Temp = Join-Path $root 'temp'
        State = Join-Path $root 'state'
    }
}

function Get-UniRipperConfig {
    param([string] $RuntimeRoot)

    $profile = Initialize-UniRipperProfile $RuntimeRoot
    try { $config = Get-Content -LiteralPath $profile.ConfigPath -Raw | ConvertFrom-Json }
    catch { throw "Invalid UniRipper configuration at $($profile.ConfigPath): $($_.Exception.Message)" }
    if ($null -eq $config.schemaVersion -or [int]$config.schemaVersion -ne 1) {
        throw "Unsupported UniRipper config schemaVersion '$($config.schemaVersion)'. Expected 1."
    }
    $defaultPath = Join-Path (Get-UniRipperAppRoot) 'defaults\settings.default.json'
    $defaults = Get-Content -LiteralPath $defaultPath -Raw | ConvertFrom-Json
    $changed = Merge-UniRipperConfigDefaults -Target $config -Defaults $defaults
    if ($changed) { Write-UniRipperJsonAtomic -Value $config -Path $profile.ConfigPath }
    return $config
}

function Merge-UniRipperConfigDefaults {
    param(
        [Parameter(Mandatory = $true)] $Target,
        [Parameter(Mandatory = $true)] $Defaults
    )
    $changed = $false
    foreach ($property in $Defaults.PSObject.Properties) {
        $existing = $Target.PSObject.Properties[$property.Name]
        if (-not $existing) {
            $Target | Add-Member -NotePropertyName $property.Name -NotePropertyValue $property.Value
            $changed = $true
            continue
        }
        $defaultValue = $property.Value
        $targetValue = $existing.Value
        if ($null -ne $defaultValue -and $null -ne $targetValue -and $defaultValue -is [pscustomobject] -and $targetValue -is [pscustomobject]) {
            if (Merge-UniRipperConfigDefaults -Target $targetValue -Defaults $defaultValue) { $changed = $true }
        }
    }
    return $changed
}

function Resolve-UniRipperPath {
    param(
        [string] $Value,
        [string] $BasePath
    )
    if ([string]::IsNullOrWhiteSpace($Value)) { return $null }
    $expanded = [Environment]::ExpandEnvironmentVariables($Value.Trim('"').Trim("'").Trim())
    if ([IO.Path]::IsPathRooted($expanded)) { return [IO.Path]::GetFullPath($expanded) }
    if ([string]::IsNullOrWhiteSpace($BasePath)) { $BasePath = Get-UniRipperAppRoot }
    return [IO.Path]::GetFullPath((Join-Path $BasePath $expanded))
}

function Resolve-UniRipperOutputPath {
    param(
        [Parameter(Mandatory = $true)] $Config,
        [Parameter(Mandatory = $true)][ValidateSet('video','audio','instrumental','stems','remux')][string] $Kind,
        [string] $Override
    )
    $value = if (-not [string]::IsNullOrWhiteSpace($Override)) { $Override } else { [string]$Config.outputs.$Kind }
    if ([string]::IsNullOrWhiteSpace($value) -and $Kind -eq 'remux') { return $null }
    return Resolve-UniRipperPath -Value $value -BasePath $env:USERPROFILE
}

function Resolve-UniRipperToolRoot {
    param($Config)

    $appRoot = Get-UniRipperAppRoot
    $configured = if ($Config -and $Config.tools) { [string]$Config.tools.root } else { 'tools' }
    return Resolve-UniRipperPath -Value $configured -BasePath $appRoot
}

function Resolve-UniRipperJsRuntimeSpec {
    param($Config)

    # yt-dlp accepts a comma-separated runtime list. Prefer the bundled Deno
    # runtime, then add runtimes available on PATH so the protocol handler does
    # not fail just because an optional runtime is absent.
    $runtimes = New-Object System.Collections.Generic.List[string]
    $deno = Resolve-UniRipperToolPath -Name 'deno\deno.exe' -Config $Config
    if (Test-Path -LiteralPath $deno -PathType Leaf) { $runtimes.Add('deno') }
    foreach ($name in @('deno', 'node', 'bun')) {
        if (Get-Command $name -CommandType Application -ErrorAction SilentlyContinue) {
            if (-not $runtimes.Contains($name)) { $runtimes.Add($name) }
        }
    }
    if ($runtimes.Count -eq 0) { return $null }
    return ($runtimes -join ',')
}

function Protect-UniRipperInputForRecord {
    param([string] $Value)
    if ([string]::IsNullOrWhiteSpace($Value)) { return $Value }
    $trimmed = $Value.Trim()
    if ($trimmed -match '^(?i)unirip://([^/]+)(?:/(.*))?$') {
        $mode = $Matches[1]
        $payload = $Matches[2]
        if ([string]::IsNullOrWhiteSpace($payload)) { return "unirip://$mode" }
        return "unirip://$mode/[redacted-input]"
    }
    if ($trimmed -notmatch '^(?i)https?://') { return $Value }
    try {
        $uri = [Uri]$trimmed
        $builder = New-Object UriBuilder $uri
        $builder.UserName = ''
        $builder.Password = ''
        $builder.Fragment = ''
        if (-not [string]::IsNullOrWhiteSpace($uri.Query)) {
            $keys = @($uri.Query.TrimStart('?').Split('&') | ForEach-Object {
                $pair = $_.Split('=', 2)
                if (-not [string]::IsNullOrWhiteSpace($pair[0])) { "$($pair[0])=[redacted]" }
            })
            $builder.Query = $keys -join '&'
        }
        return $builder.Uri.AbsoluteUri
    }
    catch { return '[redacted-url]' }
}

function Protect-UniRipperTextForRecord {
    param([string] $Value)
    if ([string]::IsNullOrWhiteSpace($Value)) { return $Value }
    $result = $Value
    $matches = [regex]::Matches($result, '(?i)https?://[^\s"''<>]+')
    for ($index = $matches.Count - 1; $index -ge 0; $index--) {
        $match = $matches[$index]
        $safe = Protect-UniRipperInputForRecord $match.Value
        $result = $result.Remove($match.Index, $match.Length).Insert($match.Index, $safe)
    }
    return $result
}

function Get-UniRipperFingerprintInput {
    param([string] $Value)
    if ([string]::IsNullOrWhiteSpace($Value)) { return '' }
    $trimmed = $Value.Trim().Trim('"').Trim("'")
    if ($trimmed -match '^(?i)https?://') {
        try {
            $uri = [Uri]$trimmed
            return ($uri.GetLeftPart([UriPartial]::Path)).TrimEnd('/').ToLowerInvariant()
        }
        catch { }
    }
    if (Test-Path -LiteralPath $trimmed -PathType Leaf) {
        return [IO.Path]::GetFullPath($trimmed).ToLowerInvariant()
    }
    return (($trimmed -replace '\s+', ' ').Trim()).ToLowerInvariant()
}

function Get-UniRipperTextFingerprint {
    param([Parameter(Mandatory = $true)][string] $Value)
    $sha = [Security.Cryptography.SHA256]::Create()
    try {
        $bytes = [Text.Encoding]::UTF8.GetBytes($Value)
        return ([BitConverter]::ToString($sha.ComputeHash($bytes))).Replace('-', '').ToLowerInvariant()
    }
    finally { $sha.Dispose() }
}

function Resolve-UniRipperToolPath {
    param(
        [Parameter(Mandatory = $true)][string] $Name,
        $Config
    )
    if (-not $Config) { $Config = Get-UniRipperConfig }
    $appRoot = Get-UniRipperAppRoot
    $configured = if ($Config -and $Config.tools) { [string]$Config.tools.root } else { 'tools' }
    # A copied app must not appear healthy because this machine has developer tools.
    # An external root remains available through the explicit tools.root setting.
    $root = Resolve-UniRipperPath -Value $configured -BasePath $appRoot
    return Join-Path $root $Name
}

function Test-UniRipperCapabilities {
    param($Config)
    if (-not $Config) { $Config = Get-UniRipperConfig }
    $checks = [ordered]@{
        'yt-dlp.exe' = Resolve-UniRipperToolPath -Name 'yt-dlp.exe' -Config $Config
        'ffmpeg.exe' = Resolve-UniRipperToolPath -Name 'ffmpeg.exe' -Config $Config
        'ffprobe.exe' = Resolve-UniRipperToolPath -Name 'ffprobe.exe' -Config $Config
        'Demucs Python' = Resolve-UniRipperToolPath -Name 'Demucs\python\python.exe' -Config $Config
    }
    $results = @()
    foreach ($name in $checks.Keys) {
        $path = $checks[$name]
        $results += [pscustomobject]@{ name = $name; path = $path; available = [bool](Test-Path -LiteralPath $path -PathType Leaf) }
    }
    return $results
}

function Invoke-UniRipperSuccessChime {
    try {
        $wavPath = Join-Path $env:WINDIR 'Media\Windows Background.wav'
        if (Test-Path -LiteralPath $wavPath) {
            $player = New-Object System.Media.SoundPlayer $wavPath
            $player.PlaySync()
        }
    }
    catch { }
}

function Write-UniRipperJsonAtomic {
    param(
        [Parameter(Mandatory = $true)] $Value,
        [Parameter(Mandatory = $true)][string] $Path,
        [int] $Depth = 12
    )
    $parent = Split-Path -Parent $Path
    if (-not (Test-Path -LiteralPath $parent)) { New-Item -ItemType Directory -Path $parent -Force | Out-Null }
    $temporary = "$Path.$([Guid]::NewGuid().ToString('N')).tmp"
    try {
        $json = $Value | ConvertTo-Json -Depth $Depth
        [IO.File]::WriteAllText($temporary, $json, (New-Object Text.UTF8Encoding($false)))
        Move-Item -LiteralPath $temporary -Destination $Path -Force
    }
    finally {
        if (Test-Path -LiteralPath $temporary) { Remove-Item -LiteralPath $temporary -Force -ErrorAction SilentlyContinue }
    }
}
