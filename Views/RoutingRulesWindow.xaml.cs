using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using PsiTun.Models;
using PsiTun.ViewModels;

namespace PsiTun.Views;

public partial class RoutingRulesWindow : Window
{
    private readonly RoutingRulesViewModel _vm;

    public RoutingRulesWindow()
    {
        InitializeComponent();
        _vm = new RoutingRulesViewModel();
        DataContext = _vm;

        // ComboBox column sources from ViewModel
        ((DataGridComboBoxColumn)RulesGrid.Columns[1]).ItemsSource = RoutingRulesViewModel.MatchTypes;
        ((DataGridComboBoxColumn)RulesGrid.Columns[3]).ItemsSource = RoutingRulesViewModel.NetworkValues;
        ((DataGridComboBoxColumn)RulesGrid.Columns[4]).ItemsSource = RoutingRulesViewModel.AppProtocolValues;
        ((DataGridComboBoxColumn)RulesGrid.Columns[6]).ItemsSource = RoutingRulesViewModel.Actions;
    }

    private void Port_PreviewTextInput(object sender, TextCompositionEventArgs e)
    {
        e.Handled = !Regex.IsMatch(e.Text, @"^[\d:\-]+$");
    }

    /// <summary>
    /// Кнопка в ячейке значения. Первый выбранный процесс занимает текущую
    /// строку, остальные встают сразу за ней: пользователь правил именно эту
    /// строку и ждёт, что выбранное окажется на её месте.
    /// </summary>
    private void PickProcess_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: RoutingRule rule }) return;

        var picker = new ProcessPickerWindow { Owner = this };
        if (picker.ShowDialog() != true || picker.SelectedNames.Count == 0) return;

        rule.Value = picker.SelectedNames[0];

        if (picker.SelectedNames.Count == 1) return;

        var extra = RoutingRulesViewModel.BuildProcessRules(
            picker.SelectedNames.Skip(1), _vm.Rules.Concat(_vm.AutoRules));

        var index = _vm.Rules.IndexOf(rule) + 1;
        foreach (var created in extra)
            _vm.Rules.Insert(index++, created);
    }

    /// <summary>Добавление из нижней панели: правила встают в конец списка.</summary>
    private void AddFromProcesses_Click(object sender, RoutedEventArgs e)
    {
        var picker = new ProcessPickerWindow { Owner = this };
        if (picker.ShowDialog() != true) return;

        var added = _vm.AddProcessRules(picker.SelectedNames);
        if (added == 0)
        {
            MessageBox.Show("Все выбранные процессы уже есть в правилах.", "Правила",
                MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }
}
