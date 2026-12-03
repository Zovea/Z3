# Optional source rebuild. The distributed Windows adapter is already compiled.
#requires -Version 5.1
param([string]$OutputPath=(Join-Path $PSScriptRoot 'SpeakerBlast.WindowsAudio.exe'))
$ErrorActionPreference = 'Stop'
if ([Environment]::OSVersion.Platform -ne [PlatformID]::Win32NT) { throw 'This build command needs Windows .NET Framework 4.8.' }
$compiler = Join-Path $env:WINDIR 'Microsoft.NET/Framework64/v4.0.30319/csc.exe'
if (-not (Test-Path -LiteralPath $compiler -PathType Leaf)) { throw '.NET Framework 4.8 compiler is unavailable.' }
$framework=Split-Path $compiler -Parent
# Compiler references must come from its target Framework, even in PowerShell7.
$gac=Join-Path $env:WINDIR 'Microsoft.NET/assembly/GAC_MSIL'
$references = @((Join-Path $framework 'mscorlib.dll'),(Join-Path $framework 'System.dll'),(Join-Path $framework 'System.Core.dll'),(Join-Path $gac 'System.Speech/v4.0_4.0.0.0__31bf3856ad364e35/System.Speech.dll'),(Join-Path $gac 'System.Web.Extensions/v4.0_4.0.0.0__31bf3856ad364e35/System.Web.Extensions.dll'))
foreach($reference in $references){if(-not(Test-Path -LiteralPath $reference)){throw "Missing Framework build reference: $reference"}}
$arguments = @('/nologo','/noconfig','/nostdlib+','/target:exe','/platform:x64','/langversion:5','/optimize+',('/out:' + $OutputPath))
$arguments += $references | ForEach-Object { '/reference:' + $_ }
$arguments += Join-Path $PSScriptRoot 'WindowsAudio.cs'
& $compiler @arguments
if ($LASTEXITCODE -ne 0) { throw "C# build failed ($LASTEXITCODE)." }
Get-FileHash -Algorithm SHA256 -LiteralPath $OutputPath
