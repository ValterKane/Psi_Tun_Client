using System.IO;

namespace PsiTun.Services;

/// <summary>
/// Дневной файл журнала. Имя — по дате; файл создаётся сам на первой строке дня,
/// поэтому смена даты посреди работы открывает следующий файл без отдельного
/// состояния: «открытого» файла в классе нет вовсе.
///
/// Запись сериализована — строки приходят из потока таймера интерфейса, из
/// потока ядра и из фоновых задач. Отказ записи не поднимается наверх: журнал
/// не должен ронять работу, ради которой пишется.
/// </summary>
public static class LogFile
{
    private static readonly object Gate = new();

    /// <summary>
    /// Имя файла дня. Одно правило на все случаи — и на запись, и на проверку
    /// смены даты в тесте: раздвоенное правило разошлось бы молча.
    /// </summary>
    public static string FileNameFor(DateTime moment) => $"{moment:yyyy-MM-dd}.log";

    /// <summary>
    /// Признак отказа для дневного файла. Ядро помечает свои строки уровнем,
    /// приложение — словом «ошибка» или «failed». Остальное в файл не идёт:
    /// при <c>log-level: error</c> mihomo всё равно пишет пачку info при
    /// старте, а служебные строки приложения раздувают папку без пользы.
    ///
    /// Уровень <c>warning</c> считается отказом наравне с <c>error</c>: отказы
    /// соединений ядро пишет именно предупреждением (<c>dial PROXY ... connect
    /// error: context canceled</c>, <c>dial DIRECT ... i/o timeout</c>), а
    /// уровень <c>error</c> за сутки 17.10 не встретился ни разу. Без этого
    /// правила дневной файл остаётся пустым при живом отказе — ровно то, что
    /// наблюдалось 17–21.10.
    /// </summary>
    public static bool IsError(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return false;

        // Строку ядра решает её уровень. Из предупреждений в файл идёт только
        // отказ соединения: остальные (health check, ленивая проверка) файл
        // раздувают без пользы для разбора.
        if (line.Contains("level=", StringComparison.OrdinalIgnoreCase))
        {
            if (line.Contains("level=error", StringComparison.OrdinalIgnoreCase)
                || line.Contains("level=fatal", StringComparison.OrdinalIgnoreCase))
                return true;

            return line.Contains("level=warning", StringComparison.OrdinalIgnoreCase)
                && (line.Contains(" error: ", StringComparison.OrdinalIgnoreCase)
                    || line.Contains("connect error", StringComparison.OrdinalIgnoreCase));
        }

        return line.Contains("ошибка", StringComparison.OrdinalIgnoreCase)
            || line.Contains("[watchdog]", StringComparison.OrdinalIgnoreCase)
            || line.Contains("failed", StringComparison.OrdinalIgnoreCase)
            || line.Contains("exited unexpectedly", StringComparison.OrdinalIgnoreCase)
            || line.Contains("not detected", StringComparison.OrdinalIgnoreCase)
            || line.Contains("still present", StringComparison.OrdinalIgnoreCase)
            || line.Contains("did not answer", StringComparison.OrdinalIgnoreCase)
            || line.Contains("exited early", StringComparison.OrdinalIgnoreCase)
            || line.Contains("config invalid", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Дописать строку в файл дня. Момент передаётся вызывающим, а не берётся
    /// здесь: иначе смену даты нельзя проверить, не переводя часы машины.
    /// </summary>
    public static void Append(string directory, string line, DateTime moment)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(directory);
                File.AppendAllText(
                    Path.Combine(directory, FileNameFor(moment)),
                    $"{moment:HH:mm:ss.fff} {line}{Environment.NewLine}");
            }
        }
        catch { /* журнал не роняет работу */ }
    }
}
