using System.IO;
using System.Net;
using System.Net.Sockets;
using PsiTun.Models.Mihomo;
using YamlDotNet.Serialization;

namespace PsiTun.Services;

/// <summary>
/// Строит каркас mihomo config.yaml: TUN, DNS, группы, провайдеры, статические
/// правила. Смена сервера и правка правил каркас не трогают — они применяются
/// через REST к внешнему контроллеру (MihomoApiClient). Каркас перегенерируется
/// только при изменении DNS/TUN/портов, и тогда ядро перезапускается.
/// </summary>
public static class MihomoConfigGenerator
{
    public const int ControllerPort = 10812;

    public const string ProxyGroup = "PROXY";
    public const string ForceGroup = "FORCE";

    /// <summary>
    /// Группа жёсткого DNS-пути. `select` без выбранного узла оставляет резолв
    /// заблокированных без выхода; `fallback` сам берёт живой узел.
    /// </summary>
    public const string DnsProxyGroup = "DNS-PROXY";
    public const string ServersProvider = "psi-servers";

    // Правила разложены по наборам по числу политик: политику несёт строка
    // RULE-SET каркаса, строка внутри classical-набора её не задаёт. Проверено
    // прогоном v1.19.32: `DOMAIN-SUFFIX,x,FORCE` в payload применяется как
    // PROXY набора, `...,DIRECT` и `...,REJECT` — так же.
    public const string RejectRulesProvider = "psi-reject";
    public const string AutoRulesProvider = "psi-auto";
    public const string ForceRulesProvider = "psi-force";
    public const string UserRulesProvider = "psi-user";
    public const string DirectRulesProvider = "psi-direct";

    // Направление правила, которое выбирает проба прямого пути. Наборов два:
    // политику несёт строка RULE-SET, поэтому «напрямую» и «через узел» — это
    // разные файлы, между которыми правило переезжает целиком.
    public const string SmartDirectProvider = "psi-smart-direct";
    public const string SmartProxyProvider = "psi-smart-proxy";

    /// <summary>
    /// Резолверы прямого пути — обычный UDP. Отвечают за десятки миллисекунд и
    /// не ходят через узел: именно они обслуживают домены, которые и так уходят
    /// напрямую.
    /// </summary>
    private static List<string> DirectDns => ["77.88.8.8", "8.8.8.8"];

    /// <summary>
    /// Резолверы через узел для доменов, которые правила уводят в прокси. Два
    /// адреса — резерв: ядро опрашивает список и берёт первый ответ.
    ///
    /// Третий, <c>tls://1.1.1.1</c>, идёт минуя узел и нужен только на случай,
    /// когда узел мёртв: без него резолв проксируемых имён не работает вовсе.
    /// Замер 30.10.2026 на конфигурации клиента с заведомо мёртвым узлом:
    /// `www.youtube.com` — отказ 500 через 5040 мс, тогда как прямые имена
    /// (`ya.ru`, `client.wns.windows.com`) отвечали за 1–40 мс. С живым узлом
    /// имя резолвится через DoH за 110 мс, то есть DoT остаётся резервом.
    /// </summary>
    private static List<string> TunnelDns =>
    [
        $"https://1.1.1.1/dns-query#{DnsProxyGroup}",
        $"https://8.8.8.8/dns-query#{DnsProxyGroup}",
        "tls://1.1.1.1",
    ];

    // Naming convention НЕ используется: он применяется и к алиасам, превращая
    // "socks-port" в "socksPort". Все ключи заданы алиасами в модели.
    private static readonly ISerializer Serializer = new SerializerBuilder()
        .ConfigureDefaultValuesHandling(DefaultValuesHandling.OmitNull)
        .Build();

    public static string Generate(
        SettingsService settings, string controllerSecret, IEnumerable<string>? serverAddresses = null)
        => Serializer.Serialize(Build(settings, controllerSecret, serverAddresses));

