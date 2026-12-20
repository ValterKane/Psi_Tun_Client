using System.Net.Http;
using PsiTun.Models;

namespace PsiTun.Services;

/// <summary>Выбирает узел в группах PROXY и FORCE: они независимы.</summary>
public static class ServerSelection
{
    public static async Task SelectProxyGroupsAsync(
        MihomoApiClient api, IReadOnlyList<VpnServer> servers, int index, CancellationToken ct)
    {
        if (index < 0 || index >= servers.Count)
            throw new ArgumentOutOfRangeException(nameof(index));

        var name = MihomoProviderWriter.ProxyNames(servers)[index];
        await api.SelectProxyAsync(MihomoConfigGenerator.ProxyGroup, name, ct).ConfigureAwait(false);
        await api.SelectProxyAsync(MihomoConfigGenerator.ForceGroup, name, ct).ConfigureAwait(false);
    }

    /// <summary>Повторяет выбор до загрузки узлов провайдера: до неё PUT возвращает 400 «proxy not exist».</summary>
    public static async Task SelectProxyGroupsWithRetryAsync(
        MihomoApiClient api, IReadOnlyList<VpnServer> servers, int index, CancellationToken ct,
        int attempts = 20, TimeSpan? delay = null)
    {
        Exception? last = null;
        for (var attempt = 0; attempt < Math.Max(1, attempts); attempt++)
        {
            try
            {
                await SelectProxyGroupsAsync(api, servers, index, ct).ConfigureAwait(false);
                return;
            }
            catch (HttpRequestException ex)
            {
                last = ex;
            }

            if (attempt + 1 < attempts)
                await Task.Delay(delay ?? TimeSpan.FromMilliseconds(250), ct).ConfigureAwait(false);
        }

        throw last ?? new InvalidOperationException("proxy group selection failed");
    }
}
