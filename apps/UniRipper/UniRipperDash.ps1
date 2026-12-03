<#
UniRipperDash.ps1 - Non-scrolling status dashboard for UniRipper
Dot-source this in UniRip.ps1, StemRip.ps1, uniremux.ps1

Usage:
  . (Join-Path $PSScriptRoot 'UniRipperDash.ps1')
  Initialize-UniDash -Mode 'VIDEO → MP4' -Steps @('FETCH','DOWNLOAD','PROCESS','DONE')
  Update-UniDash -Step 1 -Status 'Downloading...' -Percent 62 -Speed '2.4MB/s' -ETA '0:08'
  Spin-UniDash          # call in polling loop to animate spinner (rate-limited)
  Close-UniDash         # or Close-UniDash -Success $false -Message 'reason'

Dashboard layout (10 lines):
  ╔══════════════════════════════════════════════════════╗
  ║  UNIRIPPER                            VIDEO → MP4   ║
  ╠══════════════════════════════════════════════════════╣
  ║                                                      ║
  ║   ✓ FETCH  ─›  ● DOWNLOAD  ─›  ○ PROCESS  ─›  ○ DONE ║
  ║                                                      ║
  ╠══════════════════════════════════════════════════════╣
  ║  ⠙  Downloading...                                   ║
  ║  ████████████░░░░░░░░  62%  2.4MB/s  ETA 0:08       ║
  ╚══════════════════════════════════════════════════════╝
#>

# ── State ─────────────────────────────────────────────────────────────────────
$script:UD_Top     = 0        # Console buffer row where dashboard begins
$script:UD_W       = 60       # Total box width (adapted in Initialize-UniDash)
$script:UD_Steps   = @()      # Pipeline step names
$script:UD_StepIdx = 0        # Currently active step (0-based)
$script:UD_SpinI   = 0        # Spinner frame index
$script:UD_Pct     = -1.0     # Download percent (-1 = not shown)
$script:UD_Speed   = ''
$script:UD_ETA     = ''
$script:UD_Status  = ''
$script:UD_ProgressText = ''  # Extra progress summary (bytes/frag) drawn on progress row
$script:UD_Mode    = ''
$script:UD_Active  = $false   # Set true after Initialize-UniDash
$script:UD_LastStatusDrawn = $null
$script:UD_LastProgressDrawn = $null
$script:UD_LastSpinUtc = [datetime]::MinValue
$script:UD_SpinIntervalMs = 400

$script:UD_SPIN  = [char[]]@(0x280B,0x2819,0x2839,0x2838,0x283C,0x2834,0x2826,0x2827,0x2807,0x280F)
$script:UD_FULL  = [char]0x2588  # █  filled block
$script:UD_EMPTY = [char]0x2591  # ░  light shade

# ── Low-level helpers ──────────────────────────────────────────────────────────
function script:_ud_at([int]$r) {
    $safe = [Math]::Max(0, [Math]::Min($r, [Console]::BufferHeight - 1))
    [Console]::SetCursorPosition(0, $safe)
}

function script:_ud_c([ConsoleColor]$c) { [Console]::ForegroundColor = $c }
function script:_ud_z()                 { [Console]::ResetColor() }

function script:_ud_clear_line([int]$r) {
    _ud_at $r
    $clearW = [Math]::Max(1, [Console]::WindowWidth - 1)
    [Console]::Write(' ' * $clearW)
    _ud_at $r
}

# Write a full interior row at offset from UD_Top - pads/clips to fit
function script:_ud_row([int]$offset, [string]$inner, [ConsoleColor]$fg = [ConsoleColor]::White) {
    $r  = $script:UD_Top + $offset
    $iw = $script:UD_W - 4   # interior: '║ ' + content + ' ║'
    _ud_clear_line $r
    _ud_c ([ConsoleColor]::DarkCyan); [Console]::Write('║ ')
    if ($inner.Length -gt $iw) { $safe = $inner.Substring(0, $iw) } else { $safe = $inner.PadRight($iw) }
    _ud_c $fg; [Console]::Write($safe)
    _ud_c ([ConsoleColor]::DarkCyan); [Console]::Write(' ║')
    _ud_z
}

# Draw a horizontal border line at offset
function script:_ud_hline([int]$offset, [string]$l, [string]$r, [string]$f) {
    $ro  = $script:UD_Top + $offset
    _ud_clear_line $ro
    $seg = $f * ($script:UD_W - 2)
    _ud_c ([ConsoleColor]::DarkCyan); [Console]::Write("${l}${seg}${r}"); _ud_z
}

