using System.Text;
using PsiTun.Models;

namespace PsiTun.Services;

/// <summary>
/// Строит PAC-файл для системного прокси. Файл отвечает на один вопрос: какое
/// имя браузер отдаёт локальному ядру, а какое открывает сам.
///
/// Умолчание — ядро. Без TUN ядро видит только то, что ему передал браузер,
/// поэтому обратное умолчание (напрямую) выпустило бы мимо него заблокированные
/// адреса: их перечень живёт в наборах geosite и в PAC не переносится — только
/// в категории <c>RU-BLOCKED</c> 73 607 записей, и построчный перебор такого
/// списка в JScript на каждый запрос недопустим по времени.
///
/// Исключение — правила пользователя с действием «напрямую»: их имя и есть
/// единственное, что PAC способен выразить без обращения к геоданным.
/// Остальные действия (прокси, блок, «сначала напрямую») остаются ядру: оно
/// применяет их своим набором правил, включая отказ.
///
/// Синтаксис — ES3/ES5: PAC исполняется в JScript WinINET, где нет <c>let</c>,
/// <c>const</c>, стрелочных функций и <c>Array.prototype.includes</c>.
/// </summary>
public static class PacGenerator
{
    /// <summary>Разобранные прямые исключения: то, что PAC умеет проверить сам.</summary>
    public readonly record struct Bypass(
        IReadOnlyList<string> Exact,
        IReadOnlyList<string> Suffix,
        IReadOnlyList<string> Keyword,
        IReadOnlyList<string> Regex);

    /// <summary>
    /// Отбирает правила, дающие прямое соединение. Значение приводится тем же
    /// <see cref="MihomoProviderWriter.NormalizeDomain"/>, что и для ядра: поле
    /// в интерфейсе принимает полный адрес, а PAC сравнивает имя дословно.
    /// </summary>
    public static Bypass Collect(IReadOnlyList<RoutingRule> rules)
    {
        var exact = new List<string>();
        var suffix = new List<string>();
        var keyword = new List<string>();
        var regex = new List<string>();

        foreach (var rule in rules)
        {
            if (!rule.IsEnabled) continue;
            if (rule.Action != RuleAction.Direct) continue;
            if (string.IsNullOrWhiteSpace(rule.Value)) continue;

            switch (rule.MatchType)
            {
                case RuleMatchType.Domain:
                    Add(exact, MihomoProviderWriter.NormalizeDomain(rule.Value));
                    break;
                case RuleMatchType.DomainSuffix:
                    Add(suffix, MihomoProviderWriter.NormalizeDomain(rule.Value));
                    break;
                case RuleMatchType.DomainKeyword:
                    Add(keyword, MihomoProviderWriter.NormalizeDomain(rule.Value));
                    break;
                case RuleMatchType.DomainRegex:
                    Add(regex, rule.Value.Trim());
                    break;
            }
        }

        return new Bypass(exact, suffix, keyword, regex);
    }

    private static void Add(List<string> target, string? value)
    {
        if (string.IsNullOrEmpty(value)) return;
        if (!target.Contains(value, StringComparer.Ordinal)) target.Add(value);
    }

    /// <summary>
    /// Текст PAC. <paramref name="generatedAt"/> попадает в шапку: по ней видно,
    /// от какой версии правил файл лежит на диске.
    /// </summary>
    public static string Build(
        IReadOnlyList<RoutingRule> rules, string proxyHost, int proxyPort, DateTime generatedAt)
    {
        var bypass = Collect(rules);
        var text = new StringBuilder();

        text.AppendLine("// PsiTun PAC, built " + generatedAt.ToString("yyyy-MM-dd HH:mm:ss") + ".");
        text.AppendLine("// Bypass entries: " + (bypass.Exact.Count + bypass.Suffix.Count +
                                              bypass.Keyword.Count + bypass.Regex.Count) + ".");
        text.AppendLine("// Default is the local core: it applies the remaining routing rules.");
        // Текст держится в ASCII: PAC читает JScript WinINET, и встроенная
        // кириллица в нём зависит от того, как угадана кодировка файла. Русские
        // пояснения живут здесь, в коде, а не в сценарии.
        text.AppendLine("var PROXY = \"PROXY " + proxyHost + ":" + proxyPort + "\";");
        text.AppendLine("var EXACT = [" + Join(bypass.Exact) + "];");
        text.AppendLine("var SUFFIX = [" + Join(bypass.Suffix) + "];");
        text.AppendLine("var KEYWORD = [" + Join(bypass.Keyword) + "];");
        text.AppendLine("var REGEX = [" + Join(bypass.Regex) + "];");
        text.AppendLine();
        text.AppendLine("function endsWithSuffix(host, suffix) {");
        text.AppendLine("    if (host === suffix) return true;");
        text.AppendLine("    if (host.length <= suffix.length) return false;");
        text.AppendLine("    return host.substring(host.length - suffix.length - 1) === \".\" + suffix;");
        text.AppendLine("}");
        text.AppendLine();
        text.AppendLine("function FindProxyForURL(url, host) {");
        text.AppendLine("    host = host.toLowerCase();");
        text.AppendLine("    var i;");
        text.AppendLine("    if (host === \"localhost\" || host === \"127.0.0.1\" || host === \"[::1]\") return \"DIRECT\";");
        text.AppendLine("    if (host.indexOf(\".\") === -1) return \"DIRECT\";");
        text.AppendLine("    for (i = 0; i < EXACT.length; i++) {");
        text.AppendLine("        if (host === EXACT[i]) return \"DIRECT\";");
        text.AppendLine("    }");
        text.AppendLine("    for (i = 0; i < SUFFIX.length; i++) {");
        text.AppendLine("        if (endsWithSuffix(host, SUFFIX[i])) return \"DIRECT\";");
        text.AppendLine("    }");
        text.AppendLine("    for (i = 0; i < KEYWORD.length; i++) {");
        text.AppendLine("        if (host.indexOf(KEYWORD[i]) !== -1) return \"DIRECT\";");
        text.AppendLine("    }");
        text.AppendLine("    for (i = 0; i < REGEX.length; i++) {");
        text.AppendLine("        try { if (new RegExp(REGEX[i]).test(host)) return \"DIRECT\"; } catch (e) { }");
        text.AppendLine("    }");
        text.AppendLine("    return PROXY;");
        text.AppendLine("}");

        return text.ToString();
    }

    private static string Join(IReadOnlyList<string> values) =>
        string.Join(", ", values.Select(v => "\"" + Escape(v) + "\""));

    /// <summary>Экранирование для строкового литерала JScript.</summary>
    private static string Escape(string value)
    {
        var result = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
            switch (ch)
            {
                case '\\': result.Append("\\\\"); break;
                case '"': result.Append("\\\""); break;
                case '\r':
                case '\n':
                case '\t': result.Append(' '); break;
                default:
                    if (!char.IsControl(ch)) result.Append(ch);
                    break;
            }
        }

        return result.ToString();
    }
}
