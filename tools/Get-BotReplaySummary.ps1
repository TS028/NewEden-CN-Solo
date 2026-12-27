#Requires -Version 7.0
<#
.SYNOPSIS
Summarize completed ReplaySustainedBotThroughput JSON reports without exporting identifiers or local paths.
.EXAMPLE
./tools/Get-BotReplaySummary.ps1 -Report ./artifacts/500/throughput-4-False-1.json,./artifacts/1000/throughput-4-False-1.json
#>
[CmdletBinding()]
param([Parameter(Mandatory)][string[]] $Report)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Get-ReplayPercentile([double[]] $Values, [double] $Fraction) {
    if ($null -eq $Values -or !$Values.Count) { return $null }
    $ordered = @($Values | Sort-Object)
    if ($Fraction -eq 0.5 -and $ordered.Count % 2 -eq 0) {
        $middle = [int]($ordered.Count / 2)
        return [Math]::Round(($ordered[$middle - 1] + $ordered[$middle]) / 2, 2)
    }
    [Math]::Round($ordered[[int][Math]::Ceiling($Fraction * $ordered.Count) - 1], 2)
}

function Get-PhaseMilliseconds($Checkpoints, [string] $Phase) {
    foreach ($item in $Checkpoints) {
        [TimeSpan]::Parse($item.$Phase, [Globalization.CultureInfo]::InvariantCulture).TotalMilliseconds
    }
}

foreach ($file in $Report) {
    $run = Get-Content -LiteralPath $file -Raw -Encoding utf8 | ConvertFrom-Json
    if (!$run.PSObject.Properties['Samples'] -or !$run.PSObject.Properties['Requests']) {
        throw 'Use a full throughput report, not the admission, SQL, or configuration file.'
    }
    $samples = @($run.Samples)
    if ($samples.Count -eq 0 -or $samples[-1].Seconds -lt $run.seconds -or $run.seconds -le $run.WarmupSeconds) {
        throw 'Expected a completed throughput replay longer than the warmup.'
    }
    if ($run.Requests.Count -ne $run.seconds * $run.observers) {
        throw 'The replay did not capture all scheduled requests.'
    }
    $warm = @($samples | Where-Object Seconds -gt $run.WarmupSeconds)
    $requests = @($run.Requests | Where-Object ArrivalSecond -gt $run.WarmupSeconds)
    $frames = @($requests | Where-Object { $_.Result.Operation -eq 'frame' } | ForEach-Object Total)
    $market = @($requests | Where-Object { $_.Result.Operation -eq 'GetRegionBest' } | ForEach-Object Total)
    $saves = @($run.TimedCheckpoints)
    $elapsed = $samples[-1].Seconds
    $holds = @(
        foreach ($event in $run.Ownership) {
            $at = ($event.AcquiredAt - $run.MeasurementTimestamp) / $run.TimestampFrequency
            if ($event.Operation -eq 'traffic maintenance' -and $at -ge 0 -and $at -le $elapsed) {
                [TimeSpan]::Parse($event.Hold, [Globalization.CultureInfo]::InvariantCulture).TotalMilliseconds
            }
        }
    )
    [pscustomobject][ordered]@{
        Cap = $run.Configuration.ActivePilotCap
        MinScheduled = $run.MinimumScheduled
        AdmissionSeconds = if ($null -ne $run.Admission) { [Math]::Round($run.AdmissionMilliseconds / 1000, 2) }
        MeasuredSeconds = [Math]::Round($elapsed, 2)
        Observers = $run.observers
        Actions = $run.CompletedDuringReplay
        Advanced = if ($null -ne $run.JobProgress) { $run.JobProgress.Advanced }
        UnchangedDue = if ($null -ne $run.JobProgress) { $run.JobProgress.UnchangedDue }
        Missing = if ($null -ne $run.JobProgress) { $run.JobProgress.Missing }
        ActionsPerSecond = [Math]::Round($run.CompletedDuringReplay / $elapsed, 1)
        MiningCollections = $run.PaidCollectionsDuringReplay
        Deliveries = $run.ProductiveWork.Deliveries
        ReturnedSorties = $run.ProductiveWork.ReturnedSorties
        FailedActions = $samples[-1].Failures
        ProcessorCount = $run.Configuration.ProcessorCount
        MeanCpuPercent = [Math]::Round($run.CpuMilliseconds / (10 * $elapsed * $run.Configuration.ProcessorCount), 2)
        PeakSampledMiB = [Math]::Round(($samples.WorkingSetBytes | Measure-Object -Maximum).Maximum / 1MB, 1)
        AllocatedMiBPerSecond = [Math]::Round($run.AllocatedBytes / 1MB / $elapsed, 2)
        MaxRecordedTrafficHoldMs = Get-ReplayPercentile $holds 1
        BudgetOverrunsBetweenSamples = $samples[-1].Runtime.BudgetOverruns - $samples[0].Runtime.BudgetOverruns
        GcPauseMs = [Math]::Round($samples[-1].GcPauseMilliseconds, 1)
        WarmupSeconds = $run.WarmupSeconds
        WarmMaxDue = ($warm.DueJobs | Measure-Object -Maximum).Maximum
        WarmDelayP95Ms = Get-ReplayPercentile $warm.OldestMilliseconds 0.95
        WarmDelayMaxMs = Get-ReplayPercentile $warm.OldestMilliseconds 1
        WarmFrames = $frames.Count
        WarmFrameP95Ms = Get-ReplayPercentile $frames 0.95
        WarmFrameP99Ms = Get-ReplayPercentile $frames 0.99
        WarmMarketRequests = $market.Count
        WarmMarketP95Ms = Get-ReplayPercentile $market 0.95
        WarmMarketP99Ms = Get-ReplayPercentile $market 0.99
        WarmRequestMaxMs = Get-ReplayPercentile $requests.Total 1
        CheckpointSeconds = $run.CheckpointSeconds
        TimedSaves = $saves.Count
        CaptureMedianMs = Get-ReplayPercentile @(Get-PhaseMilliseconds $saves Capture) 0.5
        CopyMedianMs = Get-ReplayPercentile @(Get-PhaseMilliseconds $saves Copy) 0.5
        ProjectionMedianMs = Get-ReplayPercentile @(Get-PhaseMilliseconds $saves Projection) 0.5
        WriteMedianMs = Get-ReplayPercentile @(Get-PhaseMilliseconds $saves Write) 0.5
        MaxCopyPauseMs = Get-ReplayPercentile @(Get-PhaseMilliseconds $saves MaximumCopyPause) 1
    }
}
