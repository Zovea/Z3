param(
    [Parameter(Mandatory = $true)][ValidateSet('Install','Uninstall','Status')][string] $Action,
    [string] $RegistryRootOverride,
    [string] $ShimDirectoryOverride,
    [switch] $SkipUserPath
)

$ErrorActionPreference = 'Stop'
$appRoot = Split-Path -Parent $PSScriptRoot
$manifestPath = Join-Path $PSScriptRoot 'integrations.json'
$manifest = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json
if ([int]$manifest.schemaVersion -ne 2) { throw "Unsupported integration manifest schemaVersion: $($manifest.schemaVersion)" }

$tokens = @{
    '{AppRoot}' = $appRoot
    '{Launcher}' = Join-Path $appRoot 'uniripper.cmd'
    '{PowerShell}' = Join-Path $env:WINDIR 'System32\WindowsPowerShell\v1.0\powershell.exe'
    '{WScript}' = Join-Path $env:WINDIR 'System32\wscript.exe'
}

function Expand-IntegrationValue([string] $Value) {
    $expanded = $Value
    foreach ($token in $tokens.Keys) { $expanded = $expanded.Replace($token, $tokens[$token]) }
    return [Environment]::ExpandEnvironmentVariables($expanded)
}

function Convert-IntegrationRegistryKey([string] $Key) {
    if ([string]::IsNullOrWhiteSpace($RegistryRootOverride)) { return $Key }
    if ($Key -like 'HKCU:\Software\Classes*') {
        $suffix = $Key.Substring('HKCU:\Software\Classes'.Length).TrimStart('\')
        return Join-Path (Join-Path $RegistryRootOverride 'HKCUClasses') $suffix
    }
    if ($Key -like 'HKLM:\Software\Classes*') {
        $suffix = $Key.Substring('HKLM:\Software\Classes'.Length).TrimStart('\')
        return Join-Path (Join-Path $RegistryRootOverride 'HKLMClasses') $suffix
    }
    throw "Registry override cannot map key: $Key"
}

function New-IntegrationEntry([string] $Key, $Values) {
    return [pscustomobject]@{ Key = $Key; Values = $Values }
}

function Get-DesiredIntegrationEntries {
    $entries = New-Object System.Collections.Generic.List[object]
    $protocolRoot = "HKCU:\Software\Classes\$($manifest.protocol.scheme)"
    $entries.Add((New-IntegrationEntry $protocolRoot ([ordered]@{ '(default)' = [string]$manifest.protocol.description; 'URL Protocol' = '' })))
    $entries.Add((New-IntegrationEntry "$protocolRoot\DefaultIcon" ([ordered]@{ '(default)' = [string]$manifest.protocol.icon })))
    $entries.Add((New-IntegrationEntry "$protocolRoot\shell\open\command" ([ordered]@{ '(default)' = [string]$manifest.protocol.command })))

    foreach ($group in $manifest.fileAssociations) {
        foreach ($extension in $group.extensions) {
            $parent = "HKCU:\Software\Classes\SystemFileAssociations\$extension\shell\$($group.parent.key)"
            $entries.Add((New-IntegrationEntry $parent ([ordered]@{
                'MUIVerb' = [string]$group.parent.label
                'Icon' = [string]$group.parent.icon
                'SubCommands' = ''
            })))
            foreach ($verb in $group.verbs) {
                $verbKey = "$parent\shell\$($verb.key)"
                $entries.Add((New-IntegrationEntry $verbKey ([ordered]@{ '(default)' = [string]$verb.label; 'Icon' = [string]$verb.icon })))
                $entries.Add((New-IntegrationEntry "$verbKey\command" ([ordered]@{ '(default)' = [string]$verb.command })))
            }
        }
    }
    return [object[]]$entries.ToArray()
}

function Get-AllAssociationExtensions {
    return [string[]]@($manifest.fileAssociations | ForEach-Object { $_.extensions } | Select-Object -Unique)
}

function Get-ManagedIntegrationRootKeys {
    $keys = New-Object System.Collections.Generic.List[string]
    $keys.Add("HKCU:\Software\Classes\$($manifest.protocol.scheme)")
    foreach ($extension in Get-AllAssociationExtensions) {
        $keys.Add("HKCU:\Software\Classes\SystemFileAssociations\$extension\shell\UniRipper")
    }
    return [string[]]$keys.ToArray()
}

function Get-RegistryValue([string] $Key, [string] $Name) {
    $mapped = Convert-IntegrationRegistryKey $Key
    if (-not (Test-Path -LiteralPath $mapped)) { return $null }
    if ($Name -eq '(default)') { return (Get-Item -LiteralPath $mapped).GetValue('') }
    return (Get-ItemProperty -LiteralPath $mapped -Name $Name -ErrorAction SilentlyContinue).$Name
}

function Remove-IntegrationRegistryTree([string] $Key) {
    $mapped = Convert-IntegrationRegistryKey $Key
    if (Test-Path -LiteralPath $mapped) { Remove-Item -LiteralPath $mapped -Recurse -Force }
}

function Backup-ExistingIntegrationKeys([string[]] $Keys) {
    if (-not [string]::IsNullOrWhiteSpace($RegistryRootOverride)) { return $null }
    $existing = @($Keys | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -Unique)
    if ($existing.Count -eq 0) { return $null }
    $backupRoot = Join-Path ([Environment]::GetFolderPath([Environment+SpecialFolder]::LocalApplicationData)) ('UniRipper\state\integration-backups\' + [DateTime]::Now.ToString('yyyyMMdd-HHmmss'))
    New-Item -ItemType Directory -Path $backupRoot -Force | Out-Null
    $index = 0
    foreach ($key in $existing) {
        $index++
        $native = $key.Replace('HKCU:\', 'HKCU\').Replace('HKLM:\', 'HKLM\')
        $file = Join-Path $backupRoot ("integration-$index.reg")
        & reg.exe export $native $file /y 2>$null | Out-Null
    }
    return $backupRoot
}

function Get-ShimDirectory {
    if (-not [string]::IsNullOrWhiteSpace($ShimDirectoryOverride)) { return [IO.Path]::GetFullPath($ShimDirectoryOverride) }
    return [IO.Path]::GetFullPath((Expand-IntegrationValue ([string]$manifest.pathShim.directory)))
}

function Install-PathShim {
    $directory = Get-ShimDirectory
    if (-not (Test-Path -LiteralPath $directory)) { New-Item -ItemType Directory -Path $directory -Force | Out-Null }
    foreach ($file in $manifest.pathShim.files) {
        $path = Join-Path $directory ([string]$file.name)
        $content = Expand-IntegrationValue ([string]$file.content)
        [IO.File]::WriteAllText($path, $content, (New-Object Text.UTF8Encoding($false)))
    }
    if ([bool]$manifest.pathShim.addToUserPath -and -not $SkipUserPath) {
        $userPath = [Environment]::GetEnvironmentVariable('Path', 'User')
        $parts = @($userPath -split ';' | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
        if (-not ($parts | Where-Object { $_.TrimEnd('\') -ieq $directory.TrimEnd('\') })) {
            [Environment]::SetEnvironmentVariable('Path', ($directory + ';' + $userPath), 'User')
        }
    }
}

function Uninstall-PathShim {
    $directory = Get-ShimDirectory
    foreach ($file in $manifest.pathShim.files) {
        $path = Join-Path $directory ([string]$file.name)
        if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { continue }
        $expected = Expand-IntegrationValue ([string]$file.content)
        if ([IO.File]::ReadAllText($path) -ceq $expected) { Remove-Item -LiteralPath $path -Force }
    }
    if ([bool]$manifest.pathShim.addToUserPath -and -not $SkipUserPath) {
        $userPath = [Environment]::GetEnvironmentVariable('Path', 'User')
        $parts = @($userPath -split ';' | Where-Object { -not [string]::IsNullOrWhiteSpace($_) -and $_.TrimEnd('\') -ine $directory.TrimEnd('\') })
        [Environment]::SetEnvironmentVariable('Path', ($parts -join ';'), 'User')
    }
}

function Get-IntegrationDifferences {
    $differences = New-Object System.Collections.Generic.List[string]
    foreach ($entry in Get-DesiredIntegrationEntries) {
        $mapped = Convert-IntegrationRegistryKey $entry.Key
        if (-not (Test-Path -LiteralPath $mapped)) { $differences.Add("MISSING $($entry.Key)"); continue }
        foreach ($property in $entry.Values.GetEnumerator()) {
            $expected = Expand-IntegrationValue ([string]$property.Value)
            $actual = Get-RegistryValue $entry.Key ([string]$property.Key)
            if ([string]$actual -cne $expected) { $differences.Add("MISMATCH $($entry.Key) [$($property.Key)]") }
        }
    }
    $shimDirectory = Get-ShimDirectory
    foreach ($file in $manifest.pathShim.files) {
        $path = Join-Path $shimDirectory ([string]$file.name)
        $expected = Expand-IntegrationValue ([string]$file.content)
        if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { $differences.Add("MISSING_SHIM $path") }
        elseif ([IO.File]::ReadAllText($path) -cne $expected) { $differences.Add("MISMATCH_SHIM $path") }
    }
    if ([bool]$manifest.pathShim.addToUserPath -and -not $SkipUserPath) {
        $userPath = [Environment]::GetEnvironmentVariable('Path', 'User')
        if (-not (($userPath -split ';') | Where-Object { $_.TrimEnd('\') -ieq $shimDirectory.TrimEnd('\') })) { $differences.Add("MISSING_USER_PATH $shimDirectory") }
    }
    return [string[]]$differences.ToArray()
}

$desiredEntries = @(Get-DesiredIntegrationEntries)

function Update-ShellAssociations {
    # Overrides are isolated installer destinations, not the real Windows Shell.
    if (-not [string]::IsNullOrWhiteSpace($RegistryRootOverride)) { return }
    if (-not ('UniRipper.ShellAssociations' -as [type])) {
        Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
namespace UniRipper {
    public static class ShellAssociations {
        [DllImport("shell32.dll")]
        public static extern void SHChangeNotify(int eventId, uint flags, IntPtr item1, IntPtr item2);
    }
}
'@
    }
    # SHCNE_ASSOCCHANGED, SHCNF_IDLIST; Microsoft requires null item pointers.
    [UniRipper.ShellAssociations]::SHChangeNotify(0x08000000, 0, [IntPtr]::Zero, [IntPtr]::Zero)
}

if ($Action -eq 'Install') {
    $managedRoots = @(Get-ManagedIntegrationRootKeys)
    $backupRoot = Backup-ExistingIntegrationKeys $managedRoots
    foreach ($key in $managedRoots) { Remove-IntegrationRegistryTree $key }
    foreach ($entry in $desiredEntries) {
        $mapped = Convert-IntegrationRegistryKey $entry.Key
        if (-not (Test-Path -LiteralPath $mapped)) { New-Item -Path $mapped -Force | Out-Null }
        foreach ($property in $entry.Values.GetEnumerator()) {
            $value = Expand-IntegrationValue ([string]$property.Value)
            if ($property.Key -eq '(default)') { Set-Item -LiteralPath $mapped -Value $value }
            else { New-ItemProperty -LiteralPath $mapped -Name $property.Key -Value $value -PropertyType String -Force | Out-Null }
        }
    }
    Install-PathShim
    Update-ShellAssociations
    Write-Host "UniRipper integrations installed: $($desiredEntries.Count) registry entries across $(@(Get-AllAssociationExtensions).Count) extensions."
    if ($backupRoot) { Write-Host "Previous integration backup: $backupRoot" }
    exit 0
}

if ($Action -eq 'Uninstall') {
    foreach ($key in Get-ManagedIntegrationRootKeys) { Remove-IntegrationRegistryTree $key }
    Uninstall-PathShim
    Update-ShellAssociations
    Write-Host 'UniRipper manifest-owned integrations removed.'
    exit 0
}

$differences = @(Get-IntegrationDifferences)
if ($differences.Count -gt 0) {
    $differences | ForEach-Object { Write-Host $_ -ForegroundColor Yellow }
    exit 1
}
Write-Host "UniRipper integrations match the manifest: $($desiredEntries.Count) registry entries, $(@(Get-AllAssociationExtensions).Count) extensions, PATH shim owned."
exit 0
