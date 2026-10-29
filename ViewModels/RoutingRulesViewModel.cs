using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using PsiTun.Models;
using PsiTun.Services;

namespace PsiTun.ViewModels;

public class RoutingRulesViewModel : INotifyPropertyChanged
{
    public ObservableCollection<RoutingRule> Rules { get; } = [];
    public ObservableCollection<RoutingRule> AutoRules { get; } = [];

    public static IReadOnlyList<RuleMatchType> MatchTypes { get; } = Enum.GetValues<RuleMatchType>();
    public static IReadOnlyList<string?> NetworkValues { get; } = [null, "tcp", "udp"];
    public static IReadOnlyList<string?> AppProtocolValues { get; } =
        [null, "http", "tls", "bittorrent", "dns", "quic", "stun", "ssh", "rdp", "ntp", "dtls"];
    public static IReadOnlyList<RuleAction> Actions { get; } = Enum.GetValues<RuleAction>();

    public ICommand AddRuleCommand { get; }
    public ICommand DeleteRuleCommand { get; }
    public ICommand SaveCommand { get; }
    public ICommand ResetDefaultsCommand { get; }

    public ICommand MoveUpCommand { get; }
    public ICommand MoveDownCommand { get; }
    public ICommand DeleteAutoRuleCommand { get; }

    /// <summary>
    /// Состояние сохранения для нижней панели. Список правил живёт отдельно от
    /// ядра, и без этой строки правка, сохранённая без подключения, выглядит
    /// так же, как применённая.
    /// </summary>
    private string _saveState = "";
    public string SaveState
    {
        get => _saveState;
        private set { _saveState = value; OnPropertyChanged(); }
    }

    private bool _isSaving;
    public bool IsSaving
    {
        get => _isSaving;
        private set { _isSaving = value; OnPropertyChanged(); }
    }

    private Brush _saveStateBrush = new SolidColorBrush(Color.FromRgb(0xA0, 0xA0, 0xB0));
    public Brush SaveStateBrush
    {
        get => _saveStateBrush;
        private set { _saveStateBrush = value; OnPropertyChanged(); }
    }

    private void MarkDirty()
    {
        if (IsSaving) return;
        SaveState = "Изменения не сохранены";
        SaveStateBrush = new SolidColorBrush(Color.FromRgb(0xFF, 0xC1, 0x07));
    }

    private void OnRuleChanged(object? sender, PropertyChangedEventArgs e) => MarkDirty();

    private void Attach(RoutingRule rule) => rule.PropertyChanged += OnRuleChanged;

    private void Detach(RoutingRule rule) => rule.PropertyChanged -= OnRuleChanged;

    public RoutingRulesViewModel()
    {
        AddRuleCommand = new RelayCommand(_ => AddRule());
        DeleteRuleCommand = new RelayCommand(_ => DeleteRule(_ as RoutingRule));
        MoveUpCommand = new RelayCommand(_ => MoveRule(_ as RoutingRule, -1));
        MoveDownCommand = new RelayCommand(_ => MoveRule(_ as RoutingRule, 1));
        SaveCommand = new RelayCommand(async _ => await Save());
        ResetDefaultsCommand = new RelayCommand(_ => ResetDefaults());
        DeleteAutoRuleCommand = new RelayCommand(_ => DeleteAutoRule(_ as RoutingRule));

        LoadRules();
    }

    private void LoadRules()
    {
        foreach (var rule in Rules.Concat(AutoRules))
            Detach(rule);

        Rules.Clear();
        AutoRules.Clear();
        foreach (var r in App.Rules.Load())
        {
            var target = r.IsAutoLearned ? AutoRules : Rules;
            Attach(r);
            target.Add(r);
        }

        SaveState = "";
    }

    private void DeleteAutoRule(RoutingRule? rule)
    {
        if (rule == null) return;
        var rules = App.Rules.Load();
        rules.RemoveAll(r => r.IsAutoLearned && r.MatchType == rule.MatchType && r.Value == rule.Value);
        App.Rules.Save(rules);
        AutoRules.Remove(rule);
        _ = App.CurrentApp().ReloadRulesAsync();
    }

    private void AddRule()
    {
        var rule = new RoutingRule
        {
            MatchType = RuleMatchType.DomainSuffix,
            Action = RuleAction.Proxy,
            IsEnabled = true
        };

        Attach(rule);
        Rules.Add(rule);
        SaveState = "Изменения не сохранены";
    }

