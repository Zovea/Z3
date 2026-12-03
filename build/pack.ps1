param([Parameter(Mandatory)][string]$ClipperFolder,[Parameter(Mandatory)][string]$RipperZip,[Parameter(Mandatory)][string]$MixerFolder,[string]$Output,[switch]$Full)
$ErrorActionPreference='Stop'
$root=(Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$assets=Join-Path $root 'assets'
New-Item -ItemType Directory -Force -Path $assets | Out-Null
$clip=(Resolve-Path -LiteralPath $ClipperFolder).Path
$mixer=(Resolve-Path -LiteralPath $MixerFolder).Path
$ripper=(Resolve-Path -LiteralPath $RipperZip).Path
foreach($p in @((Join-Path $clip 'UniClipper.exe'),(Join-Path $mixer 'desktop/build/SpeakerBlast.Desktop.dll'),(Join-Path $mixer 'windows/SpeakerBlast.LiveAudio.v3.4.exe'),(Join-Path $mixer 'runtime/dotnet.exe'))){if(-not(Test-Path -LiteralPath $p -PathType Leaf)){throw "Missing build input $p"}}
$archive=Join-Path $env:SystemRoot 'System32/tar.exe'
function Pack([string]$name,[string]$base,[string[]]$files){
 & $archive -c -a -f (Join-Path $assets ($name+'.zip')) -C $base @files
 if($LASTEXITCODE -ne 0){throw "Could not package $name"}
}
Pack 'clipper' $clip @('UniClipper.exe','THIRD-PARTY.md','VERSION.txt','START-HERE.md')
Pack 'speakerblast' $mixer @('desktop','windows','runtime','assets')
Add-Type -AssemblyName System.IO.Compression.FileSystem
$zip=[IO.Compression.ZipFile]::OpenRead($ripper)
$stage=Join-Path ([IO.Path]::GetTempPath()) ('z3-media-'+[guid]::NewGuid().ToString('N'))
try {
 foreach($entry in $zip.Entries){
   $path=$entry.FullName.Replace('\','/')
   if($path -notmatch '^(?:tools/(?:yt-dlp\.exe|ffmpeg\.exe|ffprobe\.exe|deno/deno\.exe|README\.md|[^/]*[Ll][Ii][Cc][Ee][Nn][Ss][Ee][^/]*\.txt)|VERSION\.txt)$'){continue}
   $dest=Join-Path $stage $path
   New-Item -ItemType Directory -Force -Path ([IO.Path]::GetDirectoryName($dest)) | Out-Null
   [IO.Compression.ZipFileExtensions]::ExtractToFile($entry,$dest)
 }
 foreach($tool in 'ffmpeg.exe','ffprobe.exe','yt-dlp.exe','deno/deno.exe'){if(-not(Test-Path -LiteralPath (Join-Path $stage ('tools/'+$tool)))){throw "Missing bundled tool $tool"}}
 Pack 'media' $stage @('tools','VERSION.txt')
}finally {
 $zip.Dispose()
 $absolute=[IO.Path]::GetFullPath($stage)
 if([IO.Path]::GetDirectoryName($absolute).TrimEnd('\') -eq ([IO.Path]::GetTempPath()).TrimEnd('\') -and [IO.Path]::GetFileName($absolute) -match '^z3-media-[0-9a-f]{32}$' -and (Test-Path -LiteralPath $absolute)){Remove-Item -LiteralPath $absolute -Recurse -Force}
}
Copy-Item -LiteralPath $ripper -Destination (Join-Path $assets 'ripper.zip') -Force
$source=Join-Path $root 'apps/UniRipper'
$files=@(Get-ChildItem -LiteralPath $source -File | Where-Object {$_.Extension -in '.ps1','.cmd','.txt','.md'} | ForEach-Object {$_.Name})
$files+=@('Core','defaults','install')
Pack 'ripper-source' $source $files
$manifest=[ordered]@{}
foreach($name in 'clipper','media','ripper','ripper-source','speakerblast'){
 $manifest[$name]=(Get-FileHash -LiteralPath (Join-Path $assets ($name+'.zip')) -Algorithm SHA256).Hash.ToLowerInvariant()
}
[IO.File]::WriteAllText((Join-Path $assets 'manifest.json'),($manifest | ConvertTo-Json))
if(-not $Output){New-Item -ItemType Directory -Force -Path (Join-Path $root 'dist') | Out-Null; $Output=Join-Path $root $(if($Full){'dist/Z3-full.exe'}else{'dist/Z3.exe'})}
$Output=[IO.Path]::GetFullPath($Output)
Push-Location $root
try {
 $extra=@()
 if($Full){$extra=@('--asset','./assets/ripper.zip','--asset','./assets/ripper-source.zip','--asset','./assets/speakerblast.zip')}
 & bun build --compile --no-compile-autoload-dotenv --no-compile-autoload-bunfig --asset ./assets/manifest.json --asset ./assets/clipper.zip --asset ./assets/media.zip @extra ./main.ts --outfile $Output
 if($LASTEXITCODE -ne 0){throw 'Bun build failed'}
} finally {Pop-Location}
