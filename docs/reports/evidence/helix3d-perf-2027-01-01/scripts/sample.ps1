param([int]$DurationSec=80, [string]$OutDir)
$ErrorActionPreference='SilentlyContinue'
$gpu = Join-Path $OutDir 'gpu.csv'
$mem = Join-Path $OutDir 'vram.csv'
$proc = Join-Path $OutDir 'proc.csv'
"NVIDIA-SMI is a placeholder" | Out-Null
$gpuWriter = New-Object System.IO.StreamWriter($gpu)
$gpuWriter.WriteLine('utc,ts_s,gpu_util_pct,mem_used_mib,mem_total_mib,power_w,temp_c,sm_clock_mhz,mem_clock_mhz,cpu_pct')
$t0 = Get-Date
$cpuCounter = New-Object System.Diagnostics.PerformanceCounter('Processor','% Processor Time','_Total')
$null = $cpuCounter.NextValue()
$end = $t0.AddSeconds($DurationSec)
while ((Get-Date) -lt $end) {
  $line = (& 'C:\Windows\System32\nvidia-smi.exe' --query-gpu=utilization.gpu,memory.used,memory.total,power.draw,temperature.gpu,clocks.current.sm,clocks.current.memory --format=csv,noheader,nounits 2>$null) -join ' '
  $ts = ((Get-Date) - $t0).TotalSeconds
  $gpuWriter.WriteLine(("{0:o},{1:F3},{2},{3:F1}" -f (Get-Date).ToUniversalTime(), $ts, $line, $cpuCounter.NextValue()))
  $gpuWriter.Flush()
  Start-Sleep -Milliseconds 200
}
$gpuWriter.Close()
