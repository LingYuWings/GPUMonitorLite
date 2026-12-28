param([string]$Dotnet = 'dotnet')
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$probe = Join-Path $root 'tools/GPUMon.Probe/bin/Release/net10.0/GPUMon.Probe.dll'
if (!(Test-Path -LiteralPath $probe)) { throw 'Build the Release solution before running this check.' }
$out = Join-Path $root ('artifacts/m1-' + (Get-Date -Format 'yyyyMMdd-HHmmss'))
New-Item -ItemType Directory -Path $out | Out-Null
Write-Output $out
$phases = Join-Path $out 'phases.jsonl'
$errors = Join-Path $out 'workload.err'
$trace = Join-Path $out 'samples.jsonl'
$worker = Start-Process -WindowStyle Hidden -PassThru -FilePath $Dotnet -ArgumentList @(
    ('"' + $probe + '"'), '--cuda-workload'
) -RedirectStandardOutput $phases -RedirectStandardError $errors
& $Dotnet $probe --windows 24 $worker.Id | Set-Content -Encoding utf8 -Path $trace
if ($LASTEXITCODE -ne 0) { throw 'Sampling failed' }
$worker.WaitForExit()
if ($worker.ExitCode -ne 0) { throw (Get-Content -Raw $errors) }
Get-Content $phases
& (Join-Path $PSScriptRoot 'summarize-m1.ps1') -Folder $out
