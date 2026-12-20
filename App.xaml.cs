using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using PsiTun.Models;
using PsiTun.Services;
using PsiTun.ViewModels;
using PsiTun.Views;
using Application = System.Windows.Application;

namespace PsiTun;

public partial class App : Application
{
    // Пути: всё рядом с exe.
    public static readonly string BaseDir = AppDomain.CurrentDomain.BaseDirectory;

    // Каталог ядра передаётся флагом -d: в нём mihomo ищет geosite.dat.
    public static readonly string MihomoDir = Path.Combine(BaseDir, "mihomo");
    public static readonly string MihomoExe = Path.Combine(MihomoDir, "mihomo.exe");
    public static readonly string ConfigPath = Path.Combine(MihomoDir, "config.yaml");
    public static readonly string ServersPath = Path.Combine(MihomoDir, "providers", "servers.yaml");
    // Политику набора задаёт строка RULE-SET каркаса.
    public static readonly string RejectRulesPath = Path.Combine(MihomoDir, "rules", "reject.yaml");
    public static readonly string AutoRulesPath = Path.Combine(MihomoDir, "rules", "auto.yaml");
    public static readonly string ForceRulesPath = Path.Combine(MihomoDir, "rules", "force.yaml");
    public static readonly string UserRulesPath = Path.Combine(MihomoDir, "rules", "user.yaml");
    public static readonly string DirectRulesPath = Path.Combine(MihomoDir, "rules", "direct.yaml");
    // Два набора для правила «сначала напрямую».
    public static readonly string SmartDirectRulesPath = Path.Combine(MihomoDir, "rules", "smart-direct.yaml");
    public static readonly string SmartProxyRulesPath = Path.Combine(MihomoDir, "rules", "smart-proxy.yaml");

    public static readonly string AppConfigPath = Path.Combine(BaseDir, "appsettings.json");
    public static readonly string RulesFilePath = Path.Combine(BaseDir, "routing-rules.json");
    // PAC лежит рядом с наборами правил.
    public static readonly string PacPath = Path.Combine(BaseDir, "pac", "proxy.pac");

    // Сервисы
    public static SettingsService Settings { get; private set; } = null!;
    public static RoutingRuleService Rules { get; private set; } = null!;

    /// <summary>Единственное ядро приложения.</summary>
    public static MihomoCore? Core { get; private set; }

    public static List<VpnServer> Servers { get; set; } = [];

    public static int SelectedServerIndex { get; set; }

    public static string ConnectionStatus { get; set; } = "Нет подключения";

    // Интерфейс
    public static App CurrentApp() => (App)Current;
    private TrayIconManager? _tray;
    private MainWindow? _mainWindow;
    private readonly bool _startMinimized;
    private AutoProxyEngine? _autoProxy;
    private SmartRouteService? _smartRoutes;
    private DispatcherTimer? _nodeWatch;
    private ServerFailoverService? _failover;

    // Гейт повторного подключения и признак намеренного отключения.
    private bool _connecting;
    private bool _disconnecting;

    public App()
    {
        var args = Environment.GetCommandLineArgs();
        _startMinimized = args.Contains("--minimized");
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Самопроверка: exit 0, при ошибке selfcheck.log.
        if (e.Args.Contains("--selfcheck"))
        {
            try
            {
                AutoProxyClassifier.SelfCheck();
                CandidateCollector.SelfCheck();
                Environment.Exit(0);
            }
            catch (Exception ex)
            {
                File.WriteAllText(Path.Combine(BaseDir, "selfcheck.log"), ex.ToString());
                Environment.Exit(1);
            }
        }

        // Дамп каркаса mihomo для проверки mihomo -t.
        if (e.Args.Contains("--dump-mihomo-config"))
        {
            try
            {
                DumpMihomoConfig();
                Environment.Exit(0);
            }
            catch (Exception ex)
            {
                File.WriteAllText(Path.Combine(BaseDir, "dump-mihomo.log"), ex.ToString());
                Environment.Exit(1);
            }
        }

        // Дамп провайдеров mihomo из servers.json и routing-rules.json.
        if (e.Args.Contains("--dump-mihomo-providers"))
        {
            try
            {
                DumpMihomoProviders();
                Environment.Exit(0);
            }
            catch (Exception ex)
            {
                File.WriteAllText(Path.Combine(BaseDir, "dump-mihomo.log"), ex.ToString());
                Environment.Exit(1);
            }
        }

        // Глобальные обработчики исключений.
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            var ex = args.ExceptionObject as Exception;

            File.WriteAllText(Path.Combine(BaseDir, "crash.log"),
                $"Unhandled: {ex?.ToString() ?? args.ExceptionObject?.ToString()}");
        };

