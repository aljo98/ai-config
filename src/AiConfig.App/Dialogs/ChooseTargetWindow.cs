using System.Windows;
using System.Windows.Controls;
using AiConfig.Core.Targets;

namespace AiConfig.App.Dialogs;

/// <summary>Izbira ciljne konfiguracije in imena strežnika (npr. nova sql-anywhere instanca).</summary>
public sealed class ChooseTargetWindow : Window
{
    private readonly ComboBox _targets = new() { Padding = new Thickness(6, 4, 6, 4), Margin = new Thickness(0, 4, 0, 10) };
    private readonly TextBox _name = new() { Padding = new Thickness(6, 4, 6, 4), Margin = new Thickness(0, 4, 0, 10) };

    public JsonSectionTarget? Target => _targets.SelectedItem is ComboBoxItem { Tag: JsonSectionTarget t } ? t : null;
    public string ServerName => _name.Text.Trim();

    public ChooseTargetWindow(string title, string intro, IReadOnlyList<(JsonSectionTarget Target, string Note)> targets, string defaultName)
    {
        Title = title;
        Width = 560;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.NoResize;

        foreach (var (t, note) in targets)
            _targets.Items.Add(new ComboBoxItem { Content = $"{t.DisplayName}   ({note})", Tag = t, ToolTip = t.FilePath });
        _targets.SelectedIndex = 0;
        _name.Text = defaultName;

        var ok = new Button { Content = "Naprej (predogled)", IsDefault = true, Padding = new Thickness(12, 4, 12, 4), Margin = new Thickness(0, 0, 6, 0) };
        ok.Click += (_, _) =>
        {
            if (Target is null || ServerName.Length == 0) { MessageBox.Show(this, "Izberi cilj in vpiši ime.", Title); return; }
            DialogResult = true;
        };
        var cancel = new Button { Content = "Prekliči", IsCancel = true, Padding = new Thickness(12, 4, 12, 4) };

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);

        var panel = new StackPanel { Margin = new Thickness(14) };
        panel.Children.Add(new TextBlock { Text = intro, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10) });
        panel.Children.Add(new TextBlock { Text = "Cilj:" });
        panel.Children.Add(_targets);
        panel.Children.Add(new TextBlock { Text = "Ime strežnika v cilju:" });
        panel.Children.Add(_name);
        panel.Children.Add(buttons);
        Content = panel;
    }
}
