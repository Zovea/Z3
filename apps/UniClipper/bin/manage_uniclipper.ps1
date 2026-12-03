# UniClipper PowerShell Manager
[CmdletBinding()]
param (
    [Parameter(Position=0)]
    [string]$Action
)

$ErrorActionPreference = "Stop"

$ScriptDir = $PSScriptRoot
$ProjectRoot = [System.IO.Path]::GetFullPath((Join-Path $ScriptDir ".."))
$ConfigFile = Join-Path $ProjectRoot "uniclipper.config.json"

if (-not (Test-Path $ConfigFile)) {
    Write-Error "Configuration file missing at $ConfigFile"
    exit 1
}

$Config = Get-Content -Raw -Path $ConfigFile | ConvertFrom-Json
$Protocol = $Config.protocol
$ProtocolName = $Config.protocolName
$VerbKey = $Config.verbKey
$VerbLabel = $Config.verbLabel
$VideoVerbLabel = if ($Config.videoVerbLabel) { $Config.videoVerbLabel } else { $VerbLabel }
$AudioVerbLabel = if ($Config.audioVerbLabel) { $Config.audioVerbLabel } else { $VerbLabel }
$VideoExtensions = if ($Config.videoExtensions) { @($Config.videoExtensions) } else { @() }
$AudioExtensions = if ($Config.audioExtensions) { @($Config.audioExtensions) } else { @() }
$MediaExtensions = @($Config.mediaExtensions)

