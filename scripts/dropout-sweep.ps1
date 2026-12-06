# How much device buffering does the audio callback need to survive garbage collections?
#
# Runs Hibiki.Audio.DropoutTest one run after another (never at the same time, so they do not compete for the machine):
#   1. Screening: every combination of buffer size (periods of 512 frames), large-array churn on/off, and GC latency
#      mode (default, SustainedLowLatency). Short runs.
#   2. For each GC mode, the smallest buffer whose screening runs all had no dropouts is picked (the largest tried,
#      flagged, when none did) and validated with a long run under the harshest load (large arrays on).
# Writes summary.jsonl, one log per run and report.md to artifacts/dropout-sweep/<time>. Windows, real device, silent.
# SustainedLowLatency is compared, not assumed: nothing here makes it a requirement.
param(
    [double]$ScreeningMinutes = 2,
    [double]$ValidationMinutes = 10,
    [string]$PeriodList = '4,5,6',
    [string]$Device = '',
    [string]$OutDir = ''
)

$ErrorActionPreference = 'Stop'

# A string, because "-File" does not pass arrays.
[int[]]$Periods = $PeriodList -split ',' | ForEach-Object { [int]$_ }

$root = Split-Path $PSScriptRoot -Parent
if (-not $OutDir) { $OutDir = Join-Path $root ("artifacts/dropout-sweep/" + (Get-Date -Format 'yyyyMMdd-HHmmss')) }
New-Item -ItemType Directory -Force $OutDir | Out-Null
$project = Join-Path $root 'Hibiki.Audio.DropoutTest'
$summary = Join-Path $OutDir 'summary.jsonl'

dotnet build $project -c Release | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'build failed' }

function Invoke-Run {
    param([string]$Label, [double]$Minutes, [int]$PeriodCount, [bool]$Large, [string]$Mode)

    $arguments = @('--minutes', $Minutes, '--warmup', 5, '--periods', $PeriodCount, '--label', $Label, '--summary-file', $summary)
    if (-not $Large) { $arguments += '--no-large' }
    if ($Mode -ne 'default') { $arguments += @('--latency-mode', $Mode) }
    if ($Device) { $arguments += @('--device', $Device) }

    $log = Join-Path $OutDir "$Label.log"
    Write-Host ("[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $Label)
    & dotnet run -c Release --no-build --project $project '--' @arguments 2>&1 | Out-File -FilePath $log -Encoding utf8
    if ($LASTEXITCODE -eq 2) { throw "The run $Label could not run, see $log" }

    $result = Get-Content $summary | Select-Object -Last 1 | ConvertFrom-Json
    $result | Add-Member -NotePropertyName mode -NotePropertyValue $Mode
    Write-Host ("    late {0}, ring underruns {1}, longest gap {2} ms, longest pause {3} ms, buffer {4} ms -> {5}" -f
        $result.lateCallbacks, $result.ringUnderruns, $result.longestGapMs, $result.pauseMaxMs, $result.bufferMs,
        $(if ($result.passed) { 'pass' } else { 'DROPOUTS' }))
    return $result
}

$modes = @('default', 'sustained')
$screening = @()
foreach ($mode in $modes) {
    foreach ($large in @($true, $false)) {
        foreach ($count in $Periods) {
            $label = "screen-$mode-$(if ($large) { 'large' } else { 'nolarge' })-p$count"
            $screening += Invoke-Run -Label $label -Minutes $ScreeningMinutes -PeriodCount $count -Large $large -Mode $mode
        }
    }
}

$choices = @{}
foreach ($mode in $modes) {
    $chosen = $null
    foreach ($count in ($Periods | Sort-Object)) {
        $runs = @($screening | Where-Object { $_.mode -eq $mode -and $_.periods -eq $count })
        if ($runs.Count -gt 0 -and @($runs | Where-Object { -not $_.passed }).Count -eq 0) { $chosen = $count; break }
    }
    $noneClean = $null -eq $chosen
    if ($noneClean) { $chosen = ($Periods | Measure-Object -Maximum).Maximum }
    $choices[$mode] = [pscustomobject]@{ Periods = $chosen; NoneClean = $noneClean }
}

$validation = @()
foreach ($mode in $modes) {
    $choice = $choices[$mode]
    $validation += Invoke-Run -Label "validate-$mode-large-p$($choice.Periods)" -Minutes $ValidationMinutes -PeriodCount $choice.Periods -Large $true -Mode $mode
}

function Format-Table-Md($rows) {
    $lines = @('| Run | Buffer | Large arrays | GC mode | Late | Ring underruns | Longest gap | Longest pause | p99 pause | Gen 2 | Result |', '|---|---|---|---|---|---|---|---|---|---|---|')
    foreach ($r in $rows) {
        $lines += ('| {0} | {1} ms ({2}x{3}) | {4} | {5} | {6} | {7} | {8} ms | {9} ms | {10} ms | {11} | {12} |' -f
            $r.label, $r.bufferMs, $r.periods, $r.periodFrames, $(if ($r.largeObjects) { 'on' } else { 'off' }), $r.latencyMode,
            $r.lateCallbacks, $r.ringUnderruns, $r.longestGapMs, $r.pauseMaxMs, $r.pauseP99Ms, $r.gen2, $(if ($r.passed) { 'pass' } else { 'DROPOUTS' }))
    }
    return $lines
}

$report = @()
$report += '# Dropout sweep'
$report += ''
$report += ('Device: {0} ({1}). Screening runs {2} min, validation runs {3} min, one after another, silent output.' -f $screening[0].device, $screening[0].audioSystem, $ScreeningMinutes, $ValidationMinutes)
$report += ''
$report += '## Screening'
$report += Format-Table-Md $screening
$report += ''
$report += '## Choice'
foreach ($mode in $modes) {
    $choice = $choices[$mode]
    $report += ('- GC mode {0}: {1} periods{2}' -f $mode, $choice.Periods, $(if ($choice.NoneClean) { ' (no size was clean in screening; the largest tried was validated)' } else { ' (smallest with no dropouts in screening, large arrays on and off)' }))
}
$report += ''
$report += '## Validation (large arrays on)'
$report += Format-Table-Md $validation
$report += ''
$report += 'A clean short run is weak evidence: the rare events (a young collection of 30-40 ms about once in ten minutes, and the 1.5 s blocking generation 2 collection seen about six minutes in with default settings) need the long runs.'
$reportPath = Join-Path $OutDir 'report.md'
$report | Set-Content $reportPath

Write-Host ''
$report | ForEach-Object { Write-Host $_ }
Write-Host ''
Write-Host "Report: $reportPath"
