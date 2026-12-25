# Сколько плеер берёт у компьютера: процессор и память при анализе, игре (большое, среднее, свёрнутое окно) и на паузе.
# Процессор — в процентах одного ядра. На машине GitHub нет видеокарты: рисование окна идёт процессором, это худший случай.
# Запуск: check_load.ps1 -Exe <плеер.exe> -Music <папка> -Out <папка>
param([string]$Exe, [string]$Music, [string]$Out)
$ErrorActionPreference = "Stop"
New-Item -ItemType Directory -Force $Out | Out-Null
$Out = (Resolve-Path $Out).Path; $Music = (Resolve-Path $Music).Path; $Exe = (Resolve-Path $Exe).Path
Add-Type @"
using System; using System.Runtime.InteropServices;
public static class W2 { [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int c); }
"@
Add-Type -AssemblyName System.Windows.Forms
$rows = @(); function Say($t) { Write-Host $t; $script:rows += $t; Set-Content (Join-Path $Out "нагрузка.txt") $script:rows -Encoding utf8 }
function Measure-Load($p, $name, $seconds) {
  $p.Refresh(); $c = $p.TotalProcessorTime; $sw = [Diagnostics.Stopwatch]::StartNew()
  Start-Sleep -Seconds $seconds; $p.Refresh()
  Say ("{0}: процессор {1:0.0} % ядра, своя память {2:0} МБ, рабочая {3:0} МБ, потоков {4}" -f $name, (100 * ($p.TotalProcessorTime - $c).TotalSeconds / $sw.Elapsed.TotalSeconds), ($p.PrivateMemorySize64 / 1MB), ($p.WorkingSet64 / 1MB), $p.Threads.Count)
}
Say "Ядер: $([Environment]::ProcessorCount)"
$data = Join-Path $Out "data"; New-Item -ItemType Directory -Force $data | Out-Null; $env:DONSKIKH_DATA_DIR = $data
# Анализ: всё процессорное время до конца, как есть (без музыки).
$p = Start-Process $Exe -ArgumentList @("--import", "`"$Music`"", "--wait-analysis", "--run-seconds", "1") -PassThru; $null = $p.Handle
$sw = [Diagnostics.Stopwatch]::StartNew()
if (-not $p.WaitForExit(240000)) { Stop-Process -Id $p.Id -Force }
Say ("Импорт и анализ 8 треков: {0:0} с, процессорного времени {1:0} с" -f $sw.Elapsed.TotalSeconds, $p.TotalProcessorTime.TotalSeconds)
$db = Get-ChildItem $data -Recurse -Filter library.sqlite | Select-Object -First 1 -ExpandProperty FullName
foreach ($mode in "full", "medium", "mini") {
  python -c "import sqlite3,sys; c=sqlite3.connect(sys.argv[1]); c.execute('INSERT INTO settings(key,value) VALUES(?,?) ON CONFLICT(key) DO UPDATE SET value=excluded.value',('win.playerMode',sys.argv[2])); c.commit()" $db $mode
  $p = Start-Process $Exe -ArgumentList @("--play", "--repeat-all", "--run-seconds", "75") -PassThru; $null = $p.Handle
  Start-Sleep -Seconds 12
  Measure-Load $p "$mode, играет" 20
  if ($mode -eq "full") {
    $p.Refresh(); $h = $p.MainWindowHandle
    [W2]::ShowWindow($h, 6) | Out-Null; Start-Sleep -Seconds 2; Measure-Load $p "$mode, играет свёрнутым" 15; [W2]::ShowWindow($h, 9) | Out-Null; Start-Sleep -Seconds 1
    [System.Windows.Forms.SendKeys]::SendWait(" "); Start-Sleep -Seconds 2; Measure-Load $p "$mode, на паузе" 10
  }
  Stop-Process -Id $p.Id -Force; Start-Sleep -Seconds 1
}
Remove-Item $data -Recurse -Force -ErrorAction SilentlyContinue; $env:DONSKIKH_DATA_DIR = ""
exit 0
