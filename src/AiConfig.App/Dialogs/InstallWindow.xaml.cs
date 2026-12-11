using System.Windows;
using System.Windows.Controls;
using AiConfig.Core.Library;

namespace AiConfig.App.Dialogs;

public partial class InstallWindow : Window
{
    private readonly LibraryItem _source;

    public InstallWindow(LibraryItem source, IReadOnlyList<LibraryLocation> targets)
    {
        InitializeComponent();
        _source = source;
        SourceText.Text = $"{source.Name}  ·  iz {source.Location.DisplayName}";
        NameBox.Text = source.Folder is not null ? System.IO.Path.GetFileName(source.Folder) : System.IO.Path.GetFileNameWithoutExtension(source.FilePath);
        TargetBox.ItemsSource = targets;
        TargetBox.SelectedItem = targets.FirstOrDefault(t => t.Role == LocationRole.Global) ?? targets.FirstOrDefault();
        Target_Changed(this, null!);
    }

    public LibraryLocation? Target => TargetBox.SelectedItem as LibraryLocation;
    public string TargetName => NameBox.Text.Trim();
    public InstallMode Mode => LinkRadio.IsChecked == true ? InstallMode.Link : InstallMode.Copy;

    private void Target_Changed(object sender, SelectionChangedEventArgs e)
    {
        var canLink = _source.Folder is not null && Target?.Layout == LibraryLayout.SkillFolders;
        LinkRadio.IsEnabled = canLink;
        LinkHint.Opacity = canLink ? 1 : 0.5;
        if (!canLink) CopyRadio.IsChecked = true;
    }

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        if (Target is null) { ErrorText.Text = "Izberi cilj."; return; }
        if (!System.Text.RegularExpressions.Regex.IsMatch(TargetName, "^[a-z0-9][a-z0-9-]{0,63}$"))
        {
            ErrorText.Text = "Ime: male črke, številke in '-' (do 64 znakov).";
            return;
        }
        DialogResult = true;
    }
}
