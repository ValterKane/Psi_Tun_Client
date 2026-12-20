using System.IO;

namespace PsiTun.Services;

/// <summary>Дневной файл журнала: имя по дате, запись сериализована.</summary>
public static class LogFile
{
    private static readonly object Gate = new();

    /// <summary>Имя файла дня.</summary>
    public static string FileNameFor(DateTime moment) => $"{moment:yyyy-MM-dd}.log";

    /// <summary>Признак отказа для дневного файла: error/fatal, warning с отказом соединения, ошибки приложения.</summary>
    public static bool IsError(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return false;

        // Из предупреждений ядра в файл идёт только отказ соединения.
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
            || line.Contains("[failover]", StringComparison.OrdinalIgnoreCase)
            || line.Contains("failed", StringComparison.OrdinalIgnoreCase)
            || line.Contains("exited unexpectedly", StringComparison.OrdinalIgnoreCase)
            || line.Contains("not detected", StringComparison.OrdinalIgnoreCase)
            || line.Contains("still present", StringComparison.OrdinalIgnoreCase)
            || line.Contains("did not answer", StringComparison.OrdinalIgnoreCase)
            || line.Contains("exited early", StringComparison.OrdinalIgnoreCase)
            || line.Contains("config invalid", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Дописывает строку в файл дня; момент передаётся вызывающим.</summary>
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
