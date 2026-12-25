# Проверка панели Windows «Сейчас играет» (SMTC) и глобальной горячей клавиши — на работающем плеере.
# Запуск: powershell (Windows PowerShell 5.1 — в нём доступен WinRT) после старта плеера с --play.
$ErrorActionPreference = "Stop"
Add-Type -AssemblyName System.Runtime.WindowsRuntime
$asTask = ([System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object {
    $_.Name -eq 'AsTask' -and $_.GetParameters().Count -eq 1 -and $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncOperation`1' })[0]
function Await($op, [Type]$type) {
    $task = $asTask.MakeGenericMethod($type).Invoke($null, @($op)); $task.Wait(-1) | Out-Null; $task.Result
}
[Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager, Windows.Media.Control, ContentType = WindowsRuntime] | Out-Null
$manager = Await ([Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager]::RequestAsync()) ([Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager])
$found = $false
foreach ($s in $manager.GetSessions()) {
    $props = Await ($s.TryGetMediaPropertiesAsync()) ([Windows.Media.Control.GlobalSystemMediaTransportControlsSessionMediaProperties])
    $status = $s.GetPlaybackInfo().PlaybackStatus
    Write-Host "SMTC: приложение $($s.SourceAppUserModelId) — «$($props.Title)», $($props.Artist), состояние $status"
    if ($props.Title -like "*part*" -or $props.Title -like "*01*") { $found = $true }
}
if (-not $found) { Write-Host "SMTC: сеанс плеера не найден" } else { Write-Host "SMTC: плеер виден в панели «Сейчас играет»" }

# Глобальная горячая клавиша Ctrl+Alt+Пробел (пауза), нажатая «на клавиатуре» системы.
Add-Type @"
using System; using System.Runtime.InteropServices;
public static class Keys {
  [DllImport("user32.dll")] public static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
  public static void CtrlAltSpace() {
    keybd_event(0x11,0,0,UIntPtr.Zero); keybd_event(0x12,0,0,UIntPtr.Zero); keybd_event(0x20,0,0,UIntPtr.Zero);
    keybd_event(0x20,0,2,UIntPtr.Zero); keybd_event(0x12,0,2,UIntPtr.Zero); keybd_event(0x11,0,2,UIntPtr.Zero);
  }
}
"@
[Keys]::CtrlAltSpace()
Write-Host "Нажато Ctrl+Alt+Пробел"