    /// <summary>
    /// Правила из выбранных процессов. Повтор не создаётся: имя, уже занятое
    /// правилом <c>ProcessName</c>, пропускается — иначе одна и та же строка
    /// копится в файле и в списке. Сравнение без учёта регистра: mihomo имена
    /// файлов не различает.
    /// </summary>
    public static List<RoutingRule> BuildProcessRules(
        IEnumerable<string> names, IEnumerable<RoutingRule> existing)
    {
        var known = new HashSet<string>(
            existing.Where(r => r.MatchType == RuleMatchType.ProcessName).Select(r => r.Value),
            StringComparer.OrdinalIgnoreCase);

        var created = new List<RoutingRule>();
        foreach (var name in names)
        {
            if (string.IsNullOrWhiteSpace(name)) continue;
            if (!known.Add(name)) continue;

            created.Add(new RoutingRule
            {
                Description = $"{name} — прокси",
                MatchType = RuleMatchType.ProcessName,
                Value = name,
                Action = RuleAction.Proxy,
                IsEnabled = true
            });
        }

        return created;
    }

    /// <summary>Добавляет правила из процессов в конец списка, возвращает число новых.</summary>
    public int AddProcessRules(IEnumerable<string> names)
    {
        var created = BuildProcessRules(names, Rules.Concat(AutoRules));
        foreach (var rule in created)
        {
            Attach(rule);
            Rules.Add(rule);
        }

        if (created.Count > 0) SaveState = "Изменения не сохранены";
        return created.Count;
    }

    private void DeleteRule(RoutingRule? rule)
    {
        if (rule == null) return;
        if (rule.IsDefault)
        {
            MessageBox.Show("Системные правила нельзя удалить. Отключите их.",
                "Защита", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        Detach(rule);
        Rules.Remove(rule);
        SaveState = "Изменения не сохранены";
    }

    private void MoveRule(RoutingRule? rule, int offset)
    {
        if (rule == null) return;
        var idx = Rules.IndexOf(rule);
        var newIdx = idx + offset;
        if (newIdx < 0 || newIdx >= Rules.Count) return;
        Rules.Move(idx, newIdx);
        SaveState = "Изменения не сохранены";
    }

    private void ResetDefaults()
    {
        var result = MessageBox.Show(
            "Сбросить все правила к значениям по умолчанию? Пользовательские правила будут удалены.",
            "Подтверждение", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (result != MessageBoxResult.Yes) return;

        var defaults = RoutingRuleService.GetDefaults();
        foreach (var rule in Rules.Concat(AutoRules))
            Detach(rule);

        Rules.Clear();
        foreach (var r in defaults)
        {
            Attach(r);
            Rules.Add(r);
        }

        SaveState = "Изменения не сохранены";
    }

    /// <summary>
    /// Правила применяются без переподключения: провайдеры перезаписываются и
    /// обновляются через REST, ядро и TUN-адаптер живут. Если ядро не запущено,
    /// файл сохраняется, а строки состояния говорят прямо, что применение
    /// произойдёт при подключении.
    /// </summary>
    private async Task Save()
    {
        if (IsSaving) return;

        IsSaving = true;
        SaveState = "Применяются…";
        SaveStateBrush = new SolidColorBrush(Color.FromRgb(0xFF, 0xC1, 0x07));
        try
        {
            App.Rules.Save(Rules.Concat(AutoRules).ToList());

            var applied = await App.CurrentApp().ReloadRulesAsync();
            SaveState = applied
                ? $"Сохранено и применено в {DateTime.Now:HH:mm:ss}"
                : "Сохранено. Применится при подключении";
            SaveStateBrush = new SolidColorBrush(applied
                ? Color.FromRgb(0x4C, 0xAF, 0x50)
                : Color.FromRgb(0xFF, 0xA0, 0x00));
        }
        catch (Exception ex)
        {
            SaveState = $"Сохранено, но применить не удалось: {ex.Message}";
            SaveStateBrush = new SolidColorBrush(Color.FromRgb(0xF4, 0x43, 0x36));
        }
        finally
        {
            IsSaving = false;
        }
    }

    // --- INotifyPropertyChanged ---
    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

