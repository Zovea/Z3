<#
UniRipper.Dispatcher.ps1 - Universal entry point for UniRipper suite
Routes commands to the appropriate script based on first argument.

Usage:
  uniripper rip <url>           # Download video/audio
  uniripper stem <file>         # Separate audio stems
  uniripper videostem <file>    # Extract audio from video, then stems
  uniripper remux <file>        # Remux video file
  uniripper <url>               # Default: same as 'rip'
#>

param(
    [Parameter(Position = 0)]
    [string]$Command,

    [string]$OutputPath,
    [switch]$NoOpen,

    [Parameter(ValueFromRemainingArguments)]
    [string[]]$Arguments
)

$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Definition

$dispatcherTail = New-Object System.Collections.Generic.List[string]
if ($PSBoundParameters.ContainsKey('OutputPath')) {
    $dispatcherTail.Add('-OutputPath')
    $dispatcherTail.Add($OutputPath)
}
if ($NoOpen) { $dispatcherTail.Add('-NoOpen') }
if ($dispatcherTail.Count -gt 0) {
    $Arguments = @($Arguments) + [string[]]$dispatcherTail.ToArray()
}

function Show-UniRipperHelp {
    Write-Host "UniRipper - Universal Media Tool" -ForegroundColor Cyan
    Write-Host ""
    Write-Host "Canonical entry point:" -ForegroundColor Yellow
    Write-Host "  powershell -NoProfile -ExecutionPolicy Bypass -File `"$scriptDir\UniRipper.ps1`" <command> [input] [flags]"
    Write-Host "  uniripper.cmd <command> [input] [flags]"
    Write-Host ""
    Write-Host "Commands:" -ForegroundColor Yellow
    Write-Host "  rip <url|file|query>                    Download video/audio. Default mode is MP4 video."
    Write-Host "  mp4 <url|file|query>                    Alias-style intent via unirip://mp4 browser protocol."
    Write-Host "  mp3 <url|file|query>                    Download/extract audio to MP3."
    Write-Host "  audio <url|file|query>                  Alias for mp3."
    Write-Host "  stem <url|file|query> [stems...]        Separate stems. Stems: vocals, drums, bass, instruments/other."
    Write-Host "  instrumental <url|file|query>           Strip vocals and create instrumental MP3."
    Write-Host "  vocals|drums|bass|instruments <input>   Shortcut for one stem."
    Write-Host "  remux <file>                            Remux/transcode local video."
    Write-Host "  discover <path|url|query>               Show local/remote candidates and the selection decision."
    Write-Host ""
    Write-Host "Input forms agents can use:" -ForegroundColor Yellow
    Write-Host "  https://...                             Direct URL."
    Write-Host "  C:\path\file.mp3 / C:\path\file.mp4      Local media file."
    Write-Host "  artist song title                       Search text; routed through yt-dlp query resolution."
    Write-Host "  query: text | search: text              Explicit search text."
    Write-Host "  song: text | track: text                Search as official audio."
    Write-Host "  album: text | lp: text                  Search as full album."
    Write-Host "  ytsearch1:text / ytsearchdate1:text     Raw yt-dlp search spec."
    Write-Host "  unirip://mp4/<encoded-url>              Browser bookmark MP4 route."
    Write-Host "  unirip://audio/<encoded-url>            Browser bookmark audio route."
    Write-Host "  unirip://instrumental/<encoded-url>     Browser bookmark instrumental route."
    Write-Host "  unirip://stem/<encoded-url>?stems=...   Browser/protocol stem route."
    Write-Host ""
    Write-Host "Flags:" -ForegroundColor Yellow
    Write-Host "  -Audio                                  Extract audio only in rip/UniRip."
    Write-Host "  -OutputPath <folder>                    Per-run final output override. Not a persistent setting."
    Write-Host "  -NoOpen                                 Batch/no-folder-spam mode: do not open or focus output folders."
    Write-Host ""
    Write-Host "Configuration:" -ForegroundColor Yellow
    Write-Host "  uniripper config                         Open the personal config file."
    Write-Host "  uniripper settings                       Show user-facing behavior."
    Write-Host "  uniripper settings open-folder on|off    Toggle output-folder reveal."
    Write-Host "  uniripper settings hold-on-error on|off  Toggle keeping failed jobs visible."
    Write-Host "  uniripper jobs                           List recent job records."
    Write-Host "  uniripper job <id-or-prefix>              Show one job and its result."
    Write-Host "  uniripper runtime                        Print the private runtime root."
    Write-Host "  Defaults are path-neutral; personal config/logs/jobs/temp live under LocalAppData."
    Write-Host ""
    Write-Host "Output contract note:" -ForegroundColor Yellow
    Write-Host "  -OutputPath overrides the final output folder for a run. It is forwarded through dispatcher-to-UniRip-to-StemRip protocol handoffs when supplied."
    Write-Host "  For batch agent runs, add -NoOpen so repeated outputs do not steal focus or spawn folders."
    Write-Host "  Normal output reveals try to reuse an already-open output folder window before opening a new one."
    Write-Host "  Direct module entry also accepts -OutputPath in UniRip.ps1, StemRip.ps1, and uniremux.ps1."
    Write-Host "  This is not a playlist processor; UniRip uses --no-playlist and handles one downloaded media item per request."
}

function Test-DispatcherUrl {
    param([string]$Value)
    return -not [string]::IsNullOrWhiteSpace($Value) -and ($Value -match '^https?://')
}

function Test-DispatcherPathIntent {
    param([string]$Value)
    if ([string]::IsNullOrWhiteSpace($Value)) { return $false }
    $v = $Value.Trim('"').Trim("'").Trim()
    try {
        if (Test-Path -LiteralPath $v) { return $true }
        if ([IO.Path]::IsPathRooted($v)) { return $true }
        if ($v.StartsWith('.\', [StringComparison]::Ordinal) -or $v.StartsWith('./', [StringComparison]::Ordinal)) { return $true }
        if ($v.StartsWith('..\', [StringComparison]::Ordinal) -or $v.StartsWith('../', [StringComparison]::Ordinal)) { return $true }
        if ($v.StartsWith('~\', [StringComparison]::Ordinal) -or $v.StartsWith('~/', [StringComparison]::Ordinal)) { return $true }
        if ($v.Contains('\')) { return $true }
        if ([IO.Path]::GetExtension($v) -match '^\.[A-Za-z0-9]{1,5}$') { return $true }
    }
    catch {
        return $false
    }
    return $false
}

function Split-DispatcherStemArguments {
    param([string[]]$RawArguments)

    $media = New-Object System.Collections.Generic.List[string]
    $tail = New-Object System.Collections.Generic.List[string]
    $i = 0

    while ($i -lt $RawArguments.Count) {
        $arg = $RawArguments[$i]
        if ($arg -eq '-OutputPath') {
            $tail.Add($arg)
            if (($i + 1) -lt $RawArguments.Count) {
                $tail.Add($RawArguments[$i + 1])
                $i += 2
                continue
            }
            $i++
            continue
        }
        elseif ($arg -eq '-NoOpen') {
            $tail.Add($arg)
            $i++
            continue
        }

        $media.Add($arg)
        $i++
    }

    return @{
        Media = [string[]]$media.ToArray()
        Tail = [string[]]$tail.ToArray()
    }
}

function ConvertTo-DispatcherStemNamedParameters {
    param([string[]]$TailArguments)

    $named = @{}
    $i = 0
    while ($i -lt $TailArguments.Count) {
        $arg = $TailArguments[$i]
        if ($arg -eq '-OutputPath') {
            if (($i + 1) -lt $TailArguments.Count) {
                $named['OutputPath'] = $TailArguments[$i + 1]
                $i += 2
                continue
            }
        }
        elseif ($arg -eq '-NoOpen') { $named['NoOpen'] = $true }
        $i++
    }
    return $named
}

function Invoke-DispatcherStemRip {
    param(
        [string[]]$Media,
        [string[]]$Preset,
        [string[]]$Tail
    )

    $named = ConvertTo-DispatcherStemNamedParameters $Tail
    & "$scriptDir\StemRip.ps1" @Media @Preset @named
    exit (Get-DispatcherExitCode -Succeeded $?)
}

function Get-DispatcherRemainingArguments {
    param([string[]]$RawArguments, [int]$Skip = 1)

    if (-not $RawArguments -or $RawArguments.Count -le $Skip) { return @() }
    return [string[]]($RawArguments | Select-Object -Skip $Skip)
}

function Select-DispatcherUniRipTailArguments {
    param([string[]]$RawArguments)

    $tail = New-Object System.Collections.Generic.List[string]
    $i = 0

    while ($i -lt $RawArguments.Count) {
        $arg = $RawArguments[$i]
        if ($arg -eq '-OutputPath') {
            $tail.Add($arg)
            if (($i + 1) -lt $RawArguments.Count) {
                $tail.Add($RawArguments[$i + 1])
                $i += 2
                continue
            }
            $i++
            continue
        }
        elseif ($arg -in @('-NoOpen', '-Audio')) {
            $tail.Add($arg)
            $i++
            continue
        }

        $i++
    }

    return [string[]]$tail.ToArray()
}

function ConvertTo-DispatcherStemQuery {
    param([string[]]$StemArgs)

    $selected = New-Object System.Collections.Generic.List[string]
    foreach ($stem in $StemArgs) {
        $normalized = $stem.Trim().ToLowerInvariant()
        if ($normalized -eq 'other') { $normalized = 'instruments' }
        if ($normalized -in @('vocals', 'drums', 'bass', 'instruments')) {
            if (-not $selected.Contains($normalized)) { $selected.Add($normalized) }
        }
    }

    if ($selected.Count -eq 0) { return '' }
    return "?stems=$([uri]::EscapeDataString(($selected.ToArray() -join ',')))"
}

function Get-DispatcherExitCode {
    param([bool]$Succeeded)

    # powershell.exe -File parse failures and call-operator script parse errors can leave
    # $LASTEXITCODE null/0 while $? is false. Never report that as success.
    $code = $LASTEXITCODE
    if ($null -eq $code) {
        if ($Succeeded) { return 0 }
        return 1
    }
    $code = [int]$code
    if ($code -eq 0 -and -not $Succeeded) { return 1 }
    return $code
}

# Handle unirip:// protocol commands directly (bypass switch logic which might misinterpret)
if ($Command -match '^unirip://') {
    # If passed as "unirip://..." directly, let UniRip handle protocol parsing
    $tailArgs = @(Select-DispatcherUniRipTailArguments $Arguments)
    & "$scriptDir\UniRip.ps1" $Command @tailArgs
    exit (Get-DispatcherExitCode -Succeeded $?)
}

# If no command given, show help
if ([string]::IsNullOrWhiteSpace($Command) -or $Command -in @('-h', '--help', '-help', 'help', '/?')) {
    Show-UniRipperHelp
    exit 0
}

if ($Command.ToLowerInvariant() -eq 'mp4') {
    & "$scriptDir\UniRip.ps1" @Arguments
    exit (Get-DispatcherExitCode -Succeeded $?)
}

if ($Command.ToLowerInvariant() -in @('mp3', 'audio')) {
    & "$scriptDir\UniRip.ps1" -Audio @Arguments
    exit (Get-DispatcherExitCode -Succeeded $?)
}

# Route to appropriate script
switch ($Command.ToLower()) {
    'rip' { 
        # Pass arguments intact to allow UniRip protocol handler to work

        & "$scriptDir\UniRip.ps1" @Arguments 
        exit (Get-DispatcherExitCode -Succeeded $?)
    }
    'stem' { 
        if (-not $Arguments -or $Arguments.Count -eq 0) {
             Write-Host "Usage: uniripper stem <url|file|artist-song-query> [vocals] [drums] [bass] [instruments]" -ForegroundColor Yellow
             exit 1
        }
        $stemArgs = Split-DispatcherStemArguments $Arguments
        if ((Test-DispatcherUrl $stemArgs.Media[0]) -or -not (Test-DispatcherPathIntent $stemArgs.Media[0])) {
             $stemQuery = ConvertTo-DispatcherStemQuery @($stemArgs.Media | Select-Object -Skip 1)
             $tailArgs = @(Select-DispatcherUniRipTailArguments $stemArgs.Tail)
             & "$scriptDir\UniRip.ps1" "unirip://stem/$([uri]::EscapeDataString($stemArgs.Media[0]))$stemQuery" @tailArgs
             exit (Get-DispatcherExitCode -Succeeded $?)
        }
        else {
             $stemArgs = Split-DispatcherStemArguments $Arguments
             $mediaArgs = @($stemArgs.Media | Select-Object -First 1)
             $presetArgs = @($stemArgs.Media | Select-Object -Skip 1)
             Invoke-DispatcherStemRip -Media $mediaArgs -Preset $presetArgs -Tail $stemArgs.Tail
        }
    }
    'videostem' { 
        # Redirects to unified StemRip (handles both audio and video)
        & "$scriptDir\StemRip.ps1" @Arguments 
        exit (Get-DispatcherExitCode -Succeeded $?)
    }
    'remux' { 
        $remuxArgs = Split-DispatcherStemArguments $Arguments
        $remuxNamed = ConvertTo-DispatcherStemNamedParameters $remuxArgs.Tail
        & "$scriptDir\uniremux.ps1" @($remuxArgs.Media) @remuxNamed
        exit (Get-DispatcherExitCode -Succeeded $?)
    }
    'instrumental' {
        # Strip vocals, output instrumental as MP3
        if (-not $Arguments -or $Arguments.Count -eq 0) {
             Write-Host "Usage: uniripper instrumental <url|file|artist-song-query>" -ForegroundColor Yellow
             exit 1
        }
        $stemArgs = Split-DispatcherStemArguments $Arguments
        if ((Test-DispatcherUrl $stemArgs.Media[0]) -or -not (Test-DispatcherPathIntent $stemArgs.Media[0])) {
             # Route URL or search intent to UniRip instrumental mode.
             $tailArgs = @(Select-DispatcherUniRipTailArguments $stemArgs.Tail)
             & "$scriptDir\UniRip.ps1" "unirip://instrumental/$([uri]::EscapeDataString($stemArgs.Media[0]))" @tailArgs
             exit (Get-DispatcherExitCode -Succeeded $?)
        }
        else {
             Invoke-DispatcherStemRip -Media $stemArgs.Media -Preset @('3') -Tail $stemArgs.Tail
        }
    }
    'vocals' {
        # Isolate vocals only
        if (-not $Arguments -or $Arguments.Count -eq 0) {
             Write-Host "Usage: uniripper vocals <url|file|artist-song-query>" -ForegroundColor Yellow
             exit 1
        }
        $stemArgs = Split-DispatcherStemArguments $Arguments
        if ((Test-DispatcherUrl $stemArgs.Media[0]) -or -not (Test-DispatcherPathIntent $stemArgs.Media[0])) {
             $tailArgs = @(Select-DispatcherUniRipTailArguments $stemArgs.Tail)
             & "$scriptDir\UniRip.ps1" "unirip://stem/$([uri]::EscapeDataString($stemArgs.Media[0]))?stems=vocals" @tailArgs
             exit (Get-DispatcherExitCode -Succeeded $?)
        }
        else {
             Invoke-DispatcherStemRip -Media $stemArgs.Media -Preset @('2') -Tail $stemArgs.Tail
        }
    }
    'drums' {
        if (-not $Arguments -or $Arguments.Count -eq 0) {
             Write-Host "Usage: uniripper drums <url|file|artist-song-query>" -ForegroundColor Yellow
             exit 1
        }
        $stemArgs = Split-DispatcherStemArguments $Arguments
        if ((Test-DispatcherUrl $stemArgs.Media[0]) -or -not (Test-DispatcherPathIntent $stemArgs.Media[0])) {
             $tailArgs = @(Select-DispatcherUniRipTailArguments $stemArgs.Tail)
             & "$scriptDir\UniRip.ps1" "unirip://stem/$([uri]::EscapeDataString($stemArgs.Media[0]))?stems=drums" @tailArgs
             exit (Get-DispatcherExitCode -Succeeded $?)
        }
        else {
             Invoke-DispatcherStemRip -Media $stemArgs.Media -Preset @('drums') -Tail $stemArgs.Tail
        }
    }
    'bass' {
        if (-not $Arguments -or $Arguments.Count -eq 0) {
             Write-Host "Usage: uniripper bass <url|file|artist-song-query>" -ForegroundColor Yellow
             exit 1
        }
        $stemArgs = Split-DispatcherStemArguments $Arguments
        if ((Test-DispatcherUrl $stemArgs.Media[0]) -or -not (Test-DispatcherPathIntent $stemArgs.Media[0])) {
             $tailArgs = @(Select-DispatcherUniRipTailArguments $stemArgs.Tail)
             & "$scriptDir\UniRip.ps1" "unirip://stem/$([uri]::EscapeDataString($stemArgs.Media[0]))?stems=bass" @tailArgs
             exit (Get-DispatcherExitCode -Succeeded $?)
        }
        else {
             Invoke-DispatcherStemRip -Media $stemArgs.Media -Preset @('bass') -Tail $stemArgs.Tail
        }
    }
    'instruments' {
        if (-not $Arguments -or $Arguments.Count -eq 0) {
             Write-Host "Usage: uniripper instruments <url|file|artist-song-query>" -ForegroundColor Yellow
             exit 1
        }
        $stemArgs = Split-DispatcherStemArguments $Arguments
        if ((Test-DispatcherUrl $stemArgs.Media[0]) -or -not (Test-DispatcherPathIntent $stemArgs.Media[0])) {
             $tailArgs = @(Select-DispatcherUniRipTailArguments $stemArgs.Tail)
             & "$scriptDir\UniRip.ps1" "unirip://stem/$([uri]::EscapeDataString($stemArgs.Media[0]))?stems=instruments" @tailArgs
             exit (Get-DispatcherExitCode -Succeeded $?)
        }
        else {
             Invoke-DispatcherStemRip -Media $stemArgs.Media -Preset @('instruments') -Tail $stemArgs.Tail
        }
    }
    'other' {
        if (-not $Arguments -or $Arguments.Count -eq 0) {
             Write-Host "Usage: uniripper other <url|file|artist-song-query>" -ForegroundColor Yellow
             exit 1
        }
        $stemArgs = Split-DispatcherStemArguments $Arguments
        if ((Test-DispatcherUrl $stemArgs.Media[0]) -or -not (Test-DispatcherPathIntent $stemArgs.Media[0])) {
             $tailArgs = @(Select-DispatcherUniRipTailArguments $stemArgs.Tail)
             & "$scriptDir\UniRip.ps1" "unirip://stem/$([uri]::EscapeDataString($stemArgs.Media[0]))?stems=instruments" @tailArgs
             exit (Get-DispatcherExitCode -Succeeded $?)
        }
        else {
             Invoke-DispatcherStemRip -Media $stemArgs.Media -Preset @('instruments') -Tail $stemArgs.Tail
        }
    }
    default {
        # No recognized command - treat first arg as input for UniRip
        # (This handles: uniripper "https://youtube.com/..." directly)
        & "$scriptDir\UniRip.ps1" $Command @Arguments
        exit (Get-DispatcherExitCode -Succeeded $?)
    }
}
