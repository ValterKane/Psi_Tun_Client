using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using PsiTun.Models;
using PsiTun.Services;

namespace PsiTun.ViewModels;

public class MainViewModel : INotifyPropertyChanged
{
    private readonly ConcurrentQueue<string> _logQueue = new();
    private readonly DispatcherTimer _logTimer;

    /// <summary>Каталог дневных журналов рядом с приложением.</summary>
    private static readonly string LogDir = Path.Combine(App.BaseDir, "logs");

    public ObservableCollection<ServerListItem> Servers { get; } = [];
    public event Action<string>? LogAppended;

    // Статус
    private string _statusText = "Нет подключения";
    public string StatusText { get => _statusText; set { _statusText = value; OnPropertyChanged(); } }

    private Brush _statusBrush = new SolidColorBrush(Color.FromRgb(0xF4, 0x43, 0x36));
    public Brush StatusBrush { get => _statusBrush; set { _statusBrush = value; OnPropertyChanged(); } }

    private bool _isConnected;
    public bool IsConnected { get => _isConnected; set { _isConnected = value; OnPropertyChanged(); } }

    /// <summary>Идёт запуск ядра: интерфейс показывает анимацию и занятую кнопку.</summary>
    private bool _isConnecting;
    public bool IsConnecting { get => _isConnecting; set { _isConnecting = value; OnPropertyChanged(); } }

    // Пинг
    private string _pingLabelText = "";
    public string PingLabelText { get => _pingLabelText; set { _pingLabelText = value; OnPropertyChanged(); } }

    private bool _pingLabelVisible;
    public bool PingLabelVisible { get => _pingLabelVisible; set { _pingLabelVisible = value; OnPropertyChanged(); } }

    private bool _isPinging;
    public bool IsPinging { get => _isPinging; set { _isPinging = value; OnPropertyChanged(); } }

    private string _tunStatusText = "TUN: ⏳";
    public string TunStatusText { get => _tunStatusText; set { _tunStatusText = value; OnPropertyChanged(); } }
    private Brush _tunStatusBrush = new SolidColorBrush(Color.FromRgb(0xFF, 0xA0, 0x00));
    public Brush TunStatusBrush { get => _tunStatusBrush; set { _tunStatusBrush = value; OnPropertyChanged(); } }

    // Индикатор живости узла берёт признак у контроллера.
    private string _nodeStatusText = "Узел: ⏳";
    public string NodeStatusText { get => _nodeStatusText; set { _nodeStatusText = value; OnPropertyChanged(); } }
    private Brush _nodeStatusBrush = new SolidColorBrush(Color.FromRgb(0xFF, 0xA0, 0x00));
    public Brush NodeStatusBrush { get => _nodeStatusBrush; set { _nodeStatusBrush = value; OnPropertyChanged(); } }

    // Настройки
    private string _subscriptionUrl = "";
    public string SubscriptionUrl
    {
        get => _subscriptionUrl;
        set { _subscriptionUrl = value; App.Settings.SubscriptionUrl = value; OnPropertyChanged(); }
    }

    private bool _autoStart;
    public bool AutoStart
    {
        get => _autoStart;
        set
        {
            if (_autoStart == value) return;
            _autoStart = value;
            App.Settings.AutoStart = value;
            AutostartHelper.Set(value);
            App.Settings.Save(App.AppConfigPath);
            OnPropertyChanged();
        }
    }

    private bool _autoConnect;
    public bool AutoConnect
    {
        get => _autoConnect;
        set
        {
            if (_autoConnect == value) return;
            _autoConnect = value;
            App.Settings.AutoConnect = value;
            App.Settings.Save(App.AppConfigPath);
            OnPropertyChanged();
        }
    }

    private bool _autoProxyEnabled;
    public bool AutoProxyEnabled
    {
        get => _autoProxyEnabled;
        set { _autoProxyEnabled = value; App.CurrentApp().SetAutoProxyEnabled(value); OnPropertyChanged(); }
    }

    private bool _autoScroll = true;
    public bool AutoScroll
    {
        get => _autoScroll;
        set
        {
            if (_autoScroll == value) return;
            _autoScroll = value;
            App.Settings.AutoScroll = value;
            App.Settings.Save(App.AppConfigPath);
            OnPropertyChanged();
        }
    }

    // Список серверов
    public ServerListItem? SelectedServer => Servers.FirstOrDefault(s => s.IsSelected);

    // Команды
    public ICommand ConnectCommand { get; }
    public ICommand DisconnectCommand { get; }
    public ICommand RefreshSubscriptionCommand { get; }
    public ICommand PingCommand { get; }
    public ICommand SettingsCommand { get; }

    public MainViewModel()
    {
        ConnectCommand = new RelayCommand(_ => App.CurrentApp().ConnectAsync());
        DisconnectCommand = new RelayCommand(_ => App.CurrentApp().Disconnect());
        RefreshSubscriptionCommand = new RelayCommand(async _ => await RefreshSubscription());
        PingCommand = new RelayCommand(async _ => await PingSelected(), _ => !IsPinging);
        SettingsCommand = new RelayCommand(_ => new SettingsWindow().ShowDialog());

        // Таймер журнала
        _logTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(250), DispatcherPriority.Background,
            (_, _) => FlushLog(), Dispatcher.CurrentDispatcher);
        _logTimer.Start();

