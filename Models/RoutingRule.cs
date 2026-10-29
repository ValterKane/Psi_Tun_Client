using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace PsiTun.Models;

public enum RuleMatchType
{
    ProcessName,
    Domain,
    DomainSuffix,
    DomainKeyword,
    DomainRegex,
    IpCidr,
    Geosite,
    Protocol
}

public enum RuleAction
{
    Proxy,
    Direct,
    Block,

    /// <summary>
    /// Сначала напрямую, при недоступности — через узел. Направление выбирает
    /// проба прямого пути; значение стоит последним, чтобы номера прежних
    /// действий в сохранённом файле правил не сдвинулись.
    /// </summary>
    DirectFallback
}

public class RuleCondition
{
    public RuleMatchType Type { get; set; }
    public string Value { get; set; } = "";
}

/// <summary>
/// Строка правила с оповещением об изменении любого редактируемого поля.
/// Окно правил по этим событиям помечает список изменённым: иначе правка
/// в таблице неотличима от её отсутствия.
/// </summary>
public class RoutingRule : INotifyPropertyChanged
{
    public string Description { get; set; } = "";

    private RuleMatchType _matchType;
    public RuleMatchType MatchType
    {
        get => _matchType;
        set => Set(ref _matchType, value);
    }

    private RuleAction _action;
    public RuleAction Action
    {
        get => _action;
        set => Set(ref _action, value);
    }

    private string? _network;
    public string? Network
    {
        get => _network;
        set => Set(ref _network, value);
    }

    private string? _appProtocol;
    public string? AppProtocol
    {
        get => _appProtocol;
        set => Set(ref _appProtocol, value);
    }

    private string? _port;
    public string? Port
    {
        get => _port;
        set => Set(ref _port, value);
    }

    private bool _isEnabled = true;
    public bool IsEnabled
    {
        get => _isEnabled;
        set => Set(ref _isEnabled, value);
    }

    public bool IsDefault { get; set; }
    public bool IsAutoLearned { get; set; }      // найдено модулем авто-прокси
    public DateTime? LastCheckedAt { get; set; } // для TTL-перепроверки

    private bool _forceProxy;
    public bool ForceProxy
    {
        get => _forceProxy;
        set => Set(ref _forceProxy, value);
    }

    /// <summary>
    /// Решение пробы для <see cref="RuleAction.DirectFallback"/>: <c>true</c> —
    /// прямой путь работает, <c>false</c> — нет. <c>null</c> — ещё не проверялось;
    /// тогда правило идёт напрямую, как и просил владелец.
    /// </summary>
    public bool? ResolvedDirect { get; set; }

    private string _value = "";
    public string Value
    {
        get => _value;
        set => Set(ref _value, value);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
