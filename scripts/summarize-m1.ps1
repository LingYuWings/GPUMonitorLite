param([Parameter(Mandatory)][string]$Folder)
$ErrorActionPreference = 'Stop'
$stages = @(Get-Content (Join-Path $Folder 'phases.jsonl') | ConvertFrom-Json)
$samples = @(Get-Content (Join-Path $Folder 'samples.jsonl') | ConvertFrom-Json)
if ($stages.Count -ne 6 -or $samples.Count -ne 24) { throw 'Incomplete M1 trace' }
$worker = $stages[0]
function ConvertTo-MiB($Value) {
    if ($null -ne $Value) { [math]::Round($Value / 1MB, 3) }
}
$seen = @{}
$report = foreach ($s in $samples) {
    $phase = $stages | Where-Object { [datetimeoffset]$_.utc -le [datetimeoffset]$s.utc } | Select-Object -Last 1
    $nodes = @($s.nodes | Where-Object {
        $_.key.Luid -eq $worker.luid -and ($worker.mask -band (1 -shl $_.key.Physical))
    })
    if ($nodes.Count -ne 1) { throw 'CUDA to PDH node mapping is not unique' }
    $node = $nodes[0]
    $row = $s.processes | Where-Object {
        $_.Pid -eq $worker.pid -and $_.Device.Luid -eq $worker.luid -and $_.Device.Physical -eq $node.key.Physical
    }
    $fresh = foreach ($a in $node.card.Activity) {
        if ($a.Pid -eq $worker.pid -and !$seen.ContainsKey($a.TimestampUs)) {
            $seen[$a.TimestampUs] = $true
            $a
        }
    }
    $lastActivity = $fresh | Sort-Object TimestampUs | Select-Object -Last 1
    [pscustomobject]@{
        Utc = ([datetimeoffset]$s.utc).ToUniversalTime().ToString('o')
        Phase = $phase.phase
        Pid = $row.Pid
        DedicatedMiB = ConvertTo-MiB $row.Dedicated
        SharedMiB = ConvertTo-MiB $row.Shared
        Engine = $row.Busiest
        BusyPct = if ($null -ne $row.Busy) { [math]::Round($row.Busy, 3) }
        ComputePct = $row.Compute
        SmPct = $lastActivity.SmPercent
        SmTimestampUs = $lastActivity.TimestampUs
        AdapterPct = $node.busy
        NvmlPct = $node.card.GpuPercent
        TempC = $node.card.TemperatureC
        PdhErrors = $s.Errors.Count
    }
}
$report | Export-Csv (Join-Path $Folder 'summary.csv') -NoTypeInformation -Encoding utf8
$report | Format-Table Phase,Pid,DedicatedMiB,SharedMiB,Engine,BusyPct,ComputePct,SmPct,TempC,PdhErrors
if ($report.PdhErrors -gt 0) { throw 'PDH reported sampling errors' }
if (!($report | Where-Object { $_.Phase -eq 'compute' -and $_.BusyPct -gt 0 })) { throw 'No process activity' }
if (!($report | Where-Object { $_.Phase -eq 'exit' -and $null -eq $_.Pid })) { throw 'Process exit not observed' }
