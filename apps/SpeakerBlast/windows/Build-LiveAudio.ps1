# Rebuild the Windows-timeline companion with installed .NET Framework C# 5.
# Build separately while routing is live; activate after a clean owned native Stop.
#requires -Version 5.1
param([string]$OutputPath=(Join-Path $PSScriptRoot 'SpeakerBlast.LiveAudio.v3.next.exe'))
$ErrorActionPreference='Stop'
if([Environment]::OSVersion.Platform -ne [PlatformID]::Win32NT){throw 'This build needs Windows .NET Framework 4.8.'}
$compiler=Join-Path ([Environment]::GetFolderPath('Windows')) 'Microsoft.NET/Framework64/v4.0.30319/csc.exe'
if(-not(Test-Path -LiteralPath $compiler -PathType Leaf)){throw 'The installed .NET Framework compiler is unavailable.'}
$framework=Split-Path $compiler -Parent
$references=@((Join-Path $framework 'mscorlib.dll'),(Join-Path $framework 'System.dll'),(Join-Path $framework 'System.Core.dll'),(Join-Path $env:WINDIR 'Microsoft.NET/assembly/GAC_MSIL/System.Web.Extensions/v4.0_4.0.0.0__31bf3856ad364e35/System.Web.Extensions.dll'))
foreach($reference in $references){if(-not(Test-Path -LiteralPath $reference)){throw "Missing Framework build reference: $reference"}}
$arguments=@('/nologo','/noconfig','/nostdlib+','/target:exe','/platform:x64','/langversion:5','/optimize+','/main:SpeakerBlast.LiveAudio',('/out:'+$OutputPath))
$arguments+=$references|ForEach-Object {'/reference:'+$_}
$arguments+=(Join-Path $PSScriptRoot 'LiveAudio.v3.cs')
$arguments+=(Join-Path $PSScriptRoot 'SyncMath.cs')
$arguments+=(Join-Path $PSScriptRoot 'WindowsPanel.cs')
$arguments+=(Join-Path $PSScriptRoot 'vendor/naudio-2.2.1/WdlResampler.cs')
& $compiler @arguments
if($LASTEXITCODE -ne 0){throw "Windows timing build failed ($LASTEXITCODE)."}
Get-FileHash -LiteralPath $OutputPath -Algorithm SHA256
