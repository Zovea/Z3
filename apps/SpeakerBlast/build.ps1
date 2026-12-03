param([Parameter(Mandatory)][string]$Destination,[string]$Sdk='dotnet',[string]$RuntimeRoot=(Join-Path $env:ProgramFiles 'dotnet'))
$ErrorActionPreference='Stop'
$target=[IO.Path]::GetFullPath($Destination)
$desktop=Join-Path $target 'desktop/build'
$native=Join-Path $target 'windows'
foreach ($folder in $desktop,$native,(Join-Path $target 'assets')) { New-Item -ItemType Directory -Force -Path $folder | Out-Null }
& $Sdk publish (Join-Path $PSScriptRoot 'desktop/SpeakerBlast.Desktop.csproj') -c Release --self-contained false -p:UseAppHost=false -p:DebugType=None -o $desktop
if($LASTEXITCODE -ne 0){throw 'Desktop build failed'}
& (Join-Path $PSScriptRoot 'windows/Build-LiveAudio.ps1') -OutputPath (Join-Path $native 'SpeakerBlast.LiveAudio.v3.4.exe')
& (Join-Path $PSScriptRoot 'windows/Build-WindowsAudio.ps1') -OutputPath (Join-Path $native 'SpeakerBlast.WindowsAudio.exe')
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'assets/speakerblast.ico') -Destination (Join-Path $target 'assets')
$runtime=Join-Path $target 'runtime'
New-Item -ItemType Directory -Force -Path $runtime | Out-Null
foreach ($file in 'dotnet.exe','LICENSE.txt','ThirdPartyNotices.txt'){Copy-Item -LiteralPath (Join-Path $RuntimeRoot $file) -Destination $runtime}
foreach($component in 'host/fxr','shared/Microsoft.NETCore.App','shared/Microsoft.WindowsDesktop.App'){
 $parent=Join-Path $RuntimeRoot $component
 $version=Get-ChildItem -LiteralPath $parent -Directory | Where-Object { $_.Name -match '^10\.0\.\d+$' } | Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1
 if(-not $version){throw "Missing .NET Desktop 10 component $component"}
 $dest=Join-Path $runtime $component
 New-Item -ItemType Directory -Force -Path $dest | Out-Null
 Copy-Item -LiteralPath $version.FullName -Destination $dest -Recurse
}
foreach ($license in 'naudio-2.2.1/NAudio-license.txt','eartrumpet/LICENSE'){
 $dest=Join-Path $native ("licenses/"+$license)
 New-Item -ItemType Directory -Force -Path ([IO.Path]::GetDirectoryName($dest)) | Out-Null
 Copy-Item -LiteralPath (Join-Path $PSScriptRoot ("windows/vendor/"+$license)) -Destination $dest
}