# ── Pipeline row (row offset 4) ───────────────────────────────────────────────
function script:_ud_pipeline() {
    $iw  = $script:UD_W - 4
    $cur = $script:UD_StepIdx

    # Build parts list with pre-calculated lengths to allow clean padding
    # Using a regular PS array so [-1] negative indexing works correctly
    $parts    = @()
    $totalLen = 0
    for ($i = 0; $i -lt $script:UD_Steps.Length; $i++) {
        if ($i -gt 0) {
            $parts    += @{ t = ' -> '; c = [ConsoleColor]::DarkGray }
            $totalLen += 4
        }
        $label = $script:UD_Steps[$i]
        if ($i -lt $cur) {
            $txt   = '[v] ' + $label  # ✓ STEP
            $parts += @{ t = $txt; c = [ConsoleColor]::DarkGreen }
        } elseif ($i -eq $cur) {
            $txt   = '[*] ' + $label  # ● STEP
            $parts += @{ t = $txt; c = [ConsoleColor]::Cyan }
        } else {
            $txt   = '[ ] ' + $label  # ○ STEP
            $parts += @{ t = $txt; c = [ConsoleColor]::DarkGray }
        }
        $totalLen += $txt.Length
    }

    _ud_clear_line ($script:UD_Top + 4)
    _ud_c ([ConsoleColor]::DarkCyan); [Console]::Write('║ ')
    $written = 0
    foreach ($p in $parts) {
        if ($written -ge $iw) { break }
        $remaining = $iw - $written
        $text = [string]$p.t
        if ($text.Length -gt $remaining) { $text = $text.Substring(0, $remaining) }
        _ud_c $p.c; [Console]::Write($text)
        $written += $text.Length
    }
    $pad = $iw - $written
    if ($pad -gt 0) { _ud_c ([ConsoleColor]::DarkGray); [Console]::Write(' ' * $pad) }
    _ud_c ([ConsoleColor]::DarkCyan); [Console]::Write(' ║'); _ud_z
}

function script:_ud_status_text() {
    $spin = $script:UD_SPIN[$script:UD_SpinI % $script:UD_SPIN.Length]
    if ($script:UD_Status) { $txt = $script:UD_Status } else { $txt = 'Working...' }
    return "$spin  $txt"
}

# ── Status row (row offset 7) - redraw only when text changes ─────────────────
function script:_ud_status([switch]$Force) {
    $drawn = _ud_status_text
    if (-not $Force -and $drawn -eq $script:UD_LastStatusDrawn) { return }
    _ud_row 7 $drawn ([ConsoleColor]::White)
    $script:UD_LastStatusDrawn = $drawn
}

# ── Progress bar row (row offset 8) ───────────────────────────────────────────
function script:_ud_progress_text() {
    if ($script:UD_Pct -lt 0 -and -not $script:UD_ProgressText) {
        return ''
    }
    if ($script:UD_Pct -lt 0) {
        return [string]$script:UD_ProgressText
    }
    $barW   = 18
    $filled = [Math]::Max(0, [Math]::Min($barW, [Math]::Round($script:UD_Pct / 100 * $barW)))
    $empty  = $barW - $filled
    $bar    = ([string]$script:UD_FULL  * $filled) + ([string]$script:UD_EMPTY * $empty)
    if ($script:UD_ProgressText) {
        return "$bar  $($script:UD_ProgressText)"
    }
    $pct    = ("$([Math]::Round($script:UD_Pct))%").PadLeft(4)
    if ($script:UD_Speed) { $spd = "  $($script:UD_Speed)" } else { $spd = '' }
    if ($script:UD_ETA) { $eta = "  ETA $($script:UD_ETA)" } else { $eta = '' }
    return "$bar $pct$spd$eta"
}

function script:_ud_progress([switch]$Force) {
    $drawn = _ud_progress_text
    if (-not $Force -and $drawn -eq $script:UD_LastProgressDrawn) { return }
    if ([string]::IsNullOrEmpty($drawn)) {
        _ud_row 8 '' ([ConsoleColor]::DarkGray)
    } else {
        _ud_row 8 $drawn ([ConsoleColor]::Cyan)
    }
    $script:UD_LastProgressDrawn = $drawn
}

# ── Full initial frame draw (uses SetCursorPosition, no scrolling) ─────────────
function script:_ud_frame() {
    $w = $script:UD_W
    _ud_hline 0 '╔' '╗' '═'

    $title = 'UNIRIPPER'
    $mode  = $script:UD_Mode
    $pad   = [Math]::Max(1, $w - 4 - $title.Length - $mode.Length)
    _ud_row 1 ($title + (' ' * $pad) + $mode) ([ConsoleColor]::Gray)

    _ud_hline 2 '╠' '╣' '═'
    _ud_row  3 '' ([ConsoleColor]::DarkGray)
    _ud_pipeline
    _ud_row  5 '' ([ConsoleColor]::DarkGray)
    _ud_hline 6 '╠' '╣' '═'
    $script:UD_LastStatusDrawn = $null
    $script:UD_LastProgressDrawn = $null
    _ud_status -Force
    _ud_progress -Force
    _ud_hline 9 '╚' '╝' '═'
}

# ── Public API ─────────────────────────────────────────────────────────────────