    internal static MihomoConfig Build(
        SettingsService s, string secret, IEnumerable<string>? serverAddresses = null) => new()
    {
        SocksPort = s.SocksPort,
        HttpPort = s.HttpPort,
        ExternalController = $"127.0.0.1:{ControllerPort}",
        Secret = secret,
        AllowLan = false,
        // IPv6 у машины нет: попытка соединения по AAAA-адресу падает с
        // WSAEADDRNOTAVAIL. Ключ выключает семейство на уровне ядра, чем
        // dns.ipv6 не располагает.
        Ipv6 = false,
        Tun = new MihomoTun
        {
            Enable = s.UseTun,
            Device = s.TunName,
            Stack = s.TunStack,
            Mtu = s.TunMtu,
            AutoRoute = s.AutoRoute,
            StrictRoute = s.StrictRoute,
            RouteExcludeAddress = BuildRouteExcludeAddresses(serverAddresses),
            DnsHijack = ["any:53"],
        },
        Dns = new MihomoDns
        {
            // Без этого поля ядро держит DNS-модуль выключенным, и при
            // tun.dns-hijack не разрешается ни одно имя.
            Enable = true,
            // fake-ip не используем — как и в прежней связке sing-box.
            EnhancedMode = "redir-host",
            Ipv6 = false, // эквивалент прежнего dns.strategy = prefer_ipv4
            // IP-based, иначе разрешение имён DNS-серверов упирается в курицу-яйцо.
            ProxyServerNameserver = ["1.1.1.1", "77.88.8.8"],
            // По умолчанию резолв идёт прямым резолвером: обычный UDP до 77.88.8.8
            // отвечает за 20–40 мс, тогда как DoH через узел в Амстердаме стоит
            // 200–250 мс на каждое новое имя. Плата — запросы к прямым доменам
            // видны провайдеру; они и так идут прямым путём.
            //
            // Через туннель разрешаются только те домены, которые правила уводят
            // в прокси: заблокированные зоны и наборы с политикой PROXY. Прямой
            // резолвер для них вернул бы подменённый или недоступный адрес.
            Nameserver = DirectDns,
            NameserverPolicy = new()
            {
                // Российские зоны и приватные адреса — прямым резолвером: иначе
                // российские сайты получат зарубежные адреса CDN.
                ["geosite:category-ru"] = ["77.88.8.8"],
                ["geosite:ru-available-only-inside"] = ["77.88.8.8"],
                ["geosite:private"] = ["77.88.8.8"],
                // Всё, что уходит в узел, разрешается через узел.
                ["geosite:ru-blocked"] = TunnelDns,
                ["geosite:ru-blocked-all"] = TunnelDns,
                ["rule-set:psi-user"] = TunnelDns,
                ["rule-set:psi-force"] = TunnelDns,
                ["rule-set:psi-smart-proxy"] = TunnelDns,
            },
            // fallback не задаём: его наличие включает fallback-filter с
            // geoip-code CN и уводит российские домены на зарубежные резолверы.
        },
        Sniffer = new MihomoSniffer
        {
            Enable = s.EnableSniffing,
            // Подмена назначения распознанным доменом: без неё в TUN правило
            // применяется к IP, и заблокированный домен уходит в MATCH,DIRECT.
            OverrideDestination = true,
            Sniff = new()
            {
                ["HTTP"] = new MihomoSniffProtocol { Ports = ["80", "8080-8880"], OverrideDestination = true },
                ["TLS"] = new MihomoSniffProtocol { Ports = ["443", "8443"], OverrideDestination = true },
                ["QUIC"] = new MihomoSniffProtocol { Ports = ["443", "8443"], OverrideDestination = true },
            },
        },
        ProxyProviders = new()
        {
            // Интервал проверки узлов провайдера. Мёртвый узел остаётся выбранным
            // для DNS до следующего тика, поэтому 30 с вместо умолчания 300 с
            // (MihomoHealthCheck.Interval). Ждать активной проверки по отказам
            // нечего: она стартует лишь при `connection refused` либо при пяти
            // отказах внутри окна 5 с (groupbase.go:265-300, умолчания на :95 и
            // :98), а таймаут соединения в такое окно не укладывается.
            [ServersProvider] = new MihomoProxyProvider
            {
                Type = "file",
                Path = "./providers/servers.yaml",
                HealthCheck = new MihomoHealthCheck { Interval = 30 },
            },
        },
        ProxyGroups =
        [
            // Пустой провайдер: умолчание ядра COMPATIBLE — псевдо-узел с прямым
            // выходом (`parser.go:74-77`), то есть трафик уходит мимо туннеля.
            // REJECT — отказ вместо утечки. Ключ несут все три группы: без него
            // пустая подписка молча выпускала бы и DoH, и трафик заблокированных.
            new MihomoProxyGroup
            {
                Name = ProxyGroup,
                Type = "select",
                Use = [ServersProvider],
                EmptyFallback = "REJECT",
            },
            new MihomoProxyGroup
            {
                Name = ForceGroup,
                Type = "select",
                Use = [ServersProvider],
                EmptyFallback = "REJECT",
            },
            new MihomoProxyGroup
            {
                Name = DnsProxyGroup,
                Type = "fallback",
                Use = [ServersProvider],
                EmptyFallback = "REJECT",
            },
        ],
        RuleProviders = new()
        {
            [RejectRulesProvider] = new MihomoRuleProvider { Path = "./rules/reject.yaml" },
            [AutoRulesProvider] = new MihomoRuleProvider { Path = "./rules/auto.yaml" },
            [ForceRulesProvider] = new MihomoRuleProvider { Path = "./rules/force.yaml" },
            [UserRulesProvider] = new MihomoRuleProvider { Path = "./rules/user.yaml" },
            [DirectRulesProvider] = new MihomoRuleProvider { Path = "./rules/direct.yaml" },
            [SmartDirectProvider] = new MihomoRuleProvider { Path = "./rules/smart-direct.yaml" },
            [SmartProxyProvider] = new MihomoRuleProvider { Path = "./rules/smart-proxy.yaml" },
        },
        Rules = BuildRules(),
    };

