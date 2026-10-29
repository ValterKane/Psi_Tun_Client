using PsiTun.Models;

namespace PsiTun.Services;

/// <summary>
/// Направление правил «сначала напрямую».
///
/// Ядро не повторяет соединение другим выходом: правило выбирает один выход на
/// всё соединение, и «не прошло напрямую — повтори через узел» в нём не
/// выражается. Поэтому направление задаётся пробой прямого пути: правило лежит
/// в наборе «напрямую» или в наборе «через узел», а служба перекладывает строку
/// между ними, когда прямой путь перестаёт или начинает отвечать.
///
/// Проба идёт не своей сетью, а прямым выходом ядра (<c>GET /proxies/DIRECT/delay</c>):
/// ответ с задержкой означает достижимость, ошибка — блокировку. Ответ 404 при
/// этом считается достижимостью — проверяется связь, а не содержимое страницы.
/// </summary>
public sealed class SmartRouteService : IDisposable
{
    /// <summary>
    /// Период перепроверки. Меньше минуты смысла нет: блокировка обычно держится
    /// дольше, а каждый тик — запрос к каждому хосту с правилом.
    /// </summary>
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(60);

    private const int ProbeTimeoutMs = 5000;
    private const string DirectProxy = "DIRECT";

    private CancellationTokenSource? _cts;
    private Task? _loop;

    public Action<string>? Log { get; set; }

    public void Start()
    {
        if (_loop is not null) return;

        _cts = new CancellationTokenSource();
        _loop = Task.Run(() => RunAsync(_cts.Token));
    }

    private async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await TickAsync(ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                // Служба не роняет приложение: одна неудачная проба не повод.
                Log?.Invoke($"[smart] probe failed: {ex.Message}");
            }

            try { await Task.Delay(Interval, ct); }
            catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>
    /// Один проход по правилам. Правила читаются с диска: иначе служба держала бы
    /// свою копию и затирала правки из окна правил при сохранении.
    /// </summary>
    internal async Task TickAsync(CancellationToken ct)
    {
        var core = App.Core;
        if (core is not { IsRunning: true }) return;

        var rules = App.Rules.Load();
        var changed = false;

        foreach (var rule in rules)
        {
            if (ct.IsCancellationRequested) break;
            if (!rule.IsEnabled || rule.IsAutoLearned) continue;
            if (rule.Action != RuleAction.DirectFallback) continue;

            // Адрес для пробы строится только из домена. У ProcessName, Geosite и
            // IP-правил проверять нечего: там нет хоста, к которому можно сходить.
            if (rule.MatchType is not (RuleMatchType.Domain or RuleMatchType.DomainSuffix)) continue;

            var host = MihomoProviderWriter.NormalizeDomain(rule.Value);
            if (string.IsNullOrEmpty(host)) continue;

            bool reachable;
            try
            {
                reachable = await core.Api
                    .ProxyDelayAsync(DirectProxy, $"https://{host}/", ProbeTimeoutMs, ct) > 0;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch
            {
                // Ошибка контроллера — тот же вывод, что и отказ связи: прямого
                // пути сейчас нет, правило уходит в узел.
                reachable = false;
            }

            if (rule.ResolvedDirect == reachable) continue;

            rule.ResolvedDirect = reachable;
            changed = true;
            Log?.Invoke($"[smart] {host}: {(reachable ? "напрямую" : "через узел")}");
        }

        if (!changed) return;

        App.Rules.Save(rules);
        await App.CurrentApp().ReloadRulesAsync();
    }

    public void Dispose()
    {
        try { _cts?.Cancel(); } catch { /* служба остановлена */ }
        try { _loop?.Wait(TimeSpan.FromSeconds(3)); } catch { /* не дождались — не беда */ }

        _cts?.Dispose();
        _cts = null;
        _loop = null;
    }
}
