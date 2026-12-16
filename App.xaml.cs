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
    // Paths — portable: everything next to .exe
    public static readonly string BaseDir = AppDomain.CurrentDomain.BaseDirectory;

    // Ядро живёт в одном каталоге: он же передаётся ядру флагом -d, иначе
    // mihomo ищет geosite.dat в %USERPROFILE%\.config\mihomo и падает.
    public static readonly string MihomoDir = Path.Combine(BaseDir, "mihomo");
    public static readonly string MihomoExe = Path.Combine(MihomoDir, "mihomo.exe");
    public static readonly string ConfigPath = Path.Combine(MihomoDir, "config.yaml");
    public static readonly string ServersPath = Path.Combine(MihomoDir, "providers", "servers.yaml");
    // Наборы правил — по одному на политику: политику несёт строка RULE-SET
    // каркаса, строка внутри classical-набора её не задаёт.
    public static readonly string RejectRulesPath = Path.Combine(MihomoDir, "rules", "reject.yaml");
    public static readonly string AutoRulesPath = Path.Combine(MihomoDir, "rules", "auto.yaml");
    public static readonly string ForceRulesPath = Path.Combine(MihomoDir, "rules", "force.yaml");
    public static readonly string UserRulesPath = Path.Combine(MihomoDir, "rules", "user.yaml");
    public static readonly string DirectRulesPath = Path.Combine(MihomoDir, "rules", "direct.yaml");
    // Два набора одного правила «сначала напрямую»: между ними строка
    // переезжает по результату пробы прямого пути.
    public static readonly string SmartDirectRulesPath = Path.Combine(MihomoDir, "rules", "smart-direct.yaml");
    public static readonly string SmartProxyRulesPath = Path.Combine(MihomoDir, "rules", "smart-proxy.yaml");

    public static readonly string AppConfigPath = Path.Combine(BaseDir, "appsettings.json");
    public static readonly string RulesFilePath = Path.Combine(BaseDir, "routing-rules.json");
    // Тот же каталог, что у набора правил: PAC строится из него и лежит рядом.
    public static readonly string PacPath = Path.Combine(BaseDir, "pac", "proxy.pac");

    // Services
    public static SettingsService Settings { get; private set; } = null!;
    public static RoutingRuleService Rules { get; private set; } = null!;

    /// <summary>
    /// Единственное ядро. Имя оставлено прежним: на него смотрят
    /// <c>AutoProxyEngine</c>, <c>PingService</c> и модели представления —
    /// им нужны <c>IsRunning</c> и <c>OnLog</c>, которые есть у обоих типов.
    /// </summary>
    public static MihomoCore? Core { get; private set; }

    public static List<VpnServer> Servers { get; set; } = [];

    public static int SelectedServerIndex { get; set; }

    public static string ConnectionStatus { get; set; } = "Нет подключения";

    // UI
    public static App CurrentApp() => (App)Current;
    private TrayIconManager? _tray;
    private MainWindow? _mainWindow;
    private readonly bool _startMinimized;
    private AutoProxyEngine? _autoProxy;
    private SmartRouteService? _smartRoutes;
    private DispatcherTimer? _nodeWatch;

    // Гейт повторного подключения и признак намеренного отключения — различает
    // нормальный останов ядра от неожиданного падения.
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

        // Ранний выход для самопроверки (exit 0 = ok, иначе selfcheck.log)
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

        // Ранний выход: дамп каркаса mihomo для внешней проверки `mihomo -t`.
        // Заглушки провайдеров создаются только если файлов ещё нет.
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

        // Ранний выход: дамп провайдеров mihomo из реальных servers.json и
        // routing-rules.json — для внешней проверки `mihomo -t`.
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

        // Global exception handlers for debugging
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

        // Bootstrap: download mihomo core if not present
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

    /// <summary>
    /// Пишет каркас mihomo и заглушки провайдеров в каталог mihomo/, чтобы
    /// `mihomo -t -f mihomo/config.yaml` провалидировал конфиг без запуска
    /// приложения. Существующие провайдеры не перезаписываются.
    /// </summary>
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

    /// <summary>
    /// Пишет провайдеры mihomo из реальных данных приложения, чтобы
    /// `mihomo -t` проверил их вместе с каркасом. Читает, не пишет: файлы
    /// настроек приложения не изменяются. Читает с диска, а не из статики:
    /// дамп идёт до <see cref="LoadSettings"/>.
    /// </summary>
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

    /// <summary>
    /// Провайдеры: список серверов и файлы правил. Пишутся при подключении и при
    /// каждой правке правил; ядро подхватывает их через REST, поэтому ни ядро, ни
    /// TUN-адаптер не пересоздаются. Правила разложены по файлам по политике:
    /// политику несёт строка RULE-SET каркаса, а не строка набора. Выученные
    /// авто-прокси уходят в свой набор отдельно от пользовательских.
    /// </summary>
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

        // Пишутся все наборы, включая пустые: иначе ядро не найдёт файл,
        // объявленный в каркасе.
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

    /// <summary>
    /// Каркас пишется после создания ядра: секрет внешнего контроллера рождается
    /// в <see cref="MihomoCore"/> и обязан совпасть с записанным в конфиг.
    /// </summary>
    private static async Task WriteScaffoldAsync()
    {
        Directory.CreateDirectory(MihomoDir);
        await File.WriteAllTextAsync(ConfigPath,
            MihomoConfigGenerator.Generate(Settings, Core!.Secret, Servers.Select(s => s.Address)));
    }

    private void ContinueStartup()
    {
        // Setup tray
        _tray = new TrayIconManager();
        _tray.OnExit += ShutdownApp;
        _tray.OnToggleConnection += ToggleConnection;
        _tray.OnOpenWindow += ShowMainWindow;
        _tray.OnSwitchServer += SwitchServer;
        _tray.OnUpdateGeo += () => _ = UpdateGeoDataAsync();
        _tray.UpdateStatus(false);

        // Настройка и реестр могут разойтись: переустановка, перенос каталога,
        // снятый вручную ключ. Настройка — источник истины.
        if (Settings.AutoStart != AutostartHelper.IsEnabled())
            AutostartHelper.Set(Settings.AutoStart);

        // First run or no subscription?
        if (string.IsNullOrEmpty(Settings.SubscriptionUrl))
        {
            ShowFirstRun();
        }
        else
        {
            // Try to load servers from last save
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

            // Порядок обязателен: окно уже создано — подключение обновляет его
            // состояние. Совместимо с --minimized.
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

                // Save servers
                File.WriteAllText(Path.Combine(BaseDir, "servers.json"),
                    JsonSerializer.Serialize(Servers));

                // Провайдеры пишутся сразу; каркас создаётся при подключении,
                // когда рождается секрет контроллера.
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

    /// <summary>
    /// Переписывает провайдеры правил и обновляет их через REST. Ядро и
    /// TUN-адаптер не пересоздаются: правка применяется к новым соединениям
    /// (измерено, Фаза 6, шаг 3).
    /// </summary>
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

            // PAC читает тот же список правил: без перезаписи новая правка
            // действовала бы в ядре, но не в браузере.
            if (Settings.UsePac && !Settings.UseTun) ApplyPac();

            return true;
        }
        catch (Exception ex)
        {
            _mainWindow?.AppendLog($"[Core] rule reload failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Подсказка о домене, доступ к которому ограничен. Окно показывается в потоке
    /// UI; ответ приходит из окна либо молчанием по таймеру. Ошибка показа
    /// считается молчанием: иначе ожидающий ответ остался бы незавершённым.
    /// </summary>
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

    /// <summary>
    /// Гейт повторного входа: без него двойное нажатие поднимает второе ядро,
    /// и оба конфликтуют за порты и контроллер. Индекс сервера ограничивается в
    /// <see cref="ConnectCoreAsync"/>: он мог остаться от прошлого списка подписки.
    /// </summary>
    /// <summary>
    /// <paramref name="silent"/> — перезапуск сторожем: окно с ошибкой при этом не
    /// показывается, иначе модальный диалог перекрыл бы интерфейс без действия
    /// пользователя.
    /// </summary>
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
        // Список мог смениться подпиской — индекс вне границ даёт исключение.
        if (SelectedServerIndex < 0 || SelectedServerIndex >= Servers.Count)
            SelectedServerIndex = 0;

        // Разделитель сессии: дневной файл собирает все подключения дня, и без
        // метки границы между ними в нём не видны.
        _mainWindow?.AppendLog(
            $"===== сессия {DateTime.Now:yyyy-MM-dd HH:mm:ss}, узел: {Servers[SelectedServerIndex].Name} =====");

        // Секрет внешнего контроллера рождается в ядре, поэтому каркас пишется
        // после создания ядра и до его запуска.
        Core?.Dispose();
        // Порты передаются ядру для ожидания их освобождения: повторный коннект
        // в том же процессе иначе стартует на сокетах убитого ядра.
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
        };

        Core.OnTunStatusChanged += (exists) =>
        {
            try { _mainWindow?.UpdateTunStatus(exists); } catch { }
        };

        // Неожиданное падение ядра: честный статус вместо зелёного «Подключено».
        // Автоподъёма нет — решение владельца.
        Core.OnExited += OnCoreExited;

        try
        {
            WriteServersAndRules(Servers, Rules);

            // Набор чистится до старта ядра: категория ru-blocked-all в каркасе
            // валит загрузку на сыром файле, а обновление гео идёт раз в сутки.
            await Task.Run(() => new GeoUpdateService(BaseDir).EnsureSanitized());

            await WriteScaffoldAsync();

            // Живой процесс при неответившем контроллере подключением не является.
            var started = await Core.StartAsync();

            if (started && Core.IsRunning)
            {
                // Системный прокси: только вне TUN и только по настройке PAC.
                // Внутри TUN всё и так идёт через ядро, а лишний хоп через
                // 127.0.0.1 удваивал бы путь.
                if (Settings.UsePac && !Settings.UseTun)
                    ApplyPac();

                ConnectionStatus = $"Подключено: {Servers[SelectedServerIndex].Name}";
                _tray?.UpdateStatus(true);
                _mainWindow?.UpdateStatus(true, Servers[SelectedServerIndex].Name);
                StartNodeWatch();

                // Сторож туннеля: отсчёт простоя начинается после паузы на старт.
                // Попытка перезапуска выдаётся на подключение, поэтому флаг
                // снимается здесь — но не при собственном перезапуске сторожа
                // (silent): иначе отказ лечился бы перезапусками без конца, а
                // прямой выход так и не вернулся бы. Иначе же, без снятия,
                // после первого снятия TUN следующая сессия теряла перезапуск
                // и снималась по первому отказу.
                _tunnelFailures = 0;
                if (!silent) _tunnelRestarted = false;
                _tunnelWatchFrom = DateTime.UtcNow;

                // Направление правил «сначала напрямую»: проба прямого пути идёт
                // через контроллер, поэтому запускается только на живом ядре.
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

                // Автообновление geo-данных (раз в сутки) — в фоне, не блокирует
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

                // Тихий перезапуск сторожем: модального окна нет, отказ виден
                // только в журнале — иначе диалог висел бы до ответа человека.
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

    /// <summary>
    /// Индикатор живости узла. Своего обращения к узлу не делает: читает
    /// состояние, которое ядро и так обновляет своей проверкой раз в 30 с
    /// (`health-check.interval` каркаса). Шаг 5 с при том интервале даёт
    /// запоздание не больше одного шага и лишних рукопожатий REALITY не создаёт.
    /// </summary>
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

    /// <summary>
    /// Опрос контроллера. Исключения гасятся: обработчик таймера асинхронный, и
    /// вылетевшее из него исключение уронило бы приложение.
    ///
    /// Здесь же сторож туннеля. Ядро объявляет готовность по контроллеру, а не по
    /// живости канала, поэтому «Подключено» может стоять при мёртвом узле, и вся
    /// машина остаётся без выхода: маршрут по умолчанию смотрит в TUN. Сторож
    /// проверяет настоящий проход трафика через группу PROXY и, если он молчит
    /// несколько тиков подряд, снимает туннель вместе с ядром — выход
    /// возвращается напрямую.
    /// </summary>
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

            var liveness = await core.Api.ProviderLivenessAsync(
                MihomoConfigGenerator.ServersProvider, CancellationToken.None);

            _mainWindow?.UpdateNodeStatus(liveness);

            await CheckTunnelAsync(core);
        }
        catch
        {
            _mainWindow?.UpdateNodeStatus(null);
        }
    }

    /// <summary>Сколько тиков подряд туннель не пропускает проверку.</summary>
    private int _tunnelFailures;

    /// <summary>
    /// Ядро уже перезапускалось сторожем в этом отказе. Второй перезапуск не
    /// делается: если свежий процесс не помог, дело не в залипшей сессии, и
    /// остаётся вернуть прямой выход. Флаг относится к сессии: снимается при
    /// подключении, которое делает владелец, и сохраняется при собственном
    /// перезапуске сторожа.
    /// </summary>
    private bool _tunnelRestarted;

    /// <summary>Отсчёт сторожа начинается не сразу: ядру нужно время на старт.</summary>
    private DateTime _tunnelWatchFrom;

    /// <summary>
    /// Тики между пробами. Таймер идёт раз в 5 с, проба — раз в 10 с: холодная
    /// сессия XHTTP отвечает дольше пяти секунд, и частые пробы сами создают
    /// нагрузку на только что поднятый туннель.
    /// </summary>
    private int _tunnelTick;

    // Пауза после подключения больше холодного старта: замер 1.11 показал, что
    // первый запрос после старта ядра выполняется около 5 с.
    private static readonly TimeSpan TunnelGrace = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan TunnelProbeTimeout = TimeSpan.FromSeconds(8);
    /// <summary>
    /// Проб подряд до реакции сторожа. Шесть проб дают окно обнаружения 58 с:
    /// пять интервалов по 10 с и тайм-аут пробы 8 с. Прежние три пробы давали
    /// 28 с, и это окно не отделяло просадку канала от отказа узла, а перезапуск
    /// рвёт установленные сеансы. Увеличено решением владельца 04.11.2026.
    /// </summary>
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

        // Первый отказ лечится перезапуском ядра: сессия XHTTP после нагрузки
        // залипает, и новые соединения падают за секунды, пока процесс не сменят.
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

            // Текст ставится после останова: Disconnect объявляет «Нет подключения»,
            // а здесь важно, почему туннель снят.
            ConnectionStatus = "Узел не отвечает — туннель снят, выход прямой";
            _mainWindow?.UpdateStatus(false);
            _mainWindow?.UpdateNodeStatus(null);
        });
    }

    /// <summary>
    /// Ядро вышло само. Статус переводится в разорванный, индикатор адаптера
    /// снимается, авто-прокси глушится. Событие приходит из потока процесса —
    /// маршалится в UI. При намеренном отключении игнорируется.
    /// </summary>
    private void OnCoreExited()
    {
        if (_disconnecting) return;

        StopNodeWatch();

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
        _mainWindow?.UpdateNodeStatus(null);

        // Remove system proxy: PAC возвращает прежний AutoConfigURL, если он был
        // до подключения; затем снимается и фиксированный прокси.
        SystemProxy.Disable();
        SetSystemProxy(false);

        // Признак ставится до останова: Exited сработает внутри Stop и не должен
        // читаться как падение.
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
                // Горячая смена: перезапись провайдера и выбор прокси в группе.
                // Ядро и TUN-адаптер не пересоздаются.
                MihomoProviderWriter.WriteServers(ServersPath, Servers);
                await Core.Api.RefreshProxyProviderAsync(
                    MihomoConfigGenerator.ServersProvider, CancellationToken.None);
                await Core.Api.SelectProxyAsync(
                    MihomoConfigGenerator.ProxyGroup,
                    MihomoProviderWriter.ProxyNames(Servers)[index],
                    CancellationToken.None);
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

    /// <summary>
    /// Пишет PAC из действующих правил и ставит его системным прокси. Файл
    /// переписывается при каждом подключении и каждой правке правил, адрес
    /// остаётся прежним: WinINET кэширует сценарий по адресу, поэтому смена
    /// содержимого под тем же адресом — единственный способ обновить его без
    /// перезапуска браузера.
    /// </summary>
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
            // Отказ PAC не отменяет подключения: ядро и TUN работают без него.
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

    /// <summary>
    /// Выход из трея. <see cref="Disconnect"/> снимает ядро и ждёт его выхода;
    /// <c>finally</c> нужен потому, что завершение приложения не должно зависеть
    /// от того, чем закончилось отключение: сбой в снятии системного прокси или
    /// в остановке ядра не имеет права оставить процесс висеть без окна и без
    /// значка. Ядро при этом всё равно снимается закрытием job-объекта.
    /// </summary>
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