        DispatcherUnhandledException += (_, args) =>
        {
            File.WriteAllText(Path.Combine(BaseDir, "crash.log"),
                $"Dispatcher: {args.Exception}");

            MessageBox.Show(args.Exception.ToString(), "PsiTun Error",
                MessageBoxButton.OK, MessageBoxImage.Error);

            args.Handled = true;
        };

        LoadSettings();

        if (Settings.TunStack != "gvisor" && !IsAdministrator())
        {
            if (MessageBox.Show("Перезапускаю от имени администратора?", "Повышение прав приложения!", MessageBoxButton
                    .YesNo, MessageBoxImage
                    .Question) == MessageBoxResult.Yes)
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = Environment.ProcessPath, UseShellExecute = true, Verb = "runas"
                });

                ShutdownApp();
                return;
            }
        }

        Directory.CreateDirectory(BaseDir);

        // Загрузка ядра mihomo, если его нет.
        if (!File.Exists(MihomoExe))
        {
            var bootWindow = new BootstrapWindow();
            bootWindow.Show();

            var bootstrapper = new BootstrapService(BaseDir);

            var progress = new Progress<(string status, int pct)>(update =>
            {
                Dispatcher.Invoke(() =>
                    bootWindow.UpdateProgress(update.status, "", update.pct));
            });

            Task.Run(async () =>
            {
                try
                {
                    await bootstrapper.BootstrapAsync(progress);

                    Dispatcher.Invoke(() =>
                    {
                        bootWindow.Close();
                        ContinueStartup();
                    });
                }
                catch (Exception ex)
                {
                    Dispatcher.Invoke(() =>
                    {
                        bootWindow.ShowError($"Download failed: {ex.Message}\nVPN won't work without mihomo-core.");

                        Task.Delay(3000).ContinueWith(_ =>
                            Dispatcher.Invoke(() =>
                            {
                                bootWindow.Close();
                                ContinueStartup();
                            }));
                    });
                }
            });

            return;// Don't continue — bootstrapper will call ContinueStartup()
        }

        ContinueStartup();
    }

    private static bool IsAdministrator()
    {
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        var principal = new System.Security.Principal.WindowsPrincipal(identity);
        return principal.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
    }

    private static void LoadSettings()
    {
        Settings = SettingsService.Load(AppConfigPath);
        Rules = new RoutingRuleService(RulesFilePath);
    }

    /// <summary>Пишет каркас mihomo и заглушки провайдеров для проверки <c>mihomo -t</c>; существующие файлы не перезаписывает.</summary>
    private static void DumpMihomoConfig()
    {
        Directory.CreateDirectory(MihomoDir);
        Directory.CreateDirectory(Path.GetDirectoryName(ServersPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(UserRulesPath)!);

        var settings = SettingsService.Load(AppConfigPath);
        File.WriteAllText(ConfigPath,
            MihomoConfigGenerator.Generate(settings, "verification-secret", Servers.Select(s => s.Address)));

        WriteStub(ServersPath, "proxies: []\n");
        WriteStub(RejectRulesPath, "payload: []\n");
        WriteStub(AutoRulesPath, "payload: []\n");
        WriteStub(ForceRulesPath, "payload: []\n");
        WriteStub(UserRulesPath, "payload: []\n");
        WriteStub(DirectRulesPath, "payload: []\n");
        WriteStub(SmartDirectRulesPath, "payload: []\n");
        WriteStub(SmartProxyRulesPath, "payload: []\n");
    }

    /// <summary>Пишет провайдеры mihomo из servers.json и routing-rules.json для проверки <c>mihomo -t</c>.</summary>
    private static void DumpMihomoProviders()
    {
        var serversPath = Path.Combine(BaseDir, "servers.json");
        var servers = File.Exists(serversPath)
            ? JsonSerializer.Deserialize<List<VpnServer>>(File.ReadAllText(serversPath)) ?? []
            : [];

        WriteServersAndRules(servers, new RoutingRuleService(RulesFilePath));
    }

    private static void WriteStub(string path, string content)
    {
        if (!File.Exists(path)) File.WriteAllText(path, content);
    }

    /// <summary>Пишет провайдеры серверов и правил; изменения применяются через REST без перезапуска ядра.</summary>
    private static void WriteServersAndRules(IReadOnlyList<VpnServer> servers, RoutingRuleService rules)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(ServersPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(UserRulesPath)!);

        MihomoProviderWriter.WriteServers(ServersPath, servers);

        var all = rules.Load();

        MihomoProviderWriter.WriteRules(AutoRulesPath, all.Where(r => r.IsAutoLearned).ToList());

        var byProvider = all
            .Where(r => !r.IsAutoLearned)
            .GroupBy(MihomoProviderWriter.ProviderFor)
            .ToDictionary(g => g.Key, g => g.ToList());

    // Файлы пишутся всегда: ядро ожидает их по путям из каркаса.
        foreach (var (provider, path) in new[]
                 {
                     (MihomoConfigGenerator.RejectRulesProvider, RejectRulesPath),
                     (MihomoConfigGenerator.ForceRulesProvider, ForceRulesPath),
                     (MihomoConfigGenerator.UserRulesProvider, UserRulesPath),
                     (MihomoConfigGenerator.DirectRulesProvider, DirectRulesPath),
                     (MihomoConfigGenerator.SmartDirectProvider, SmartDirectRulesPath),
                     (MihomoConfigGenerator.SmartProxyProvider, SmartProxyRulesPath)
                 })
        {
            MihomoProviderWriter.WriteRules(path, byProvider.TryGetValue(provider, out var list) ? list : []);
        }
    }

    /// <summary>Пишет каркас после создания ядра: секрет контроллера должен совпасть с конфигом.</summary>
    private static async Task WriteScaffoldAsync()
    {
        Directory.CreateDirectory(MihomoDir);
        await File.WriteAllTextAsync(ConfigPath,
            MihomoConfigGenerator.Generate(Settings, Core!.Secret, Servers.Select(s => s.Address)));
    }

    private void ContinueStartup()
    {
        // Трей.
        _tray = new TrayIconManager();
        _tray.OnExit += ShutdownApp;
        _tray.OnToggleConnection += ToggleConnection;
        _tray.OnOpenWindow += ShowMainWindow;
        _tray.OnSwitchServer += SwitchServer;
        _tray.OnUpdateGeo += () => _ = UpdateGeoDataAsync();
        _tray.UpdateStatus(false);

        // Настройка автозапуска — источник истины при расхождении с реестром.
        if (Settings.AutoStart != AutostartHelper.IsEnabled())
            AutostartHelper.Set(Settings.AutoStart);

        // Первый запуск или пустая подписка.
        if (string.IsNullOrEmpty(Settings.SubscriptionUrl))
        {
            ShowFirstRun();
        }
        else
        {
            // Загрузка сохранённых серверов.
            var serversPath = Path.Combine(BaseDir, "servers.json");

            if (File.Exists(serversPath))
            {
                try
                {
                    Servers = JsonSerializer.Deserialize<List<VpnServer>>(
                        File.ReadAllText(serversPath)) ?? [];

                    SelectedServerIndex = Settings.LastServerIndex;
                }
                catch
                {
                    /* will refresh */
                }
            }

            _mainWindow = new MainWindow();

            if (!_startMinimized)
                _mainWindow.Show();

            // Окно создаётся до автоподключения.
            if (Settings.AutoConnect && Servers.Count > 0)
                _ = ConnectAsync();
        }
    }

    private void ShowFirstRun()
    {
        var firstRun = new FirstRunWindow();

        firstRun.OnCompleted += (servers) =>
        {
            try
            {
                Servers = servers;
                SelectedServerIndex = 0;

                File.WriteAllText(Path.Combine(BaseDir, "servers.json"),
                    JsonSerializer.Serialize(Servers));

                // Провайдеры пишутся сразу, каркас — при подключении.
                if (File.Exists(MihomoExe))
                    WriteServersAndRules(Servers, Rules);

                _mainWindow = new MainWindow();
                _mainWindow.Show();
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Ошибка инициализации: {ex.Message}", "PsiTun",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
        };

        firstRun.Show();
    }

    public void ShowMainWindow()
    {
        if (_mainWindow is null)
        {
            _mainWindow = new MainWindow();
            _mainWindow.Closed += (_, _) => _mainWindow = null;
        }

        _mainWindow.Show();
        _mainWindow.Activate();
    }

    public void UpdateTrayServers()
    {
        _tray?.UpdateServerList(Servers, SelectedServerIndex);
    }

    public async void ToggleConnection()
    {
        if (Core is { IsRunning: true })
        {
            Disconnect();
        }
        else
        {
            await ConnectAsync();
        }
    }

    /// <summary>Переписывает провайдеры правил и обновляет их через REST без перезапуска ядра.</summary>
    public async Task<bool> ReloadRulesAsync()
    {
        if (Core is not { IsRunning: true }) return false;

        try
        {
            WriteServersAndRules(Servers, Rules);

            foreach (var provider in new[]
                     {
                         MihomoConfigGenerator.RejectRulesProvider,
                         MihomoConfigGenerator.AutoRulesProvider,
                         MihomoConfigGenerator.ForceRulesProvider,
                         MihomoConfigGenerator.UserRulesProvider,
                         MihomoConfigGenerator.DirectRulesProvider,
                         MihomoConfigGenerator.SmartDirectProvider,
                         MihomoConfigGenerator.SmartProxyProvider
                     })
            {
                await Core.Api.RefreshRuleProviderAsync(provider, CancellationToken.None);
            }

            // PAC обновляется вместе с правилами.
            if (Settings.UsePac && !Settings.UseTun) ApplyPac();

            return true;
        }
        catch (Exception ex)
        {
            _mainWindow?.AppendLog($"[Core] rule reload failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>Спрашивает о домене и возвращает ответ; без ответа — null.</summary>
    public Task<bool?> AskProxyAsync(string host)
    {
        var answered = new TaskCompletionSource<bool?>(TaskCreationOptions.RunContinuationsAsynchronously);

        Dispatcher.InvokeAsync(() =>
        {
            try
            {
                var vm = new AutoProxyPromptViewModel(host, answer => answered.TrySetResult(answer));
                new AutoProxyPromptWindow(vm).Show();
            }
            catch
            {
                answered.TrySetResult(null);
            }
        });

        return answered.Task;
    }

    public void SetAutoProxyEnabled(bool enabled)
    {
        Settings.AutoProxyEnabled = enabled;
        Settings.Save(AppConfigPath);

        if (enabled && Core is { IsRunning: true } && _autoProxy is null)
        {
            _autoProxy = new AutoProxyEngine
            {
                Log = line => _mainWindow?.AppendLog(line),
                ConfirmAsync = AskProxyAsync
            };
            _autoProxy.Start();
        }
        else if (!enabled)
        {
            _autoProxy?.Dispose();
            _autoProxy = null;
        }
    }

    public async Task UpdateGeoDataAsync()
    {
        try
        {
            _mainWindow?.AppendLog("[geo] обновление запущено...");
            await new GeoUpdateService(BaseDir).UpdateAsync(
                new Progress<(string status, int pct)>(u => _mainWindow?.AppendLog($"[geo] {u.status}")));
            _mainWindow?.AppendLog("[geo] готово");
        }
        catch (Exception ex)
        {
            _mainWindow?.AppendLog($"[geo] ошибка: {ex.Message}");
        }
    }

    /// <summary>Подключает ядро; повторный вход блокируется, <paramref name="silent"/> скрывает окно ошибки.</summary>
    public async Task ConnectAsync(bool silent = false)
    {
        if (_connecting) return;
        if (Servers.Count == 0) return;

        if (!File.Exists(MihomoExe))
        {
            MessageBox.Show("mihomo не найден!", "PsiTun",
                MessageBoxButton.OK, MessageBoxImage.Error);

            return;
        }

        _connecting = true;
        _mainWindow?.SetConnecting(true);
        try { await ConnectCoreAsync(silent); }
        finally
        {
            _connecting = false;
            _mainWindow?.SetConnecting(false);
        }
    }

    private async Task ConnectCoreAsync(bool silent = false)
    {
        // Индекс мог выйти за границы после смены подписки.
        if (SelectedServerIndex < 0 || SelectedServerIndex >= Servers.Count)
            SelectedServerIndex = 0;

        // Метка границы сессии в дневном журнале.
        _mainWindow?.AppendLog(
            $"===== сессия {DateTime.Now:yyyy-MM-dd HH:mm:ss}, узел: {Servers[SelectedServerIndex].Name} =====");

        // Каркас пишется до запуска ядра: секрет контроллера уже известен.
        _failover?.Dispose();
        _failover = null;
        Core?.Dispose();
        // Ядро ждёт освобождения портов после прошлого процесса.
        Core = new MihomoCore(MihomoExe, MihomoDir, ConfigPath)
        {
            TunEnabled = Settings.UseTun,
            TunDevice = Settings.TunName,
            PortsToRelease = [Settings.SocksPort, Settings.HttpPort, MihomoConfigGenerator.ControllerPort],
        };

        Core.OnLog += (line) =>
        {
            try
            {
                _mainWindow?.AppendLog(line);
            }
            catch
            {

            }

            try { _failover?.OnLogLine(line); } catch { }
        };

        Core.OnTunStatusChanged += (exists) =>
        {
            try { _mainWindow?.UpdateTunStatus(exists); } catch { }
        };

        // Неожиданный выход ядра.
        Core.OnExited += OnCoreExited;

        _failover = new ServerFailoverService(
            () => Servers,
            () => SelectedServerIndex,
            () => Core is { IsRunning: true } ? Core.Api : null,
            index => Dispatcher.InvokeAsync(() => ApplyFailoverSwitch(index)),
            line => _mainWindow?.AppendLog(line));

        try
        {
            WriteServersAndRules(Servers, Rules);

            // Набор чистится до старта ядра: ru-blocked-all ломает загрузку сырого файла.
            await Task.Run(() => new GeoUpdateService(BaseDir).EnsureSanitized());

            await WriteScaffoldAsync();

            var started = await Core.StartAsync();

            if (started && Core.IsRunning)
            {
                // Выбор сохранённого сервера в обеих группах после старта ядра.
                try
                {
                    await ServerSelection.SelectProxyGroupsWithRetryAsync(
                        Core.Api, Servers, SelectedServerIndex, CancellationToken.None);
                }
                catch (Exception ex)
                {
                    _mainWindow?.AppendLog($"[Core] server select failed: {ex.Message}");
                }

                // Системный прокси ставится только вне TUN: внутри TUN лишний хоп через 127.0.0.1.
                if (Settings.UsePac && !Settings.UseTun)
                    ApplyPac();

                ConnectionStatus = $"Подключено: {Servers[SelectedServerIndex].Name}";
                _tray?.UpdateStatus(true);
                _mainWindow?.UpdateStatus(true, Servers[SelectedServerIndex].Name);
                StartNodeWatch();

                // Флаг перезапуска сбрасывается при подключении пользователя, но не при перезапуске сторожем.
                _tunnelFailures = 0;
                if (!silent) _tunnelRestarted = false;
                _tunnelWatchFrom = DateTime.UtcNow;

                // Проба прямого пути идёт через контроллер и запускается только на живом ядре.
                _smartRoutes?.Dispose();
                _smartRoutes = new SmartRouteService { Log = line => _mainWindow?.AppendLog(line) };
                _smartRoutes.Start();
                Settings.LastServerIndex = SelectedServerIndex;
                Settings.Save(AppConfigPath);

                _autoProxy?.Dispose();
                _autoProxy = null;
                if (Settings.AutoProxyEnabled)
                {
                    _autoProxy = new AutoProxyEngine
            {
                Log = line => _mainWindow?.AppendLog(line),
                ConfirmAsync = AskProxyAsync
            };
                    _autoProxy.Start();
                }

                // Обновление geo-данных в фоне раз в сутки.
                var geo = new GeoUpdateService(BaseDir);
                if (geo.NeedsUpdate(TimeSpan.FromHours(24)))
                    _ = Task.Run(() => geo.UpdateAsync());
            }
            else
            {
                var error = Core.LastError;

                if (!string.IsNullOrEmpty(error))
                    error = $"\n\nLast error:\n{error}";

                ConnectionStatus = "Ошибка подключения";
                _tray?.UpdateStatus(false);
                _mainWindow?.UpdateStatus(false);

                // Тихий перезапуск: ошибка только в журнале.
                if (!silent)
                {
                    MessageBox.Show($"Не удалось запустить VPN ядро.{error}", "PsiTun",
                        MessageBoxButton.OK, MessageBoxImage.Error);
                }
                else
                {
                    _mainWindow?.AppendLog($"[watchdog] перезапуск ядра не удался{error}");
                }

                Core.Dispose();
                Core = null;
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Ошибка запуска VPN ядра: {ex.Message}", "PsiTun",
                MessageBoxButton.OK, MessageBoxImage.Error);

            Core?.Dispose();
            Core = null;
        }
    }

    /// <summary>Читает живость узла из состояния ядра; собственная проверка не выполняется.</summary>
    private void StartNodeWatch()
    {
        StopNodeWatch();
        _nodeWatch = new DispatcherTimer(TimeSpan.FromSeconds(5), DispatcherPriority.Background,
            async (_, _) => await RefreshNodeStatusAsync(), Dispatcher.CurrentDispatcher);
        _nodeWatch.Start();
    }

    private void StopNodeWatch()
    {
        _nodeWatch?.Stop();
        _nodeWatch = null;
    }

    /// <summary>Индикатор узла и сторож туннеля; исключения гасятся.</summary>
    private async Task RefreshNodeStatusAsync()
    {
        try
        {
            if (Core is not { IsRunning: true } core)
            {
                StopNodeWatch();
                _mainWindow?.UpdateNodeStatus(null);
                return;
            }

            (bool Alive, int DelayMs)? liveness = null;
            var index = SelectedServerIndex;
            var servers = Servers;
            if (index >= 0 && index < servers.Count)
            {
                var name = MihomoProviderWriter.ProxyNames(servers)[index];
                liveness = await core.Api.ProviderProxyLivenessAsync(
                    MihomoConfigGenerator.ServersProvider, name, CancellationToken.None);
            }

            _mainWindow?.UpdateNodeStatus(liveness);

            await CheckTunnelAsync(core);
        }
        catch
        {
            _mainWindow?.UpdateNodeStatus(null);
        }
    }

    /// <summary>Число неудачных проб туннеля подряд.</summary>
    private int _tunnelFailures;

    /// <summary>Перезапуск сторожем уже выполнялся в этой сессии.</summary>
    private bool _tunnelRestarted;

    /// <summary>Момент начала отсчёта простоя туннеля.</summary>
    private DateTime _tunnelWatchFrom;

    /// <summary>Проба туннеля раз в 10 с (каждый второй тик таймера 5 с).</summary>
    private int _tunnelTick;

    // Пауза после подключения: ядру нужно время на старт.
    private static readonly TimeSpan TunnelGrace = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan TunnelProbeTimeout = TimeSpan.FromSeconds(8);
    /// <summary>Проб подряд до реакции сторожа (6 проб ≈ 58 с).</summary>
    private const int TunnelFailureLimit = 6;
    private const int TunnelProbeEveryTicks = 2;

    private async Task CheckTunnelAsync(MihomoCore core)
    {
        if (!Settings.UseTun) return;
        if (DateTime.UtcNow - _tunnelWatchFrom < TunnelGrace) return;

        if (++_tunnelTick < TunnelProbeEveryTicks) return;
        _tunnelTick = 0;

        bool alive;
        try
        {
            alive = await core.Api.ProxyDelayAsync(
                MihomoConfigGenerator.ProxyGroup,
                "https://www.gstatic.com/generate_204",
                (int)TunnelProbeTimeout.TotalMilliseconds,
                CancellationToken.None) > 0;
        }
        catch
        {
            alive = false;
        }

        if (alive)
        {
            _tunnelFailures = 0;
            _tunnelRestarted = false;
            return;
        }

        _tunnelFailures++;
        if (_tunnelFailures < TunnelFailureLimit) return;

        _tunnelFailures = 0;

        // Первый отказ: перезапуск ядра; повторный — снятие TUN.
        if (!_tunnelRestarted)
        {
            _tunnelRestarted = true;
            _mainWindow?.AppendLog(
                $"[watchdog] туннель не пропускает трафик {TunnelFailureLimit * 10} с — перезапускаю ядро");

            Dispatcher.InvokeAsync(async () =>
            {
                Disconnect();
                await Task.Delay(1000);
                await ConnectAsync(silent: true);
            });
            return;
        }

        _mainWindow?.AppendLog(
            $"[watchdog] после перезапуска туннель всё ещё мёртв — TUN снимается, выход возвращается напрямую");

        Dispatcher.InvokeAsync(() =>
        {
            Disconnect();

            // Текст ставится после Disconnect, который сбрасывает статус.
            ConnectionStatus = "Узел не отвечает — туннель снят, выход прямой";
            _mainWindow?.UpdateStatus(false);
            _mainWindow?.UpdateNodeStatus(null);
        });
    }

    /// <summary>Обработка неожиданного выхода ядра.</summary>
    private void OnCoreExited()
    {
        if (_disconnecting) return;

        StopNodeWatch();
        _failover?.Dispose();
        _failover = null;

        Dispatcher.InvokeAsync(() =>
        {
            _autoProxy?.Dispose();
            _autoProxy = null;
            ConnectionStatus = "Соединение разорвано";
            _tray?.UpdateStatus(false);
            _mainWindow?.UpdateTunStatus(false);
            _mainWindow?.UpdateNodeStatus(null);
            _mainWindow?.UpdateStatus(false);
            _mainWindow?.AppendLog("[Core] mihomo exited unexpectedly");
        });
    }

    public void Disconnect()
    {
        StopNodeWatch();
        _failover?.Dispose();
        _failover = null;
        _mainWindow?.UpdateNodeStatus(null);

        // Снимает системный прокси и восстанавливает прежний AutoConfigURL.
        SystemProxy.Disable();
        SetSystemProxy(false);

        // Флаг ставится до остановки, чтобы Exited не считался падением.
        _disconnecting = true;
        try
        {
            if (Core is not null) Core.OnExited -= OnCoreExited;
            Core?.Stop();
            Core?.Dispose();
            Core = null;
        }
        finally { _disconnecting = false; }

        _autoProxy?.Dispose();
        _autoProxy = null;
        _smartRoutes?.Dispose();
        _smartRoutes = null;
        ConnectionStatus = "Нет подключения";
        _tray?.UpdateStatus(false);
        _mainWindow?.UpdateStatus(false);
    }

    public async void SwitchServer(int index)
    {
        if (index < 0 || index >= Servers.Count) return;

        SelectedServerIndex = index;
        Settings.LastServerIndex = index;
        Settings.Save(AppConfigPath);

        if (Core is { IsRunning: true })
        {
            try
            {
                // Смена сервера без перезапуска ядра: переписать провайдер и выбрать узел.
                MihomoProviderWriter.WriteServers(ServersPath, Servers);
                await Core.Api.RefreshProxyProviderAsync(
                    MihomoConfigGenerator.ServersProvider, CancellationToken.None);
                await ServerSelection.SelectProxyGroupsWithRetryAsync(
                    Core.Api, Servers, index, CancellationToken.None);
            }
            catch (Exception ex)
            {
                _mainWindow?.AppendLog($"[Core] server switch failed: {ex.Message}");
            }
        }

        UpdateTrayServers();
        _mainWindow?.UpdateServerList(Servers, index);
        _mainWindow?.UpdateStatus(true, Servers[index].Name);
    }

    /// <summary>Применяет выбор сервера из основного списка без перестройки списка.</summary>
    public async void SelectServerFromList(int index)
    {
        if (index < 0 || index >= Servers.Count) return;

        SelectedServerIndex = index;
        Settings.LastServerIndex = index;
        Settings.Save(AppConfigPath);

        if (Core is { IsRunning: true } core)
        {
            try
            {
                await ServerSelection.SelectProxyGroupsWithRetryAsync(
                    core.Api, Servers, index, CancellationToken.None);
            }
            catch (Exception ex)
            {
                _mainWindow?.AppendLog($"[Core] server switch failed: {ex.Message}");
            }
        }

        UpdateTrayServers();
        if (Core is { IsRunning: true })
        {
            _mainWindow?.UpdateStatus(true, Servers[index].Name);
            _mainWindow?.UpdateNodeStatus(null);
        }
    }

    /// <summary>Обновляет индекс, настройки и интерфейс после автопереключения.</summary>
    private void ApplyFailoverSwitch(int index)
    {
        if (index < 0 || index >= Servers.Count) return;

        SelectedServerIndex = index;
        Settings.LastServerIndex = index;
        Settings.Save(AppConfigPath);

        ConnectionStatus = $"Подключено: {Servers[index].Name}";
        _tray?.UpdateStatus(true);
        UpdateTrayServers();
        _mainWindow?.UpdateServerList(Servers, index);
        _mainWindow?.UpdateStatus(true, Servers[index].Name);
        _mainWindow?.UpdateNodeStatus(null);
    }

    /// <summary>Пишет PAC из действующих правил и ставит системный прокси; адрес файла не меняется из-за кэша WinINET.</summary>
    private void ApplyPac()
    {
        try
        {
            var text = PacGenerator.Build(Rules.Load(), "127.0.0.1", Settings.HttpPort, DateTime.Now);

            Directory.CreateDirectory(Path.GetDirectoryName(PacPath)!);
            var tmp = PacPath + ".tmp";
            File.WriteAllText(tmp, text);
            File.Move(tmp, PacPath, overwrite: true);

            SystemProxy.EnablePac(PacPath);
        }
        catch (Exception ex)
        {
            // Отказ PAC не отменяет подключения.
            _mainWindow?.AppendLog($"[PAC] {ex.Message}");
        }
    }

    private static void SetSystemProxy(bool enable, int port = 10809)
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Internet Settings", writable: true);

            if (key == null) return;

            if (enable)
            {
                key.SetValue("ProxyEnable", 1, Microsoft.Win32.RegistryValueKind.DWord);
                key.SetValue("ProxyServer", $"127.0.0.1:{port}", Microsoft.Win32.RegistryValueKind.String);

                key.SetValue("ProxyOverride", "localhost;127.*;172.16.*;192.168.*;10.*;169.254.*;<local>",
                    Microsoft.Win32.RegistryValueKind.String);
            }
            else
            {
                key.SetValue("ProxyEnable", 0, Microsoft.Win32.RegistryValueKind.DWord);
            }
        }
        catch
        {
        }
    }

    /// <summary>Выход из трея: отключение, очистка трея и завершение приложения.</summary>
    public void ShutdownApp()
    {
        try
        {
            Disconnect();
        }
        catch (Exception ex)
        {
            _mainWindow?.AppendLog($"[Core] shutdown: {ex.Message}");
        }
        finally
        {
            _tray?.Dispose();
            Shutdown();
        }
    }
}
