using System.Text.RegularExpressions;
using PsiTun.Models;

namespace PsiTun.Services;

/// <summary>Переключает активный сервер по строке ядра <c>context canceled</c>; одна проверка за раз.</summary>
public sealed class ServerFailoverService : IDisposable
{
    public const string ProbeUrl = "https://www.gstatic.com/generate_204";
    public static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(8);

    private static readonly Regex ContextCanceledEndpoint = new(
        @"(?<addr>[^\s""']+):(?<port>\d+)\s+connect error:\s*context canceled",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly Func<IReadOnlyList<VpnServer>> _servers;
    private readonly Func<int> _selectedIndex;
    private readonly Func<MihomoApiClient?> _api;
    private readonly Action<int> _switched;
    private readonly Action<string> _log;
    private readonly CancellationTokenSource _life = new();
    private int _checking;

    public ServerFailoverService(
        Func<IReadOnlyList<VpnServer>> servers,
        Func<int> selectedIndex,
        Func<MihomoApiClient?> api,
        Action<int> switched,
        Action<string> log)
    {
        _servers = servers;
        _selectedIndex = selectedIndex;
        _api = api;
        _switched = switched;
        _log = log;
    }

    /// <summary>Извлекает адрес и порт узла из строки <c>connect error: context canceled</c>.</summary>
    public static bool TryGetContextCanceledEndpoint(string? line, out string address, out int port)
    {
        address = "";
        port = 0;
        if (string.IsNullOrEmpty(line) ||
            !line.Contains("context canceled", StringComparison.Ordinal))
            return false;

        var match = ContextCanceledEndpoint.Match(line);
        if (!match.Success) return false;

        address = match.Groups["addr"].Value;
        return int.TryParse(match.Groups["port"].Value, out port);
    }

    public static bool IsContextCanceledForServer(string? line, VpnServer? server)
    {
        if (server is null) return false;
        return TryGetContextCanceledEndpoint(line, out var address, out var port)
               && port == server.Port
               && string.Equals(address, server.Address, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Первый живой сервер в порядке подписки, кроме текущего; -1 — текущий жив или живых нет.</summary>
    public static int ChooseSwitchTarget(int currentIndex, IReadOnlyList<int> delays)
    {
        if (currentIndex >= 0 && currentIndex < delays.Count && delays[currentIndex] > 0)
            return -1;

        for (var i = 0; i < delays.Count; i++)
            if (i != currentIndex && delays[i] > 0)
                return i;

        return -1;
    }

    /// <summary>Точка входа из потока журнала ядра.</summary>
    public void OnLogLine(string? line)
    {
        if (Volatile.Read(ref _checking) != 0) return;

        var servers = _servers();
        var index = _selectedIndex();
        if (index < 0 || index >= servers.Count) return;
        if (!IsContextCanceledForServer(line, servers[index])) return;
        if (Interlocked.CompareExchange(ref _checking, 1, 0) != 0) return;

        var current = servers[index];
        Log($"[failover] context canceled на {current.Name} ({current.Address}:{current.Port}) — проверяю серверы");
        _ = Task.Run(() => CheckAsync(index, servers));
    }

    private async Task CheckAsync(int currentIndex, IReadOnlyList<VpnServer> servers)
    {
        try
        {
            var api = _api();
            if (api is null) return;

            var names = MihomoProviderWriter.ProxyNames(servers);
            var probes = new Task<int>[servers.Count];
            for (var i = 0; i < servers.Count; i++)
                probes[i] = ProbeAsync(api, names[i], _life.Token);

            var delays = await Task.WhenAll(probes).ConfigureAwait(false);
            if (_selectedIndex() != currentIndex) return;

            var currentName = servers[currentIndex].Name;
            if (delays[currentIndex] > 0)
            {
                Log($"[failover] {currentName} прошёл проверку ({delays[currentIndex]} мс) — остаюсь на нём");
                return;
            }

            var target = ChooseSwitchTarget(currentIndex, delays);
            if (target < 0)
            {
                Log("[failover] ни один сервер не прошёл проверку — переключения нет");
                return;
            }

            // Ядро могло смениться, пока шла проверка.
            if (!ReferenceEquals(_api(), api)) return;

            await ServerSelection.SelectProxyGroupsAsync(
                api, servers, target, _life.Token).ConfigureAwait(false);

            Log($"[failover] {currentName} не прошёл проверку; переключаюсь на {servers[target].Name} ({delays[target]} мс)");
            _switched(target);
        }
        catch (OperationCanceledException) when (_life.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Log($"[failover] проверка не выполнена: {ex.Message}");
        }
        finally
        {
            Interlocked.Exchange(ref _checking, 0);
        }
    }

    private static async Task<int> ProbeAsync(
        MihomoApiClient api, string name, CancellationToken ct)
    {
        try
        {
            return await api.ProviderProxyDelayAsync(
                MihomoConfigGenerator.ServersProvider, name, ProbeUrl,
                (int)ProbeTimeout.TotalMilliseconds, ct).ConfigureAwait(false);
        }
        catch (Exception)
        {
            return 0;
        }
    }

    private void Log(string line)
    {
        try { _log(line); } catch { }
    }

    public void Dispose() => _life.Cancel();
}
