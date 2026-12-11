using System.Windows;
using AiConfig.Core.Settings;

namespace AiConfig.App.Dialogs;

public partial class PermissionWindow : Window
{
    public PermissionWindow(IReadOnlyList<SettingsFile> files, SettingsFile? preferred)
    {
        InitializeComponent();
        FileBox.ItemsSource = files;
        FileBox.SelectedItem = preferred ?? files.FirstOrDefault(f => f.Scope == SettingsScope.Local) ?? files.FirstOrDefault();
        KindBox.ItemsSource = ClaudeSettings.PermissionKinds;
        KindBox.SelectedIndex = 0;
        Loaded += (_, _) => RuleBox.Focus();
    }

    public SettingsFile? File => FileBox.SelectedItem as SettingsFile;
    public string Kind => KindBox.SelectedItem as string ?? "allow";
    public string Rule => RuleBox.Text.Trim();

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        if (File is null) { ErrorText.Text = "Izberi datoteko."; return; }
        if (Rule.Length == 0) { ErrorText.Text = "Vpiši pravilo."; return; }
        DialogResult = true;
    }
}
