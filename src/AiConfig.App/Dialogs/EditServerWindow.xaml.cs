using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Windows;
using AiConfig.Core.Targets;

namespace AiConfig.App.Dialogs;

public partial class EditServerWindow : Window
{
    private static readonly Regex NameRe = new(@"^[A-Za-z0-9][A-Za-z0-9_.\-]{0,63}$");

    public EditServerWindow(string title, string name, string json,
        IReadOnlyList<JsonSectionTarget> targets, JsonSectionTarget? selected, bool targetEditable)
    {
        InitializeComponent();
        Title = title;
        NameBox.Text = name;
        JsonBox.Text = json;
        TargetBox.ItemsSource = targets;
        TargetBox.SelectedItem = selected ?? targets.FirstOrDefault();
        TargetBox.IsEnabled = targetEditable;
        Loaded += (_, _) => (string.IsNullOrEmpty(name) ? NameBox : JsonBox).Focus();
    }

    public string ServerName { get; private set; } = "";
    public JsonObject? Entry { get; private set; }
    public JsonSectionTarget? Target { get; private set; }

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        ErrorText.Text = "";
        var name = NameBox.Text.Trim();
        if (!NameRe.IsMatch(name)) { ErrorText.Text = "Ime: črke, številke, _ . - (do 64 znakov)."; return; }
        if (TargetBox.SelectedItem is not JsonSectionTarget target) { ErrorText.Text = "Izberi cilj."; return; }
        try
        {
            var node = JsonNode.Parse(JsonBox.Text, documentOptions: new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
            });
            if (node is not JsonObject o) { ErrorText.Text = "JSON mora biti objekt { … }."; return; }
            if (o["command"] is null && o["url"] is null) { ErrorText.Text = "Vnos potrebuje 'command' (stdio) ali 'url' (http/sse)."; return; }
            Entry = o;
        }
        catch (JsonException ex)
        {
            ErrorText.Text = "Neveljaven JSON: " + ex.Message;
            return;
        }
        ServerName = name;
        Target = target;
        DialogResult = true;
    }
}
