# Compares Workstation and Server GC, and managed and native storage for the ring, in Hibiki.Audio.DropoutTest.
#
# Runs one after another (never at the same time). The GC mode is chosen the way a host application would, through
# the environment (DOTNET_gcServer); the tool itself never changes it. Every run has the same load (large arrays on:
# the harshest), the same buffer, a real device and silent output. Writes summary.jsonl, one log per run and report.md
# to artifacts/gc-compare/<time>.
param(
    [double]$Minutes = 10,
    [int]$Periods = 6,
    [string]$Device = '',
    [string]$OutDir = ''
)

$ErrorActionPreference = 'Stop'

$root = Split-Path $PSScriptRoot -Parent
if (-not $OutDir) { $OutDir = Join-Path $root ("artifacts/gc-compare/" + (Get-Date -Format 'yyyyMMdd-HHmmss')) }
New-Item -ItemType Directory -Force $OutDir | Out-Null
$project = Join-Path $root 'Hibiki.Audio.DropoutTest'
$summary = Join-Path $OutDir 'summary.jsonl'

dotnet build $project -c Release | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'build failed' }

function Invoke-Run {
    param([string]$Label, [bool]$Server, [bool]$Native)

    $arguments = @('--minutes', $Minutes, '--warmup', 5, '--periods', $Periods, '--label', $Label, '--summary-file', $summary)
    if ($Native) { $arguments += '--native-buffers' }
    if ($Device) { $arguments += @('--device', $Device) }

    $log = Join-Path $OutDir "$Label.log"
    Write-Host ("[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $Label)

    $previous = $env:DOTNET_gcServer
    if ($Server) { $env:DOTNET_gcServer = '1' } else { Remove-Item Env:DOTNET_gcServer -ErrorAction SilentlyContinue }
    try {
        & dotnet run -c Release --no-build --project $project '--' @arguments 2>&1 | Out-File -FilePath $log -Encoding utf8
        $code = $LASTEXITCODE
    }
    finally {
        if ($null -ne $previous) { $env:DOTNET_gcServer = $previous } else { Remove-Item Env:DOTNET_gcServer -ErrorAction SilentlyContinue }
    }
    if ($code -eq 2) { throw "The run $Label could not run, see $log" }

    $result = Get-Content $summary | Select-Object -Last 1 | ConvertFrom-Json
    Write-Host ("    gc {0}, late {1}, ring underruns {2}, longest gap {3} ms, longest pause {4} ms, heap peak {5} MB, LOH frag peak {6} MB -> {7}" -f
        $(if ($result.gcServer) { 'server' } else { 'workstation' }), $result.lateCallbacks, $result.ringUnderruns, $result.longestGapMs,
        $result.pauseMaxMs, $result.heapPeakMb, $result.lohFragmentedPeakMb, $(if ($result.passed) { 'pass' } else { 'DROPOUTS' }))
    return $result
}

$runs = @()
$runs += Invoke-Run -Label 'workstation-managed' -Server $false -Native $false
$runs += Invoke-Run -Label 'workstation-native' -Server $false -Native $true
$runs += Invoke-Run -Label 'server-managed' -Server $true -Native $false
$runs += Invoke-Run -Label 'server-native' -Server $true -Native $true

function Format-Reasons($r) { ($r.reasons | ForEach-Object { '{0} {1}x max {2} ms' -f $_.Name, $_.Count, $_.maxMs }) -join '; ' }

$report = @()
$report += '# GC comparison'
$report += ''
$report += ('Device: {0} ({1}). {2} min per run, {3} periods of {4} frames ({5} ms), large arrays on, {6} logical processors, one run after another, silent output. GC mode set through DOTNET_gcServer only.' -f $runs[0].device, $runs[0].audioSystem, $Minutes, $runs[0].periods, $runs[0].periodFrames, $runs[0].bufferMs, $runs[0].logicalProcessors)
$report += ''
$report += '## Dropouts and pauses'
$report += '| Run | GC | Ring samples | Late | Ring underruns | Longest gap | Longest pause | p99 pause | Pauses > 10 ms | Total pause | Gen 0/1/2 | Result |'
$report += '|---|---|---|---|---|---|---|---|---|---|---|---|'
foreach ($r in $runs) {
    $report += ('| {0} | {1} | {2} | {3} | {4} | {5} ms | {6} ms | {7} ms | {8} | {9} ms | {10}/{11}/{12} | {13} |' -f
        $r.label, $(if ($r.gcServer) { 'server' } else { 'workstation' }), $r.sampleStorage, $r.lateCallbacks, $r.ringUnderruns, $r.longestGapMs, $r.pauseMaxMs,
        $r.pauseP99Ms, $r.pausesOver10Ms, $r.totalPauseMs, $r.gen0, $r.gen1, $r.gen2, $(if ($r.passed) { 'pass' } else { 'DROPOUTS' }))
}
$report += ''
$report += '## Memory (peaks over the run, MB)'
$report += '| Run | Managed heap | Committed | Fragmented | LOH | LOH free inside | Gen 2 | Gen 2 free inside | Pinned | Working set | Private |'
$report += '|---|---|---|---|---|---|---|---|---|---|---|'
foreach ($r in $runs) {
    $report += ('| {0} | {1} | {2} | {3} | {4} | {5} | {6} | {7} | {8} | {9} | {10} |' -f
        $r.label, $r.heapPeakMb, $r.committedPeakMb, $r.fragmentedPeakMb, $r.lohPeakMb, $r.lohFragmentedPeakMb, $r.gen2PeakMb, $r.gen2FragmentedPeakMb, $r.pinnedPeak, $r.workingSetPeakMb, $r.privatePeakMb)
}
$report += ''
$report += '## Collections by reason (count, longest)'
foreach ($r in $runs) { $report += ('- {0}: {1}' -f $r.label, (Format-Reasons $r)) }
$report += ''
$report += 'Each configuration ran once: differences of a few milliseconds are within what separate runs of the same configuration give, and the rare events (a 30-40 ms young pause about once in ten minutes, the 1.5 s blocking generation 2 collection seen about six minutes in under Workstation GC) can be missed or hit by chance.'
$reportPath = Join-Path $OutDir 'report.md'
$report | Set-Content $reportPath

Write-Host ''
$report | ForEach-Object { Write-Host $_ }
Write-Host ''
Write-Host "Report: $reportPath"