    /// <summary>
    /// CIDR-обход TUN для адресов узлов. IP-литералы берутся как есть, доменные
    /// имена разрешаются до старта TUN: иначе внешний сокет ядра попадает в
    /// собственный TUN, sniffer подменяет адрес доменом, DIRECT требует DNS,
    /// а DNS идёт DoH через тот же туннель — петля.
    /// </summary>
    internal static List<string>? BuildRouteExcludeAddresses(IEnumerable<string>? addresses)
    {
        if (addresses is null) return null;

        var result = new List<string>();
        foreach (var raw in addresses)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;

            var address = raw.Trim();
            IEnumerable<IPAddress> ips;
            if (IPAddress.TryParse(address, out var literal))
            {
                ips = [literal];
            }
            else
            {
                try
                {
                    ips = Dns.GetHostAddresses(address);
                }
                catch (Exception)
                {
                    // Нерезолвящееся имя не должно ломать запуск: узел просто
                    // останется без исключения из TUN, как раньше.
                    continue;
                }
            }

            foreach (var ip in ips)
            {
                var text = ip.ToString();
                var cidr = ip.AddressFamily == AddressFamily.InterNetworkV6
                    ? $"{text}/128"
                    : $"{text}/32";

                if (!result.Contains(cidr, StringComparer.OrdinalIgnoreCase))
                    result.Add(cidr);
            }
        }

        return result.Count > 0 ? result : null;
    }

    /// <summary>
    /// Каркасный порядок. Пользовательские правила вставлены двумя блоками;
    /// порядок внутри блока — порядок строк в файле-провайдере.
    /// Гео-категории читаются из geosite.dat/geoip.dat при geodata-mode.
    /// </summary>
    private static List<string> BuildRules()
    {
        // Свой процесс — напрямую, иначе трафик ядра уходит в петлю.
        var self = Path.GetFileName(Environment.ProcessPath) ?? "PsiTun.exe";

        return
        [
            $"PROCESS-NAME,{self},DIRECT",
            // Политику задаёт строка RULE-SET, поэтому наборов столько же,
            // сколько политик. Порядок: явное указание пользователя раньше
            // блока, блок раньше процесса, ru-blocked раньше
            // ru-available-only-inside.
            //
            // Блок стоит ПОСЛЕ пользовательского набора: иначе исключение вида
            // «googletagmanager.com — через узел» перекрыть нечем, набор
            // psi-reject отклонял бы имя раньше. Плата — домены, попавшие и в
            // ru-blocked, и в рекламные категории, идут в узел, а не в отказ.
            $"RULE-SET,{AutoRulesProvider},PROXY",
            $"RULE-SET,{ForceRulesProvider},FORCE",
            $"RULE-SET,{UserRulesProvider},PROXY",
            $"RULE-SET,{RejectRulesProvider},REJECT",
            $"RULE-SET,{DirectRulesProvider},DIRECT",
            // Правила «сначала напрямую» стоят выше гео-категорий: иначе
            // заблокированный хост перехватила бы строка ru-blocked-all, и
            // прямой путь не проверился бы вовсе.
            $"RULE-SET,{SmartDirectProvider},DIRECT",
            $"RULE-SET,{SmartProxyProvider},PROXY",
            // Отказ QUIC для всего, что не получило явной политики выше.
            //
            // Стоит ПОСЛЕ наборов, а не перед ними: в прошлой версии строка
            // перекрывала правила пользователя, и сайты с «форсом» получали
            // REJECT на udp/443 раньше, чем срабатывала их политика. Здесь
            // явное указание выигрывает всегда, а отказ достаётся остатку —
            // тому, что иначе ушло бы напрямую, где исходящий udp/443 у сервера
            // закрыт: без отказа браузер ждёт истечения QUIC и только потом
            // переходит на TCP.
            "AND,((NETWORK,UDP),(DST-PORT,443)),REJECT",
            "GEOIP,private,DIRECT,no-resolve",
            // ru-blocked-all допустим только потому, что набор вычищен
            // GeoSiteSanitizer: сырой файл валит загрузку категории целиком.
            "GEOSITE,ru-blocked,PROXY",
            "GEOSITE,ru-blocked-all,PROXY",
            "GEOSITE,category-ads-all,REJECT",
            "GEOSITE,win-spy,REJECT",
            "MATCH,DIRECT",
        ];
    }
}