$env:Path = [Environment]::GetEnvironmentVariable('Path','Machine') + ';' + [Environment]::GetEnvironmentVariable('Path','User')
$ElectronCandidates = @(
    (Get-Command electron.exe -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Source),
    (Join-Path $ProjectRoot 'node_modules\electron\dist\electron.exe')
)
$ElectronExe = $ElectronCandidates | Where-Object {
    $runtimeRoot = Split-Path -Parent $_
    (Test-Path -LiteralPath $_) -and (Test-Path -LiteralPath (Join-Path $runtimeRoot 'icudtl.dat')) -and
        (Test-Path -LiteralPath (Join-Path $runtimeRoot 'resources\default_app.asar'))
} | Select-Object -First 1
if (-not $ElectronExe) { $ElectronExe = $ElectronCandidates[0] }
$MainJs = Join-Path $ProjectRoot "main.js"
$BuiltIndex = Join-Path $ProjectRoot "dist\index.html"
$DirectCommand = "`"$ElectronExe`" `"$MainJs`" `"%1`""
$IconPath = "`"$(Join-Path $ProjectRoot 'public\uniclipper.ico')`",0"

function Get-VerbLabelForExtension {
    param([string]$ext)
    if ($AudioExtensions -contains $ext) {
        return $AudioVerbLabel
    }
    if ($VideoExtensions -contains $ext) {
        return $VideoVerbLabel
    }
    return $VerbLabel
}

function Get-RegValue {
    param([string]$KeyPath, [string]$ValueName = "")
    if (-not (Test-Path $KeyPath)) { return $null }
    try {
        $item = Get-Item -Path $KeyPath -ErrorAction SilentlyContinue
        if ($null -eq $item) { return $null }
        if ([string]::IsNullOrEmpty($ValueName) -or $ValueName -eq "(default)") {
            return $item.GetValue("")
        } else {
            return $item.GetValue($ValueName)
        }
    } catch {
        return $null
    }
}

function Set-RegValue {
    param([string]$KeyPath, [string]$ValueName = "", [string]$ValueData = "", [string]$PropertyType = "String")
    if (-not (Test-Path $KeyPath)) {
        New-Item -Path $KeyPath -Force | Out-Null
    }
    if ([string]::IsNullOrEmpty($ValueName) -or $ValueName -eq "(default)") {
        Set-ItemProperty -Path $KeyPath -Name "(default)" -Value $ValueData | Out-Null
    } else {
        Set-ItemProperty -Path $KeyPath -Name $ValueName -Value $ValueData -Type $PropertyType | Out-Null
    }
}

function Show-Status {
    Write-Host ""
    Write-Host "UniClipper Manager Status Check" -ForegroundColor Cyan
    Write-Host "-------------------------------" -ForegroundColor Cyan
    Write-Host "Project Root: $ProjectRoot"
    Write-Host "Expected Command: $DirectCommand"
    Write-Host "Expected Icon: $IconPath"
    Write-Host ""

    $driftDetected = $false
    $missingTargets = $false

    # Target checks
    if (Test-Path $ElectronExe) {
        Write-Host " [OK] electron.exe present at $ElectronExe" -ForegroundColor Green
    } else {
        Write-Host " [MISSING] electron.exe not found at $ElectronExe" -ForegroundColor Red
        $missingTargets = $true
    }

    if (Test-Path $BuiltIndex) {
        Write-Host " [OK] dist/index.html present at $BuiltIndex" -ForegroundColor Green
    } else {
        Write-Host " [MISSING] dist/index.html not found at $BuiltIndex" -ForegroundColor Red
        $missingTargets = $true
    }

    # Protocol check
    Write-Host ""
    Write-Host "Protocol check ($Protocol`://):" -ForegroundColor Yellow
    $protoKey = "HKCU:\SOFTWARE\Classes\$Protocol"
    $protoCmdKey = "$protoKey\shell\open\command"
    $protoIconKey = "$protoKey\DefaultIcon"

    $actualProtoLabel = Get-RegValue -KeyPath $protoKey
    $actualFriendlyName = Get-RegValue -KeyPath $protoKey -ValueName "FriendlyTypeName"
    $actualUrlProtocol = Get-RegValue -KeyPath $protoKey -ValueName "URL Protocol"
    $actualAppName = Get-RegValue -KeyPath "$protoKey\Application" -ValueName "ApplicationName"
    $actualProtoCmd = Get-RegValue -KeyPath $protoCmdKey
    $actualProtoIcon = Get-RegValue -KeyPath $protoIconKey

    if ($null -eq $actualProtoLabel) {
        Write-Host " [MISSING] Protocol label is not registered" -ForegroundColor Red
        $driftDetected = $true
    } elseif ($actualProtoLabel -ne $ProtocolName) {
        Write-Host " [DRIFT] Protocol label mismatch!" -ForegroundColor Red
        Write-Host "   Actual:   $actualProtoLabel" -ForegroundColor Red
        Write-Host "   Expected: $ProtocolName" -ForegroundColor Yellow
        $driftDetected = $true
    } else {
        Write-Host " [OK] Protocol label matches" -ForegroundColor Green
    }

    if ($null -eq $actualFriendlyName) {
        Write-Host " [MISSING] Protocol FriendlyTypeName is not registered" -ForegroundColor Red
        $driftDetected = $true
    } elseif ($actualFriendlyName -ne "UniClipper") {
        Write-Host " [DRIFT] Protocol FriendlyTypeName mismatch!" -ForegroundColor Red
        Write-Host "   Actual:   $actualFriendlyName" -ForegroundColor Red
        Write-Host "   Expected: UniClipper" -ForegroundColor Yellow
        $driftDetected = $true
    } else {
        Write-Host " [OK] Protocol FriendlyTypeName matches UniClipper" -ForegroundColor Green
    }

    if ($null -eq $actualAppName) {
        Write-Host " [MISSING] Protocol ApplicationName is not registered" -ForegroundColor Red
        $driftDetected = $true
    } elseif ($actualAppName -ne "UniClipper") {
        Write-Host " [DRIFT] Protocol ApplicationName mismatch!" -ForegroundColor Red
        Write-Host "   Actual:   $actualAppName" -ForegroundColor Red
        Write-Host "   Expected: UniClipper" -ForegroundColor Yellow
        $driftDetected = $true
    } else {
        Write-Host " [OK] Protocol ApplicationName matches UniClipper" -ForegroundColor Green
    }

    if ($null -eq $actualUrlProtocol) {
        Write-Host " [MISSING] URL Protocol marker is not registered" -ForegroundColor Red
        $driftDetected = $true
    } elseif ($actualUrlProtocol -ne "") {
        Write-Host " [DRIFT] URL Protocol marker must be empty" -ForegroundColor Red
        Write-Host "   Actual:   '$actualUrlProtocol'" -ForegroundColor Red
        $driftDetected = $true
    } else {
        Write-Host " [OK] URL Protocol marker present" -ForegroundColor Green
    }

    if ($null -eq $actualProtoCmd) {
        Write-Host " [MISSING] Protocol command key is not registered" -ForegroundColor Red
        $driftDetected = $true
    } elseif ($actualProtoCmd -ne $DirectCommand) {
        Write-Host " [DRIFT] Protocol command mismatch!" -ForegroundColor Red
        Write-Host "   Actual:   $actualProtoCmd" -ForegroundColor Red
        Write-Host "   Expected: $DirectCommand" -ForegroundColor Yellow
        $driftDetected = $true
    } else {
        Write-Host " [OK] Protocol command matches exact direct-Electron invocation" -ForegroundColor Green
    }

    if ($null -eq $actualProtoIcon) {
        Write-Host " [MISSING] Protocol icon key is not registered" -ForegroundColor Red
        $driftDetected = $true
    } elseif ($actualProtoIcon -ne $IconPath) {
        Write-Host " [DRIFT] Protocol icon mismatch!" -ForegroundColor Red
        Write-Host "   Actual:   $actualProtoIcon" -ForegroundColor Red
        Write-Host "   Expected: $IconPath" -ForegroundColor Yellow
        $driftDetected = $true
    } else {
        Write-Host " [OK] Protocol icon matches direct Electron icon" -ForegroundColor Green
    }

    # Extension context menu checks
    Write-Host ""
    Write-Host "Configured Media Extensions context menu checks ($VerbKey):" -ForegroundColor Yellow
    foreach ($ext in $MediaExtensions) {
        $extKey = "HKCU:\SOFTWARE\Classes\SystemFileAssociations\$ext\shell\$VerbKey"
        $extCmdKey = "$extKey\command"
        $expectedLabel = Get-VerbLabelForExtension $ext

        $actualLabel = Get-RegValue -KeyPath $extKey
        $actualIcon = Get-RegValue -KeyPath $extKey -ValueName "Icon"
        $actualCmd = Get-RegValue -KeyPath $extCmdKey

        if ($null -eq $actualCmd) {
            Write-Host " [MISSING] Context menu missing for $ext" -ForegroundColor Red
            $driftDetected = $true
        } elseif ($actualCmd -ne $DirectCommand) {
            Write-Host " [DRIFT] Command mismatch for $ext!" -ForegroundColor Red
            Write-Host "   Actual:   $actualCmd" -ForegroundColor Red
            Write-Host "   Expected: $DirectCommand" -ForegroundColor Yellow
            if ($actualCmd -like "*uniclipper-launch.cmd*") {
                Write-Host "   Evidence: Key points to legacy launcher (uniclipper-launch.cmd)" -ForegroundColor Red
            }
            $driftDetected = $true
        } else {
            Write-Host " [OK] $ext -> Direct Electron command matches" -ForegroundColor Green
        }

        if ($null -eq $actualLabel) {
            Write-Host " [MISSING] Label missing for $ext (Expected: '$expectedLabel')" -ForegroundColor Red
            $driftDetected = $true
        } elseif ($actualLabel -ne $expectedLabel) {
            Write-Host " [DRIFT] Label mismatch for $ext (Actual: '$actualLabel', Expected: '$expectedLabel')" -ForegroundColor Red
            $driftDetected = $true
        } else {
            Write-Host " [OK] Label matches for $ext" -ForegroundColor Green
        }

        if ($null -eq $actualIcon) {
            Write-Host " [MISSING] Icon missing for $ext (Expected: '$IconPath')" -ForegroundColor Red
            $driftDetected = $true
        } elseif ($actualIcon -ne $IconPath) {
            Write-Host " [DRIFT] Icon mismatch for $ext (Actual: $actualIcon)" -ForegroundColor Red
            $driftDetected = $true
        } else {
            Write-Host " [OK] Icon matches for $ext" -ForegroundColor Green
        }
    }

    # Orphan checks
    Write-Host ""
    Write-Host "Checking for orphan or non-configured shell\$VerbKey registry keys..." -ForegroundColor Yellow
    $sysFileAssocPath = "HKCU:\SOFTWARE\Classes\SystemFileAssociations"
    if (Test-Path $sysFileAssocPath) {
        $subKeys = Get-ChildItem -Path $sysFileAssocPath -ErrorAction SilentlyContinue
        foreach ($subKey in $subKeys) {
            $extName = $subKey.PSChildName
            $verbCheckKey = Join-Path $subKey.PSPath "shell\$VerbKey"
            if (Test-Path $verbCheckKey) {
                if ($MediaExtensions -notcontains $extName) {
                    Write-Host " [ORPHAN] Found UniClipper key on unconfigured extension: $extName" -ForegroundColor Red
                    $driftDetected = $true
                }
            }
        }
    }

    Write-Host ""
    if ($driftDetected -or $missingTargets) {
        Write-Host "[STATUS RESULT] Registry drift, missing targets, or legacy bindings detected." -ForegroundColor Red
        return 1
    } else {
        Write-Host "[STATUS RESULT] All direct Electron registrations and targets are fully verified." -ForegroundColor Green
        return 0
    }
}

