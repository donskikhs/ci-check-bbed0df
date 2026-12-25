# Проверка на настоящей Windows того, что без неё не видно (0.19.10): память при анализе, меню среднего плеера,
# ход трека в панели задач, отключение и возврат звуковой карты. Только измеряет и снимает, ничего не роняет:
# итог читает человек. Запуск: check_player.ps1 -Exe <плеер.exe> -Music <папка> -Out <папка>
param([string]$Exe, [string]$Music, [string]$Out)
$ErrorActionPreference = "Stop"
New-Item -ItemType Directory -Force $Out | Out-Null
$Out = (Resolve-Path $Out).Path; $Music = (Resolve-Path $Music).Path; $Exe = (Resolve-Path $Exe).Path
Add-Type -AssemblyName System.Windows.Forms, System.Drawing
Add-Type @"
using System; using System.Collections.Generic; using System.Runtime.InteropServices;
public static class Win {
  public delegate bool Cb(IntPtr h, IntPtr p);
  public struct R { public int L, T, Rt, B; }
  [DllImport("user32.dll")] static extern bool EnumWindows(Cb cb, IntPtr p);
  [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
  [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out R r);
  [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
  [DllImport("user32.dll")] public static extern void mouse_event(uint f, int x, int y, uint d, UIntPtr e);
  [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
  public static List<string> Of(int pid) {
    var all = new List<string>();
    EnumWindows((h, p) => { uint o; GetWindowThreadProcessId(h, out o);
      if (o == pid && IsWindowVisible(h)) { R r; GetWindowRect(h, out r); if (r.Rt - r.L > 20 && r.B - r.T > 20) all.Add(r.L + "," + r.T + "," + (r.Rt - r.L) + "," + (r.B - r.T)); }
      return true; }, IntPtr.Zero);
    return all; }
}
"@
[Win]::SetProcessDPIAware() | Out-Null
function Shot($name) {
  $b = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
  $bmp = New-Object System.Drawing.Bitmap $b.Width, $b.Height
  [System.Drawing.Graphics]::FromImage($bmp).CopyFromScreen($b.Location, [System.Drawing.Point]::Empty, $b.Size)
  $bmp.Save((Join-Path $Out "$name.png"), [System.Drawing.Imaging.ImageFormat]::Png); $bmp.Dispose()
}
function Click($x, $y, [switch]$Right) {
  [Win]::SetCursorPos($x, $y) | Out-Null; Start-Sleep -Milliseconds 250
  if ($Right) { [Win]::mouse_event(8, 0, 0, 0, [UIntPtr]::Zero); Start-Sleep -Milliseconds 60; [Win]::mouse_event(16, 0, 0, 0, [UIntPtr]::Zero) }
  else { [Win]::mouse_event(2, 0, 0, 0, [UIntPtr]::Zero); Start-Sleep -Milliseconds 60; [Win]::mouse_event(4, 0, 0, 0, [UIntPtr]::Zero) }
  Start-Sleep -Milliseconds 700
}
$report = @()
function Say($t) { Write-Host $t; $script:report += $t; Set-Content (Join-Path $Out "итог.txt") $script:report -Encoding utf8 }
function Log($data) { Get-ChildItem $data -Recurse -Filter player.log | Select-Object -First 1 -ExpandProperty FullName }

# 1. Память: анализ без музыки, затем 45 с покоя (модель должна освободиться).
$data = Join-Path $Out "data"; New-Item -ItemType Directory -Force $data | Out-Null
$env:DONSKIKH_DATA_DIR = $data
$p = Start-Process $Exe -ArgumentList @("--import", "`"$Music`"", "--wait-analysis", "--run-seconds", "45") -PassThru
$sw = [Diagnostics.Stopwatch]::StartNew(); $peakP = 0; $peakW = 0; $rows = @(); $lastP = 0; $lastW = 0
while (-not $p.HasExited -and $sw.Elapsed.TotalSeconds -lt 300) {
  $p.Refresh()
  try { $a = $p.PrivateMemorySize64 / 1MB; $w = $p.WorkingSet64 / 1MB } catch { break }
  if ($a -gt 0) { $lastP = $a; $lastW = $w; if ($a -gt $peakP) { $peakP = $a }; if ($w -gt $peakW) { $peakW = $w }; $rows += "{0:0.0};{1:0};{2:0}" -f $sw.Elapsed.TotalSeconds, $a, $w }
  Start-Sleep -Milliseconds 200
}
if (-not $p.HasExited) { Stop-Process -Id $p.Id -Force }
Set-Content (Join-Path $Out "память.csv") (@("с;своя МБ;рабочая МБ") + $rows)
Say ("Память при анализе, МБ: пик своей {0:0}, пик рабочей {1:0}; через 45 с покоя своя {2:0}, рабочая {3:0}" -f $peakP, $peakW, $lastP, $lastW)

# 2. Средний плеер: играет, меню правой кнопкой, щелчок по плееру, панель задач.
$db = Get-ChildItem $data -Recurse -Filter library.sqlite | Select-Object -First 1 -ExpandProperty FullName
python -c "import sqlite3,sys; c=sqlite3.connect(sys.argv[1]); c.execute('INSERT INTO settings(key,value) VALUES(?,?) ON CONFLICT(key) DO UPDATE SET value=excluded.value',('win.playerMode','medium')); c.commit()" $db
$p = Start-Process $Exe -ArgumentList @("--play", "--repeat-all", "--run-seconds", "60") -PassThru
Start-Sleep -Seconds 15
$w = [Win]::Of($p.Id); Say "Окна плеера: $($w -join ' | ')"
$x, $y, $wd, $ht = ($w | Sort-Object { $q = $_ -split ','; [int]$q[2] * [int]$q[3] } | Select-Object -Last 1) -split ',' | ForEach-Object { [int]$_ }
Shot "1-средний-играет"
foreach ($n in 1..3) {
  Click ($x + [int]($wd / 2)) ($y + 170) -Right
  $open = [Win]::Of($p.Id).Count; Shot "2-меню-открыто-$n"
  Click ($x + 14) ($y + 130)
  $after = [Win]::Of($p.Id).Count; Shot "3-после-щелчка-$n"
  Say "Меню, проба ${n}: окон до $($w.Count), с меню $open, после щелчка $after"
}
[System.Windows.Forms.SendKeys]::SendWait(" "); Start-Sleep -Seconds 3; Shot "4-пауза"
[System.Windows.Forms.SendKeys]::SendWait(" "); Start-Sleep -Seconds 3; Shot "5-снова-играет"

# 2а. Волна во время перехода: конец трека, наложение 3 с — снимки каждые 0,7 с.
if (-not $p.HasExited) { Stop-Process -Id $p.Id -Force; Start-Sleep -Seconds 1 }
$p = Start-Process $Exe -ArgumentList @("--play", "--automix", "crossfade", "--seek-end", "8", "--run-seconds", "14") -PassThru
Start-Sleep -Seconds 5
foreach ($n in 1..14) { Shot ("переход-{0:00}" -f $n); Start-Sleep -Milliseconds 700 }
if (-not $p.WaitForExit(30000)) { Stop-Process -Id $p.Id -Force }
$p = Start-Process $Exe -ArgumentList @("--play", "--repeat-all", "--run-seconds", "60") -PassThru
Start-Sleep -Seconds 12

# 3. Карту отключили и вернули, пока играет музыка.
$log = Log $data
# Драйвер занятой карты Windows отключать не даёт — отключается точка вывода, как в «Параметрах звука»; затем служба звука.
$point = Get-PnpDevice -Class AudioEndpoint -Status OK -ErrorAction SilentlyContinue | Where-Object { $_.InstanceId -match "0\.0\.0" } | Select-Object -First 1
$before = (Get-Content $log).Count
if ($point) {
  try {
    Say "Отключаю «$($point.FriendlyName)» $(Get-Date -Format HH:mm:ss)"; Disable-PnpDevice -InstanceId $point.InstanceId -Confirm:$false
    Start-Sleep -Seconds 8; Shot "6-карты-нет"
    Say "Возвращаю $(Get-Date -Format HH:mm:ss)"; Enable-PnpDevice -InstanceId $point.InstanceId -Confirm:$false
    Start-Sleep -Seconds 8; Shot "7-карта-вернулась"
  } catch { Say "Точку вывода отключить не вышло: $($_.Exception.Message)" }
}
Say "Служба звука перезапускается $(Get-Date -Format HH:mm:ss)"; Restart-Service Audiosrv -Force; Start-Sleep -Seconds 10
Say "Журнал после отключения:"; Get-Content $log | Select-Object -Skip $before | ForEach-Object { Say "  $_" }
if (-not $p.WaitForExit(90000)) { Stop-Process -Id $p.Id -Force; Say "Плеер не закрылся сам" } else { Say "Плеер закрылся, код $($p.ExitCode)" }
Copy-Item $log (Join-Path $Out "player.log")
Say "Опросов карт и обрывов в журнале:"
Select-String -Path $log -Pattern "Обрывы звука|События о звуковых|мало памяти|панели задач|ERROR|не отвечает" | ForEach-Object { Say "  $($_.Line)" }
Remove-Item $data -Recurse -Force -ErrorAction SilentlyContinue
$env:DONSKIKH_DATA_DIR = ""
exit 0
