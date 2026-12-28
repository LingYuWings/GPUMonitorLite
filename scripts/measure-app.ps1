# Sample only GPUMonitorLite. Leave the page and sampling interval unchanged during the run.
param(
    [int]$ProcessId,
    [ValidateRange(2,3600)][int]$Samples = 30,
    [ValidateRange(0,600)][int]$WarmupSeconds = 0
)
$ErrorActionPreference = 'Stop'
$targets = @(Get-Process -Name GPUMonitorLite | Where-Object { !$ProcessId -or $_.Id -eq $ProcessId })
if ($targets.Count -ne 1) { throw 'Start the app or select a single GPUMonitorLite instance with -ProcessId.' }
$app = $targets[0]
try {
    Start-Sleep -Seconds $WarmupSeconds
    $app.Refresh()
    $cpuStart = $app.TotalProcessorTime.TotalMilliseconds
    $cores = [Environment]::ProcessorCount
    $clock = [Diagnostics.Stopwatch]::StartNew()
    $gpu = [Collections.Generic.List[double]]::new()
    $ws = [Collections.Generic.List[double]]::new()
    $private = [Collections.Generic.List[double]]::new()
    $pattern = "pid_$($app.Id)_*"
    Get-Counter '\GPU Engine(*)\Utilization Percentage' -SampleInterval 1 -MaxSamples $Samples -ErrorAction SilentlyContinue |
        ForEach-Object {
            $app.Refresh()
            if ($app.HasExited) { throw 'GPUMonitorLite exited during measurement.' }
            $ws.Add($app.WorkingSet64 / 1MB)
            $private.Add($app.PrivateMemorySize64 / 1MB)
            $peak = $null
            foreach ($sample in $_.CounterSamples) {
                if ($sample.InstanceName -like $pattern -and $sample.Status -in 0,1 -and
                    ($null -eq $peak -or $sample.CookedValue -gt $peak)) { $peak = $sample.CookedValue }
            }
            if ($null -ne $peak) { $gpu.Add($peak) }
        }
    $elapsed = $clock.Elapsed.TotalMilliseconds
    if ($ws.Count -ne $Samples) { throw 'Incomplete counter trace. Check Windows GPU performance counter access.' }
    [pscustomobject]@{
        ProcessId = $app.Id
        Samples = $ws.Count
        Seconds = [math]::Round($elapsed / 1000, 2)
        CpuPct = [math]::Round(($app.TotalProcessorTime.TotalMilliseconds - $cpuStart) * 100 / ($elapsed * $cores), 3)
        GpuSamples = $gpu.Count
        GpuPct = if ($gpu.Count) { [math]::Round(($gpu | Measure-Object -Average).Average, 3) }
        WorkingSetMiB = [math]::Round(($ws | Measure-Object -Average).Average, 2)
        PeakWorkingSetMiB = [math]::Round(($ws | Measure-Object -Maximum).Maximum, 2)
        PrivateMiB = [math]::Round(($private | Measure-Object -Average).Average, 2)
        Handles = $app.HandleCount
    }
}
finally { $app.Dispose() }