function Show-DryRun {
    Write-Host ""
    Write-Host "UniClipper Manager Dry Run (No Registry Writes)" -ForegroundColor Cyan
    Write-Host "------------------------------------------------" -ForegroundColor Cyan
    Write-Host "Project Root:      $ProjectRoot"
    Write-Host "Config File:       $ConfigFile"
    Write-Host "Direct Command:    $DirectCommand"
    Write-Host "Icon Path:         $IconPath"
    Write-Host "Electron Exe:      $ElectronExe (Exists: $(Test-Path $ElectronExe))"
    Write-Host "Built Index:       $BuiltIndex (Exists: $(Test-Path $BuiltIndex))"
    Write-Host ""

    Write-Host "Would register protocol ($Protocol`://):" -ForegroundColor Yellow
    Write-Host "  Key: HKCU:\SOFTWARE\Classes\$Protocol"
    Write-Host "    (default) = '$ProtocolName'"
    Write-Host "    URL Protocol = ''"
    Write-Host "  Key: HKCU:\SOFTWARE\Classes\$Protocol\DefaultIcon"
    Write-Host "    (default) = '$IconPath'"
    Write-Host "  Key: HKCU:\SOFTWARE\Classes\$Protocol\shell\open\command"
    Write-Host "    (default) = '$DirectCommand'"

    Write-Host ""
    Write-Host "Would register context menus ($VerbKey) for extensions:" -ForegroundColor Yellow
    foreach ($ext in $MediaExtensions) {
        $label = Get-VerbLabelForExtension $ext
        Write-Host "  Key: HKCU:\SOFTWARE\Classes\SystemFileAssociations\$ext\shell\$VerbKey"
        Write-Host "    (default) = '$label'"
        Write-Host "    Icon      = '$IconPath'"
        Write-Host "  Subkey command: (default) = '$DirectCommand'"
    }

    Write-Host ""
    Write-Host "[DRY RUN COMPLETE] Zero registry writes executed." -ForegroundColor Green
    return 0
}

