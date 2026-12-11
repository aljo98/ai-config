using System.Windows;
using System.Windows.Controls;
using AiConfig.App.ViewModels;

namespace AiConfig.App.Views;

public partial class SqlTabView : UserControl
{
    private bool _syncing;

    public SqlTabView()
    {
        InitializeComponent();
        DataContextChanged += (_, e) =>
        {
            if (e.OldValue is SqlTabViewModel o) o.PropertyChanged -= Vm_PropertyChanged;
            if (e.NewValue is SqlTabViewModel n) n.PropertyChanged += Vm_PropertyChanged;
        };
    }

    // PasswordBox ni vezljiv (namenoma) – geslo prenesemo ročno in ga ob menjavi vrstice pobrišemo.
    private void Vm_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(SqlTabViewModel.SelectedDb) || sender is not SqlTabViewModel vm) return;
        _syncing = true;
        PasswordBox.Password = vm.SelectedDb?.NewPassword ?? "";
        _syncing = false;
    }

    private void PasswordBox_PasswordChanged(object sender, RoutedEventArgs e)
    {
        if (_syncing || DataContext is not SqlTabViewModel { SelectedDb: { } row }) return;
        row.NewPassword = PasswordBox.Password;
    }
}
