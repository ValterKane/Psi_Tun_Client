using System.Diagnostics;
using System.IO;

namespace PsiTun.Services;

/// <summary>
/// Один запущенный процесс, каким его показывает окно выбора. Имя несёт
/// расширение: правила mihomo <c>PROCESS-NAME</c> сравнивают файл целиком
/// (<c>Discord.exe</c>), а <see cref="Process.ProcessName"/> его отбрасывает.
/// </summary>
public sealed record ProcessSnapshot(
    string Name,
    string? Path,
    int SessionId,
    int Pid,
    long WorkingSetBytes,
    string? Description);

/// <summary>
/// Отбор процессов для правила <c>ProcessName</c>. Службы живут в сеансе 0 и в
/// список не идут: правило для службы бессмысленно, а строк в окне она даёт
/// сотни. Каталог Windows исключается целиком — оттуда приходят системные
/// утилиты, в правилах они не нужны.
/// </summary>
public static class ProcessCatalog
{
    /// <summary>
    /// Путь внутри каталога Windows. Пустой путь системным не считается:
    /// у процессов с повышенными правами он не читается, и отбросить их
    /// значило бы потерять половину списка.
    /// </summary>
    public static bool IsSystemPath(string? path, string? windowsDirectory)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        if (string.IsNullOrWhiteSpace(windowsDirectory)) return false;

        var root = windowsDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            return true;

        var dir = Path.GetDirectoryName(path);
        return dir is not null && string.Equals(dir, root, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Процесс попадает в список, если у него есть сеанс пользователя и файл
    /// лежит вне каталога Windows. <c>Pid &lt;= 4</c> — Idle и System.
    /// </summary>
    public static bool IsUserProcess(ProcessSnapshot process, string? windowsDirectory) =>
        process.Pid > 4
        && process.SessionId > 0
        && !string.IsNullOrWhiteSpace(process.Name)
        && !IsSystemPath(process.Path, windowsDirectory);

    /// <summary>
    /// Одна строка на имя файла: у браузера десятки процессов, и выбирать
    /// каждый по отдельности незачем. Остаётся экземпляр с наибольшим рабочим
    /// набором, порядок — по имени.
    /// </summary>
    public static List<ProcessSnapshot> Normalize(
        IEnumerable<ProcessSnapshot> raw, string? windowsDirectory)
    {
        var byName = new Dictionary<string, ProcessSnapshot>(StringComparer.OrdinalIgnoreCase);

        foreach (var process in raw)
        {
            if (!IsUserProcess(process, windowsDirectory)) continue;

            if (!byName.TryGetValue(process.Name, out var current)
                || process.WorkingSetBytes > current.WorkingSetBytes)
            {
                byName[process.Name] = process;
            }
        }

        return byName.Values
            .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>Снимок живой системы. Чтение пути может отказать — тогда путь пуст.</summary>
    public static List<ProcessSnapshot> Snapshot()
    {
        var raw = new List<ProcessSnapshot>();
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);

        foreach (var process in Process.GetProcesses())
        {
            try
            {
                string? path = null;
                try { path = process.MainModule?.FileName; } catch { /* повышенные права */ }

                raw.Add(new ProcessSnapshot(
                    process.ProcessName + ".exe",
                    path,
                    process.SessionId,
                    process.Id,
                    process.WorkingSet64,
                    Describe(path)));
            }
            catch
            {
                // Процесс завершился между перечислением и чтением — пропуск.
            }
            finally
            {
                process.Dispose();
            }
        }

        return Normalize(raw, windows);
    }

    /// <summary>Издатель из свойств файла: пользователю проще узнать «Google Chrome».</summary>
    private static string Describe(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return "";

        try
        {
            var info = FileVersionInfo.GetVersionInfo(path);
            return string.IsNullOrWhiteSpace(info.FileDescription)
                ? (info.CompanyName ?? "")
                : info.FileDescription!;
        }
        catch
        {
            return "";
        }
    }
}
