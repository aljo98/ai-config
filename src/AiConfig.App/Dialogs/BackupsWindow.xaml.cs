using System.Diagnostics;
using System.IO;
using System.Windows;
using AiConfig.Core.Targets;

namespace AiConfig.App.Dialogs;

public partial class BackupsWindow : Window
{
    private readonly BackupStore _store;

    public BackupsWindow(BackupStore store)
    {
        InitializeComponent();
        _store = store;
        RootText.Text = $"Mapa: {store.Root}  ·  kopije lahko vsebujejo skrivnosti, zato ostanejo samo v tvojem profilu.";
        Reload();
    }

    public bool Restored { get; private set; }

    private void Reload() => Grid.ItemsSource = _store.List();

    private void Restore_Click(object sender, RoutedEventArgs e)
    {
        if (Grid.SelectedItem is not BackupEntry entry) return;
        var ok = MessageBox.Show(this,
            $"Obnovim kopijo iz {entry.Time:yyyy-MM-dd HH:mm:ss}?\n\n{entry.OriginalPath}\n\nTrenutna vsebina se prej shrani kot nova kopija.",
            "Obnovi varnostno kopijo", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
        if (ok != MessageBoxResult.Yes) return;
        try
        {
            _store.Restore(entry);
            Restored = true;
            Reload();
            MessageBox.Show(this, "Obnovljeno.", "Varnostne kopije", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, ex.Message, "Napaka", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void Open_Click(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(_store.Root);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{_store.Root}\"") { UseShellExecute = true });
    }
}
