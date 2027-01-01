param([string]$OutFile = 'build/perf-helix3d/runs/threads.csv', [int]$DurationSec = 130)

$ErrorActionPreference = 'SilentlyContinue'
$sw = [System.Diagnostics.Stopwatch]::StartNew()
$prev = @{}
$writer = New-Object System.IO.StreamWriter($OutFile, $false)
$writer.WriteLine('utc,ts_s,proc_cpu_ms_per_s,threads,top_thread_id,top_thread_cpu_ms_per_s,work_points,top2_id,top2_cpu_ms_per_s,ws_mb')
$lastProc = $null
$lastT = 0.0
while ($sw.Elapsed.TotalSeconds -lt $DurationSec) {
  $p = Get-Process -Name 'Helix3DBench' -ErrorAction SilentlyContinue | Select-Object -First 1
  if ($p -ne $null) {
    $t = $sw.Elapsed.TotalSeconds
    $cpu = $p.TotalProcessorTime.TotalMilliseconds
    $rows = @()
    $workPoints = 0
    foreach ($th in $p.Threads) {
      $ct = $th.TotalProcessorTime.TotalMilliseconds
      $delta = 0.0
      if ($prev.ContainsKey($th.Id)) { $delta = $ct - $prev[$th.Id] }
      $rows += [pscustomobject]@{ Id = $th.Id; Delta = $delta; State = $th.ThreadState; Wait = $th.WaitReason; Pri = $th.CurrentPriority }
      if ($th.ThreadState -eq 'Running') { $workPoints++ }
    }
    $prev = @{}
    foreach ($th in $p.Threads) { $prev[$th.Id] = $th.TotalProcessorTime.TotalMilliseconds }
    $sorted = $rows | Sort-Object Delta -Descending
    $top = $sorted | Select-Object -First 1
    $top2 = $sorted | Select-Object -Skip 1 -First 1
    $procRate = 0.0
    if ($lastProc -ne $null -and $t -gt $lastT) { $procRate = ($cpu - $lastProc) / ($t - $lastT) }
    $lastProc = $cpu; $lastT = $t
    $ws = [math]::Round($p.WorkingSet64 / 1MB, 1)
    $writer.WriteLine(("{0:o},{1:F2},{2:F1},{3},{4},{5:F1},{6},{7},{8:F1},{9}" -f (Get-Date).ToUniversalTime(), $t, $procRate, $p.Threads.Count, $top.Id, $top.Delta, $workPoints, $top2.Id, $top2.Delta, $ws))
    $writer.Flush()
  }
  Start-Sleep -Milliseconds 500
}
$writer.Close()
