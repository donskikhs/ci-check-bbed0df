using System.Runtime.Versioning;
using Donskikh.Core;
using NAudio.CoreAudioApi;

namespace Donskikh.Audio;

/// <summary>
/// Windows сама говорит, что со звуковыми картами что-то стало другим. Раньше плеер каждые 2 с опрашивал все карты вместе с
/// форматами — даже пока играла музыка; у тестера с USB-картой такой опрос занимал до 6,7 с (отчёт fdbe48).
/// </summary>
internal static class DeviceEvents
{
    /// <summary>Начать слушать; <paramref name="changed"/> приходит из потока Windows и должен вернуться сразу. null — событий нет.</summary>
    public static IDisposable? Listen(Action changed) => OperatingSystem.IsWindows() ? ListenOnWindows(changed) : null;

    [SupportedOSPlatform("windows")]
    private static IDisposable? ListenOnWindows(Action changed)
    {
        MMDeviceEnumerator? devices = null;
        try
        {
            devices = new MMDeviceEnumerator();
            var client = devices.CreateNotificationClient(useSynchronizationContext: false);
            client.DeviceAdded += (_, _) => changed();
            client.DeviceRemoved += (_, _) => changed();
            client.DeviceStateChanged += (_, _) => changed();
            client.DefaultDeviceChanged += (_, _) => changed();
            client.PropertyValueChanged += (_, e) => { if (Matters(e.PropertyKey.formatId, e.PropertyKey.propertyId)) changed(); };
            return new Subscription(client, devices);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"События о звуковых картах недоступны — опрос раз в 2 с: {ex.Message}");
            devices?.Dispose();
            return null;
        }
    }

    private static readonly Guid DeviceFormat = new("f19f064d-082c-4e27-bc73-6882a1bb8e4c"), Name = new("a45c254e-df1c-4efd-8020-67d146a850e0");

    /// <summary>Свойства меняются часто (громкость тоже свойство) — важны только формат карты и её имя.</summary>
    internal static bool Matters(Guid format, int id) => format == DeviceFormat && id == 0 || format == Name && id is 2 or 14;

    [SupportedOSPlatform("windows")]
    private sealed class Subscription(IDisposable client, IDisposable devices) : IDisposable
    {
        public void Dispose()
        {
            client.Dispose();
            devices.Dispose();
        }
    }
}
