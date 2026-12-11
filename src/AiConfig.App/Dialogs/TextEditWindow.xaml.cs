using System.Windows;
using System.Windows.Controls;

namespace AiConfig.App.Dialogs;

/// <summary>Urejevalnik besedila (SKILL.md / agent) s sprotnim preverjanjem frontmatterja.</summary>
public partial class TextEditWindow : Window
{
    private readonly Func<string, string, IReadOnlyList<string>> _validate;
    private readonly bool _withName;

    /// <param name="validate">(besedilo, ime) → opozorila</param>
    /// <param name="targets">če ni null: nov element – izbira imena in cilja</param>
    public TextEditWindow(string title, string path, string text, Func<string, string, IReadOnlyList<string>> validate,
        string? name = null, IEnumerable<object>? targets = null, object? selected = null)
    {
        InitializeComponent();
        _validate = validate;
        Title = title;
        PathText.Text = path;
        _withName = name is not null;
        if (_withName)
        {
            NamePanel.Visibility = Visibility.Visible;
            NameBox.Text = name;
            if (targets is not null)
            {
                TargetBox.ItemsSource = targets.ToList();
                TargetBox.SelectedItem = selected ?? TargetBox.Items[0];
            }
            else TargetBox.Visibility = Visibility.Collapsed;
        }
        Editor.Text = text;
        Loaded += (_, _) => (_withName ? (Control)NameBox : Editor).Focus();
    }

    public string ResultText => Editor.Text.Replace("\r\n", "\n");
    public string ResultName => NameBox.Text.Trim();
    public object? ResultTarget => TargetBox.SelectedItem;

    private void Revalidate() => IssuesList.ItemsSource = _validate(ResultText, _withName ? ResultName : "");
    private void Editor_TextChanged(object sender, TextChangedEventArgs e) => Revalidate();
    private void Name_Changed(object sender, TextChangedEventArgs e) => Revalidate();
    private void Ok_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