function Install-UniClipper {
    Write-Host ""
    Write-Host "Installing UniClipper Direct Electron Registration..." -ForegroundColor Cyan

    if (-not (Test-Path $ElectronExe)) {
        Write-Error "Electron executable not found at $ElectronExe. Build or install node_modules first."
        exit 1
    }

    # Protocol
    $protoKey = "HKCU:\SOFTWARE\Classes\$Protocol"
    Set-RegValue -KeyPath $protoKey -ValueName "(default)" -ValueData $ProtocolName
    Set-RegValue -KeyPath $protoKey -ValueName "FriendlyTypeName" -ValueData "UniClipper"
    Set-RegValue -KeyPath $protoKey -ValueName "URL Protocol" -ValueData ""
    Set-RegValue -KeyPath "$protoKey\Application" -ValueName "ApplicationName" -ValueData "UniClipper"
    Set-RegValue -KeyPath "$protoKey\Application" -ValueName "ApplicationDescription" -ValueData "UniClipper Video and Audio Clipper"
    Set-RegValue -KeyPath "$protoKey\DefaultIcon" -ValueName "(default)" -ValueData $IconPath
    Set-RegValue -KeyPath "$protoKey\shell\open\command" -ValueName "(default)" -ValueData $DirectCommand
    Set-RegValue -KeyPath "HKCU:\SOFTWARE\RegisteredApplications" -ValueName "UniClipper" -ValueData "SOFTWARE\Classes\$Protocol\Application"
    Write-Host "  [OK] Registered protocol $Protocol`://" -ForegroundColor Green

    # Context menus
    foreach ($ext in $MediaExtensions) {
        $extKey = "HKCU:\SOFTWARE\Classes\SystemFileAssociations\$ext\shell\$VerbKey"
        $label = Get-VerbLabelForExtension $ext
        Set-RegValue -KeyPath $extKey -ValueName "(default)" -ValueData $label
        Set-RegValue -KeyPath $extKey -ValueName "Icon" -ValueData $IconPath
        Set-RegValue -KeyPath "$extKey\command" -ValueName "(default)" -ValueData $DirectCommand
        Write-Host "  [OK] Registered context menu for $ext ($label)" -ForegroundColor Green
    }

    Write-Host ""
    Write-Host "[SUCCESS] UniClipper direct Electron registration complete!" -ForegroundColor Green
    return 0
}

