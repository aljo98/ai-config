using System.Windows;
using AiConfig.Core.Targets;

namespace AiConfig.App.Dialogs;

public partial class PreviewWindow : Window
{
    public PreviewWindow(string header, ChangePreview preview, IEnumerable<string>? extraWarnings = null)
    {
        InitializeComponent();
        HeaderText.Text = header;
        PathText.Text = $"{preview.TargetName} · {preview.FilePath}" + (preview.Summary.Length > 0 ? $"\n{preview.Summary}" : "");
        WarningsList.ItemsSource = (extraWarnings ?? []).Concat(preview.Warnings).Distinct().ToList();
        DiffBox.Text = preview.MaskedDiff;
        if (!preview.HasChanges)
        {
            SaveButton.IsEnabled = false;
            HeaderText.Text += " – ni sprememb";
        }
    }

    private void Save_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