        // Загрузка настроек
        SubscriptionUrl = App.Settings.SubscriptionUrl;
        AutoStart = App.Settings.AutoStart;
        AutoConnect = App.Settings.AutoConnect;
        _autoScroll = App.Settings.AutoScroll;
        _autoProxyEnabled = App.Settings.AutoProxyEnabled;
    }

    /// <summary>Добавляет строку в журнал: в файл — только отказы, в окно — всё, кроме debug-строк ядра.</summary>
    public void AppendLog(string line)
    {
        if (LogFile.IsError(line))
            LogFile.Append(LogDir, line, DateTime.Now);

        if (line.Contains("level=debug", StringComparison.Ordinal)) return;

        _logQueue.Enqueue(line);
    }

    public void RefreshServerList()
    {
        Servers.Clear();
        foreach (var s in App.Servers)
            Servers.Add(new ServerListItem(s));

        if (App.SelectedServerIndex >= 0 && App.SelectedServerIndex < Servers.Count)
            Servers[App.SelectedServerIndex].IsSelected = true;

        App.CurrentApp().UpdateTrayServers();
    }

    public void UpdateServerList(List<VpnServer> servers, int selectedIndex)
    {
        Servers.Clear();
        foreach (var s in servers)
            Servers.Add(new ServerListItem(s));
        if (selectedIndex >= 0 && selectedIndex < Servers.Count)
            Servers[selectedIndex].IsSelected = true;
        App.CurrentApp().UpdateTrayServers();
    }

    /// <summary>Начало и конец запуска ядра.</summary>
    public void SetConnecting(bool connecting)
    {
        IsConnecting = connecting;
        if (!connecting) return;

        StatusBrush = new SolidColorBrush(Color.FromRgb(0xFF, 0xC1, 0x07));
        StatusText = "Подключение…";
    }

    public void UpdateStatus(bool connected, string? serverName = null)
    {
        IsConnected = connected;
        IsConnecting = false;
        if (connected)
        {
            StatusBrush = new SolidColorBrush(Color.FromRgb(0x4C, 0xAF, 0x50));
            var name = serverName ?? CurrentServerName();
            StatusText = name is null ? "Подключено" : $"Подключено: {name}";
        }
        else
        {
            // Текст берётся из состояния подключения.
            StatusBrush = new SolidColorBrush(Color.FromRgb(0xF4, 0x43, 0x36));
            StatusText = App.ConnectionStatus;
        }
    }

    private static string? CurrentServerName() =>
        App.SelectedServerIndex >= 0 && App.SelectedServerIndex < App.Servers.Count
            ? App.Servers[App.SelectedServerIndex].Name
            : null;

    // Вспомогательные методы

    private void FlushLog()
    {
        var count = 0;
        var sb = new System.Text.StringBuilder();
        while (count < 30 && _logQueue.TryDequeue(out var line))
        {
            sb.AppendLine(line);
            count++;
        }

        var remaining = _logQueue.Count;
        if (remaining > 0)
            sb.AppendLine($"[...] ещё {remaining} строк в очереди");

        if (sb.Length > 0)
            LogAppended?.Invoke(sb.ToString());
    }

    public void SyncSelection(ServerListItem item)
    {
        foreach (var s in Servers) s.IsSelected = s == item;
        if (item is null) return;

        var index = Servers.IndexOf(item);
        if (index >= 0) App.CurrentApp().SelectServerFromList(index);
    }

    private async Task PingSelected()
    {
        var item = Servers.FirstOrDefault(s => s.IsSelected);
        if (item is null) return;
        IsPinging = true;
        item.Status = "ping...";

        var server = item.Server;
        item.Latency = await PingService.MeasureLatencyAsync(server.Address, server.Port);
        item.Status = item.Latency >= 0 ? $"{item.Latency} ms" : "timeout";

        PingLabelText = item.Latency >= 0 ? $"{item.Latency} ms" : "";
        PingLabelVisible = item.Latency >= 0;
        IsPinging = false;
    }

    /// <summary>Применяет URL подписки, прямую ссылку или строку из QR.</summary>
    public async Task ImportSourceAsync(string source)
    {
        SubscriptionUrl = source;
        await RefreshSubscription();
    }

    private async Task RefreshSubscription()
    {
        if (string.IsNullOrWhiteSpace(App.Settings.SubscriptionUrl))
        {
            MessageBox.Show("Введите URL подписки или vless://-ссылку.", "PsiTun",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        try
        {
            var servers = await SubscriptionParser.ParseInputAsync(App.Settings.SubscriptionUrl);

            if (servers.Count == 0)
            {
                MessageBox.Show("Не удалось найти сервера. Проверьте ссылку.", "PsiTun",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            App.Servers = servers;
            App.SelectedServerIndex = 0;
            App.Settings.LastServerIndex = 0;
            App.Settings.Save(App.AppConfigPath);

            System.IO.File.WriteAllText(
                System.IO.Path.Combine(App.BaseDir, "servers.json"),
                System.Text.Json.JsonSerializer.Serialize(servers));

            if (App.Core is { IsRunning: true } core)
            {
                try
                {
                    MihomoProviderWriter.WriteServers(App.ServersPath, servers);
                    await core.Api.RefreshProxyProviderAsync(
                        MihomoConfigGenerator.ServersProvider, CancellationToken.None);
                    await ServerSelection.SelectProxyGroupsWithRetryAsync(
                        core.Api, servers, 0, CancellationToken.None);
                }
                catch (Exception ex)
                {
                    AppendLog($"[Core] subscription apply failed: {ex.Message}");
                }
            }

            RefreshServerList();
            AppendLog($"[config] импортировано серверов: {servers.Count}");
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Ошибка загрузки подписки: {ex.Message}", "PsiTun",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    // INotifyPropertyChanged
    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