function Uninstall-UniClipper {
    Write-Host ""
    Write-Host "Uninstalling UniClipper Registration..." -ForegroundColor Cyan

    $protoKey = "HKCU:\SOFTWARE\Classes\$Protocol"
    if (Test-Path $protoKey) {
        Remove-Item -Path $protoKey -Recurse -Force -ErrorAction SilentlyContinue
        Write-Host "  [OK] Removed protocol key $protoKey" -ForegroundColor Green
    }
    Remove-ItemProperty -Path "HKCU:\SOFTWARE\RegisteredApplications" -Name "UniClipper" -ErrorAction SilentlyContinue

    foreach ($ext in $MediaExtensions) {
        $extKey = "HKCU:\SOFTWARE\Classes\SystemFileAssociations\$ext\shell\$VerbKey"
        if (Test-Path $extKey) {
            Remove-Item -Path $extKey -Recurse -Force -ErrorAction SilentlyContinue
            Write-Host "  [OK] Removed context menu key for $ext" -ForegroundColor Green
        }
    }

    $sysFileAssocPath = "HKCU:\SOFTWARE\Classes\SystemFileAssociations"
    if (Test-Path $sysFileAssocPath) {
        $subKeys = Get-ChildItem -Path $sysFileAssocPath -ErrorAction SilentlyContinue
        foreach ($subKey in $subKeys) {
            $orphanVerbKey = Join-Path $subKey.PSPath "shell\$VerbKey"
            if (Test-Path $orphanVerbKey) {
                Remove-Item -Path $orphanVerbKey -Recurse -Force -ErrorAction SilentlyContinue
                Write-Host "  [OK] Removed orphan context menu key for $($subKey.PSChildName)" -ForegroundColor Green
            }
        }
    }

    Write-Host ""
    Write-Host "[SUCCESS] UniClipper uninstalled." -ForegroundColor Green
    return 0
}

function Deploy-LocalApplication {
    $destination = Join-Path $env:LOCALAPPDATA 'Programs\UniClipper\app'
    $manifest = Get-Content -LiteralPath (Join-Path $ProjectRoot 'package.json') -Raw | ConvertFrom-Json
    New-Item -ItemType Directory -Path $destination -Force | Out-Null
    foreach ($file in $manifest.build.files) {
        if ($file -like '*`**') { continue }
        Copy-Item -LiteralPath (Join-Path $ProjectRoot $file) -Destination (Join-Path $destination $file) -Force
    }
    Copy-Item -LiteralPath (Join-Path $ProjectRoot 'dist') -Destination $destination -Recurse -Force
    $destinationBin = Join-Path $destination 'bin'
    New-Item -ItemType Directory -Path $destinationBin -Force | Out-Null
    foreach ($file in @('yt-dlp.exe','ffmpeg.exe','ffprobe.exe','manage_uniclipper.ps1')) {
        Copy-Item -LiteralPath (Join-Path $ScriptDir $file) -Destination (Join-Path $destinationBin $file) -Force
    }
    Write-Host "Local application: $destination"
    & powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $destinationBin 'manage_uniclipper.ps1') install | Out-Host
    return $LASTEXITCODE
}

# Main Action dispatch
switch ($Action.ToLower()) {
    "deploy-local" {
        $res = Deploy-LocalApplication
        exit $res
    }
    "status" {
        $res = Show-Status
        exit $res
    }
    "dry-run" {
        $res = Show-DryRun
        exit $res
    }
    "dryrun" {
        $res = Show-DryRun
        exit $res
    }
    "install" {
        $res = Install-UniClipper
        exit $res
    }
    "uninstall" {
        $res = Uninstall-UniClipper
        exit $res
    }
    "" {
        # Interactive Menu
        Write-Host "UniClipper PowerShell Manager" -ForegroundColor Cyan
        Write-Host "-----------------------------" -ForegroundColor Cyan
        Write-Host "1. Install Direct Electron Registration"
        Write-Host "2. Uninstall UniClipper"
        Write-Host "3. Status Check"
        Write-Host "4. Dry Run"
        Write-Host "5. Exit"
        Write-Host ""
        $choice = Read-Host "Select option (1-5)"
        switch ($choice) {
            "1" { $res = Install-UniClipper; exit $res }
            "2" { $res = Uninstall-UniClipper; exit $res }
            "3" { $res = Show-Status; exit $res }
            "4" { $res = Show-DryRun; exit $res }
            "5" { exit 0 }
            default { Write-Host "Invalid option"; exit 1 }
        }
    }
    default {
        Write-Host "Unknown action: $Action" -ForegroundColor Red
        Write-Host "Supported actions: install, uninstall, status, dry-run, deploy-local"
        exit 1
    }
}
