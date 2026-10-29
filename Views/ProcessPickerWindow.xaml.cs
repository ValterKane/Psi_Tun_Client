using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Data;
using System.Windows.Input;
using PsiTun.Services;

namespace PsiTun.Views;

/// <summary>
/// Выбор процессов для правил <c>ProcessName</c>. Список — снимок на момент
/// открытия окна: процесс, запущенный позже, в нём не появится, пока окно не
/// откроют заново. Такой снимок не гоняется за живой системой и не дёргает
/// интерфейс на каждом завершении процесса.
/// </summary>
public partial class ProcessPickerWindow : Window
{
    private readonly ObservableCollection<ProcessRow> _rows = [];
    private readonly ICollectionView _view;
    private bool _loading;

    /// <summary>Имена выбранных файлов, с расширением. Пусто, если отменили.</summary>
    public List<string> SelectedNames { get; } = [];

    public ProcessPickerWindow()
    {
        InitializeComponent();

        _view = CollectionViewSource.GetDefaultView(_rows);
        _view.Filter = FilterRow;
        ProcessList.ItemsSource = _view;

        Loaded += async (_, _) => await LoadAsync();
        PreviewKeyDown += OnPreviewKeyDown;
    }

    private async Task LoadAsync()
    {
        _loading = true;
        SearchBox.Text = "Загрузка…";
        SearchBox.IsEnabled = false;

        List<ProcessSnapshot> snapshot;
        try
        {
            snapshot = await Task.Run(ProcessCatalog.Snapshot);
        }
        catch
        {
            snapshot = [];
        }

        _rows.Clear();
        foreach (var p in snapshot)
            _rows.Add(new ProcessRow(p, OnRowChanged));

        _loading = false;
        SearchBox.IsEnabled = true;
        SearchBox.Text = "";
        SearchBox.Focus();

        CountText.Text = $"всего: {_rows.Count}";
        UpdateSelectionText();
    }

    private bool FilterRow(object item)
    {
        if (item is not ProcessRow row) return false;
        var query = SearchBox.Text;
        if (string.IsNullOrWhiteSpace(query) || query == "Загрузка…") return true;

        return row.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
            || row.Description.Contains(query, StringComparison.OrdinalIgnoreCase);
    }

    private void SearchBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        if (_loading || _view is null) return;

        var query = SearchBox.Text;
        if (query == "Загрузка…") return;

        _view.Refresh();
        var visible = 0;
        foreach (var item in _view) visible++;
        CountText.Text = string.IsNullOrWhiteSpace(query)
            ? $"всего: {visible}"
            : $"найдено: {visible}";
    }

    private void OnRowChanged(object? sender, EventArgs e) => UpdateSelectionText();

    private void UpdateSelectionText()
    {
        var checkedCount = _rows.Count(r => r.IsChecked);
        SelectedText.Text = checkedCount == 0
            ? "Отметьте процессы галочкой"
            : $"выбрано: {checkedCount}";
    }

    /// <summary>Ctrl+F — курсор в фильтр; Enter в списке ставит галочку.</summary>
    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
        {
            SearchBox.Focus();
            SearchBox.SelectAll();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Space && ProcessList.IsKeyboardFocusWithin
            && ProcessList.SelectedItem is ProcessRow row)
        {
            row.IsChecked = !row.IsChecked;
            e.Handled = true;
        }
    }

    private void Add_Click(object sender, RoutedEventArgs e)
    {
        SelectedNames.Clear();
        foreach (var row in _rows.Where(r => r.IsChecked))
            SelectedNames.Add(row.Name);

        if (SelectedNames.Count == 0)
        {
            MessageBox.Show("Отметьте хотя бы один процесс.", "Выбор процессов",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        DialogResult = true;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;

    /// <summary>Строка списка: галочка, имя файла, описание, память и PID.</summary>
    public sealed class ProcessRow : INotifyPropertyChanged
    {
        private readonly Action<object?, EventArgs> _onChanged;
        private bool _isChecked;

        public ProcessRow(ProcessSnapshot snapshot, Action<object?, EventArgs> onChanged)
        {
            Name = snapshot.Name;
            Description = snapshot.Description ?? "";
            PidText = $"PID {snapshot.Pid}";
            MemoryText = FormatMemory(snapshot.WorkingSetBytes);
            _onChanged = onChanged;
        }

        public string Name { get; }
        public string Description { get; }
        public string PidText { get; }
        public string MemoryText { get; }

        public bool IsChecked
        {
            get => _isChecked;
            set
            {
                if (_isChecked == value) return;
                _isChecked = value;
                OnPropertyChanged();
                _onChanged(this, EventArgs.Empty);
            }
        }

        private static string FormatMemory(long bytes) => bytes switch
        {
            >= 1L << 30 => $"{bytes / (double)(1L << 30):0.0} ГБ",
            >= 1L << 20 => $"{bytes / (double)(1L << 20):0} МБ",
            _ => $"{bytes / 1024} КБ",
        };

        public event PropertyChangedEventHandler? PropertyChanged;

        private void OnPropertyChanged([CallerMemberName] string? name = null)
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
