using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace PsiTun.Services;

/// <summary>
/// Системный прокси Windows (WinINET): включение PAC-файла и возврат прежнего
/// состояния. Настройка живёт в ветви пользователя, прав администратора не
/// требует.
///
/// Прежний <c>AutoConfigURL</c> запоминается в собственной ветви PsiTun и
/// возвращается при отключении: перезапись чужого PAC (корпоративного или
/// оставленного другим клиентом) без возврата — потеря настройки, которую
/// пользователь не просил менять.
///
/// После правки реестра WinINET держит разобранный сценарий в памяти, поэтому
/// состояние будится двумя вызовами <c>InternetSetOption</c>: смена настроек и
/// обновление. Без них браузер продолжает работать по прежнему PAC до
/// перезапуска.
/// </summary>
public static class SystemProxy
{
    private const string InternetSettingsKey = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";
    private const string OwnKey = @"Software\PsiTun";
    private const string PreviousValue = "AutoConfigUrlBefore";
    private const string NoPrevious = "\u0000";
    private const int InternetOptionRefresh = 37;
    private const int InternetOptionSettingsChanged = 39;

    [DllImport("wininet.dll", SetLastError = true)]
    private static extern bool InternetSetOption(IntPtr hInternet, int dwOption, IntPtr lpBuffer, int dwBufferLength);

    /// <summary>Адрес PAC-файла в виде, который принимает WinINET.</summary>
    public static string FileUrl(string path) => new Uri(Path.GetFullPath(path)).AbsoluteUri;

    /// <summary>
    /// Включает PAC и снимает фиксированный прокси: при заданном
    /// <c>AutoConfigURL</c> WinINET всё равно спрашивает сценарий, но
    /// оставленный <c>ProxyEnable=1</c> путает диагностику и сторонние клиенты.
    /// </summary>
    public static void EnablePac(string pacPath) => Enable(FileUrl(pacPath));

    public static void Enable(string pacUrl)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(InternetSettingsKey, writable: true);
            if (key is null) return;

            var current = key.GetValue("AutoConfigURL") as string;
            if (!string.Equals(current, pacUrl, StringComparison.OrdinalIgnoreCase))
                SavePrevious(current);

            key.SetValue("AutoConfigURL", pacUrl, RegistryValueKind.String);
            key.SetValue("ProxyEnable", 0, RegistryValueKind.DWord);
            Notify();
        }
        catch
        {
            // Настройка системного прокси — удобство, а не условие работы:
            // отказ доступа к ветви не должен ронять подключение.
        }
    }

    /// <summary>Снимает наш PAC и возвращает тот, что стоял до подключения.</summary>
    public static void Disable()
    {
        try
        {
            // Записи нет — PAC ставил не этот запуск: трогать чужой AutoConfigURL
            // нельзя, иначе отключение стирало бы настройку, которую PsiTun
            // не менял (подключение с выключенным PAC).
            var previous = LoadPrevious();
            if (previous is null) return;

            using var key = Registry.CurrentUser.OpenSubKey(InternetSettingsKey, writable: true);
            if (key is null) return;

            if (previous == NoPrevious)
                key.DeleteValue("AutoConfigURL", throwOnMissingValue: false);
            else
                key.SetValue("AutoConfigURL", previous, RegistryValueKind.String);

            key.SetValue("ProxyEnable", 0, RegistryValueKind.DWord);
            Notify();
        }
        catch
        {
        }
        finally
        {
            ClearPrevious();
        }
    }

    private static void SavePrevious(string? current)
    {
        try
        {
            using var own = Registry.CurrentUser.CreateSubKey(OwnKey);
            own?.SetValue(PreviousValue, current ?? NoPrevious, RegistryValueKind.String);
        }
        catch
        {
        }
    }

    private static string? LoadPrevious()
    {
        try
        {
            using var own = Registry.CurrentUser.OpenSubKey(OwnKey);
            return own?.GetValue(PreviousValue) as string;
        }
        catch
        {
            return null;
        }
    }

    private static void ClearPrevious()
    {
        try
        {
            using var own = Registry.CurrentUser.OpenSubKey(OwnKey, writable: true);
            own?.DeleteValue(PreviousValue, throwOnMissingValue: false);
        }
        catch
        {
        }
    }

    private static void Notify()
    {
        InternetSetOption(IntPtr.Zero, InternetOptionSettingsChanged, IntPtr.Zero, 0);
        InternetSetOption(IntPtr.Zero, InternetOptionRefresh, IntPtr.Zero, 0);
    }
}