function Initialize-UniDash {
    param(
        [string]   $Mode  = 'PROCESSING',
        [string[]] $Steps = @('WORK', 'DONE')
    )
    if ($env:UNIRIPPER_NO_DASH -eq '1') {
        $script:UD_Active = $false
        Write-Host "[$($Mode.ToUpper())] Starting..." -ForegroundColor Cyan
        return
    }
    $script:UD_Mode    = $Mode.ToUpper()
    $script:UD_Steps   = $Steps
    $script:UD_StepIdx = 0
    $script:UD_SpinI   = 0
    $script:UD_Pct     = -1
    $script:UD_Speed   = ''
    $script:UD_ETA     = ''
    $script:UD_Status  = 'Starting...'
    $script:UD_ProgressText = ''
    $script:UD_LastStatusDrawn = $null
    $script:UD_LastProgressDrawn = $null
    $script:UD_LastSpinUtc = [datetime]::UtcNow

    try {
        # Fit to console without writing into the terminal wrap column.
        $consoleW = [Math]::Min([Console]::WindowWidth, [Console]::BufferWidth)
        $availableW = [Math]::Max(20, $consoleW - 4)
        $script:UD_W = [Math]::Min(70, $availableW)

        [Console]::CursorVisible = $false

        # Reserve 11 rows upfront so the initial draw never causes scrolling
        [Console]::Write("`n" * 11)
        $script:UD_Top = [Console]::CursorTop - 11

        _ud_frame

        $script:UD_Active = $true
        [Console]::SetCursorPosition(0, $script:UD_Top + 11)
    }
    catch {
        $script:UD_Active = $false
        Write-Host "[$script:UD_Mode] $($script:UD_Status)" -ForegroundColor Cyan
    }
}

function Update-UniDash {
    param(
        [int]    $Step    = -1,
        [double] $Percent = [double]::NaN,
        [string] $Speed   = $null,
        [string] $ETA     = $null,
        [string] $Status  = $null,
        [string] $ProgressText = $null,
        [switch] $AdvanceSpinner
    )
    if (-not $script:UD_Active) { return }

    $redrawPipeline = $false
    $statusChanged = $false
    $progressChanged = $false

    if ($Step -ge 0 -and $Step -ne $script:UD_StepIdx) {
        $script:UD_StepIdx = $Step
        $redrawPipeline = $true
    }
    if ($null -ne $Status -and $Status -ne $script:UD_Status) {
        $script:UD_Status = $Status
        $statusChanged = $true
    }
    if ($null -ne $ProgressText -and $ProgressText -ne $script:UD_ProgressText) {
        $script:UD_ProgressText = $ProgressText
        $progressChanged = $true
    }
    if (-not [double]::IsNaN($Percent)) {
        if ($Percent -lt 0) {
            # -1 means clear the bar
            if ($script:UD_Pct -ge 0) { $script:UD_Pct = -1; $progressChanged = $true }
        } elseif ($script:UD_Pct -lt 0 -or [Math]::Abs($Percent - $script:UD_Pct) -ge 0.05) {
            $script:UD_Pct = $Percent
            $progressChanged = $true
        }
    }
    if ($null -ne $Speed -and $Speed -ne $script:UD_Speed) {
        $script:UD_Speed = $Speed
        $progressChanged = $true
    }
    if ($null -ne $ETA -and $ETA -ne $script:UD_ETA) {
        $script:UD_ETA = $ETA
        $progressChanged = $true
    }

    if ($AdvanceSpinner) {
        $script:UD_SpinI++
        $statusChanged = $true
    }

    if ($redrawPipeline) { _ud_pipeline }
    if ($statusChanged -or $AdvanceSpinner) { _ud_status }
    if ($progressChanged) { _ud_progress }

    [Console]::SetCursorPosition(0, $script:UD_Top + 11)
}

# Call in a polling loop to animate the spinner without rewriting unchanged rows.
# Spinner advances at UD_SpinIntervalMs (default 400ms), not every poll tick.
function Spin-UniDash {
    param([int] $IntervalMs = -1)
    if (-not $script:UD_Active) { return }
    if ($IntervalMs -lt 0) { $IntervalMs = [int]$script:UD_SpinIntervalMs }
    $now = [datetime]::UtcNow
    if (($now - $script:UD_LastSpinUtc).TotalMilliseconds -lt $IntervalMs) { return }
    $script:UD_LastSpinUtc = $now
    $script:UD_SpinI++
    _ud_status
    [Console]::SetCursorPosition(0, $script:UD_Top + 11)
}

function Close-UniDash {
    param(
        [bool]   $Success = $true,
        [string] $Message = ''
    )
    if (-not $script:UD_Active) { return }

    if ($Success) {
        $script:UD_StepIdx = $script:UD_Steps.Length - 1
        $script:UD_Pct     = 100
        $script:UD_Speed   = ''
        $script:UD_ETA     = ''
        $script:UD_Status  = 'Complete.'
        $script:UD_ProgressText = '100%'
    } else {
        if ($Message) { $script:UD_Status = $Message } else { $script:UD_Status = 'Failed.' }
    }

    $script:UD_SpinI = 0
    _ud_pipeline
    _ud_status -Force
    if ($Success) { _ud_progress -Force }

    $script:UD_Active = $false
    [Console]::CursorVisible = $true
    [Console]::SetCursorPosition(0, $script:UD_Top + 11)
    [Console]::ResetColor()

    if ($Success) {
        Write-Host "  $([char]0x2713) Done" -ForegroundColor Green
    } else {
        Write-Host "  $([char]0x2717) $Message" -ForegroundColor Red
    }
}
