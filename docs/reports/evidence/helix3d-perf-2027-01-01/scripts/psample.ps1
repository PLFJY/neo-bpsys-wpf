param([string]$Name='Helix3DBench', [int]$DurationSec=90, [string]$OutCsv)
$ErrorActionPreference='SilentlyContinue'
$w = New-Object System.IO.StreamWriter($OutCsv)
$w.WriteLine('utc,ts_s,cpu_pct,threads,working_set_mb,private_mb,handles,proc_gpu_mb')
$t0 = Get-Date; $end = $t0.AddSeconds($DurationSec)
$last = $null
$gpuCounter = $null
while ((Get-Date) -lt $end) {
  $p = Get-Process $Name -ErrorAction SilentlyContinue | Select-Object -First 1
  if ($p) {
    $now = Get-Date
    if ($last) { $dt = ($now - $last).TotalSeconds; $cpu = [math]::Round(($p.TotalProcessorTime.TotalSeconds) * 100 / $dt / [Environment]::ProcessorCount, 2) } else { $cpu = 0 }
    $last = $p.TotalProcessorTime.TotalSeconds
    $procGpu = ''
    try { $procGpu = $p.PrivateMemorySize64 } catch {}
    $w.WriteLine(("{0:o},{1:F3},{2},{3},{4:F1},{5:F1},{6}" -f $now.ToUniversalTime(), ((Get-Date)-$t0).TotalSeconds, $cpu, $p.Threads.Count, ($p.WorkingSet64/1MB), ($p.PrivateMemorySize64/1MB), $p.HandleCount))
  } else { $last = $null }
  Start-Sleep -Milliseconds 200
}
$w.Close()
