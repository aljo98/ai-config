using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using AiConfig.App.Dialogs;
using AiConfig.Core.Library;
using AiConfig.Core.Targets;

namespace AiConfig.App.ViewModels;

public sealed record LibraryRowVm(LibraryItem Item, bool DiffersElsewhere, int Copies)
{
    public string Name => Item.Name;
    public string Where => Item.Location.DisplayName;
    public string Role => Item.Location.RoleText;
    public string Description => Item.Description.Length > 160 ? Item.Description[..160] + "…" : Item.Description;
    public string State => string.Join(" ", new[]
    {
        Item.IsLink ? "🔗" : null,
        Item.Issues.Count > 0 ? $"⚠{Item.Issues.Count}" : null,
        DiffersElsewhere ? "≠" : Copies > 1 ? "=" : null,
    }.Where(s => s is not null));
}

/// <summary>Faza 5: skilli ali agenti – globalno, lokalno (po mapi), knjižnice v repozitoriju.</summary>
public sealed partial class LibraryTabViewModel : ObservableObject
{
    private readonly Func<string?> _projectDir;
    private readonly BackupStore _backups = new(BackupStore.DefaultRoot);
    private List<LibraryRowVm> _all = [];

    public LibraryTabViewModel(LibraryKind kind, Func<string?> projectDir)
    {
        Kind = kind;
        _projectDir = projectDir;
        Refresh();
    }

    public LibraryKind Kind { get; }
    public string Noun => Kind == LibraryKind.Skill ? "skill" : "agent";
    public ObservableCollection<LibraryRowVm> Items { get; } = [];
    public ObservableCollection<LibraryLocation> Locations { get; } = [];
    public ObservableCollection<string> LocationFilter { get; } = [];

    [ObservableProperty] private string _filter = "";
    [ObservableProperty] private string _selectedLocationFilter = "vse";
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(EditCommand), nameof(InstallCommand), nameof(RemoveCommand), nameof(OpenFolderCommand))]
    private LibraryRowVm? _selected;
    [ObservableProperty] private string _detail = "";
    [ObservableProperty] private string _content = "";
    [ObservableProperty] private string _statusText = "";

    private static Window? Owner => Application.Current?.MainWindow;

    partial void OnFilterChanged(string value) => Apply();
    partial void OnSelectedLocationFilterChanged(string value) => Apply();

    partial void OnSelectedChanged(LibraryRowVm? value)
    {
        if (value is null) { Detail = ""; Content = ""; return; }
        var i = value.Item;
        var sb = new StringBuilder();
        sb.AppendLine($"{i.Location.DisplayName} ({i.Location.RoleText})");
        sb.AppendLine(i.FilePath);
        if (i.IsLink) sb.AppendLine($"🔗 povezava → {i.LinkTarget}");
        if (Kind == LibraryKind.Agent && i.Meta is { } m)
        {
            if (m.Get("model") is { Length: > 0 } model) sb.AppendLine($"model: {model}");
            var tools = m.GetList("tools");
            sb.AppendLine(tools.Count > 0 ? $"tools: {string.Join(", ", tools)}" : "tools: (vsa, podedovana)");
        }
        if (i.ExtraFiles.Count > 0) sb.AppendLine($"Dodatne datoteke ({i.ExtraFiles.Count}): {string.Join(", ", i.ExtraFiles.Take(6))}{(i.ExtraFiles.Count > 6 ? " …" : "")}");
        var others = _all.Where(r => r.Item.Name == i.Name && r.Item != i).ToList();
        foreach (var o in others) sb.AppendLine($"{(o.Item.Hash == i.Hash ? "=" : "≠")} tudi v {o.Item.Location.DisplayName}");
        foreach (var issue in i.Issues) sb.AppendLine("⚠ " + issue);
        Detail = sb.ToString().TrimEnd();
        try { Content = File.ReadAllText(i.FilePath); } catch (IOException ex) { Content = ex.Message; }
    }

    [RelayCommand]
    private void Refresh()
    {
        var keep = Selected?.Item.FilePath;
        var dir = _projectDir();
        Locations.Clear();
        foreach (var l in LibraryCatalog.Locations(Kind, dir)) Locations.Add(l);

        var items = Locations.SelectMany(l =>
        {
            try { return LibraryCatalog.Scan(l); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
        }).ToList();
        _all = items.Select(it =>
        {
            var same = items.Where(o => o.Name == it.Name).ToList();
            return new LibraryRowVm(it, same.Any(o => o.Hash != it.Hash), same.Count);
        }).ToList();

        var filterKeep = SelectedLocationFilter;
        LocationFilter.Clear();
        LocationFilter.Add("vse");
        foreach (var l in Locations) LocationFilter.Add(l.DisplayName);
        SelectedLocationFilter = LocationFilter.Contains(filterKeep) ? filterKeep : "vse";
        Apply();
        Selected = Items.FirstOrDefault(r => r.Item.FilePath == keep) ?? Items.FirstOrDefault();

        var missing = Locations.Where(l => !l.Exists).Select(l => l.DisplayName).ToList();
        StatusText = $"{_all.Count} {(Kind == LibraryKind.Skill ? "skillov" : "agentov")} v {Locations.Count(l => l.Exists)} mapah"
                     + (missing.Count > 0 ? $" · še ne obstaja: {string.Join(", ", missing)} (nastane ob namestitvi)" : "")
                     + (dir is null ? " · izberi projektno mapo v zavihku MCP za lokalne in repo mape" : "")
                     + $" · {DateTime.Now:HH:mm:ss}";
    }

    private void Apply()
    {
        var f = Filter.Trim();
        Items.Clear();
        foreach (var r in _all.Where(r =>
                     (SelectedLocationFilter == "vse" || r.Where == SelectedLocationFilter)
                     && (f.Length == 0 || r.Name.Contains(f, StringComparison.OrdinalIgnoreCase) || r.Item.Description.Contains(f, StringComparison.OrdinalIgnoreCase))))
            Items.Add(r);
    }

    private bool HasSelection() => Selected is not null;

    private IReadOnlyList<string> Validate(string text, string name, LocationRole role = LocationRole.Global, string tool = LibraryTools.Claude) =>
        LibraryCatalog.Validate(Kind, text, name, role: role, tool: tool);

    [RelayCommand]
    private void New()
    {
        var targets = Locations.Where(l => l.Writable).ToList();
        var name = Kind == LibraryKind.Skill ? "nov-skill" : "nov-agent";
        var dlg = new TextEditWindow($"Nov {Noun}", "Ime + cilj, nato vsebina (frontmatter name se mora ujemati z imenom).",
            LibraryCatalog.Template(Kind, name), (t, n) => Validate(t, n), name, targets,
            targets.FirstOrDefault(t => t.Role == LocationRole.Local) ?? targets.FirstOrDefault()) { Owner = Owner };
        if (dlg.ShowDialog() != true || dlg.ResultTarget is not LibraryLocation target) return;
        Run(() => LibraryOps.PlanCreate(target, dlg.ResultName, dlg.ResultText), $"Nov {Noun} '{dlg.ResultName}'");
    }

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void Edit()
    {
        if (Selected?.Item is not { } item) return;
        if (!item.Location.Writable)
        {
            Info($"{item.Location.DisplayName} je knjižnica v repozitoriju – uredi jo v urejevalniku kode ali jo najprej namesti (kopija).");
            return;
        }
        var expected = item.Folder is not null ? Path.GetFileName(item.Folder) : Path.GetFileNameWithoutExtension(item.FilePath);
        var dlg = new TextEditWindow($"Uredi '{item.Name}'", item.FilePath, File.ReadAllText(item.FilePath).Replace("\r\n", "\n"),
            (t, _) => Validate(t, expected, item.Location.Role, item.Location.Tool)) { Owner = Owner };
        if (dlg.ShowDialog() != true) return;
        Run(() => LibraryOps.PlanEdit(item, dlg.ResultText), $"Uredi '{item.Name}'");
    }

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void Install()
    {
        if (Selected?.Item is not { } item) return;
        var targets = Locations.Where(l => l.Writable && l != item.Location).ToList();
        if (targets.Count == 0) { Info("Ni drugih ciljev – izberi projektno mapo v zavihku MCP."); return; }
        var dlg = new InstallWindow(item, targets) { Owner = Owner };
        if (dlg.ShowDialog() != true || dlg.Target is null) return;
        Run(() => LibraryOps.PlanInstall(item, dlg.Target, dlg.TargetName, dlg.Mode),
            $"{(dlg.Mode == InstallMode.Link ? "Poveži" : "Kopiraj")} '{item.Name}' → {dlg.Target.DisplayName}");
    }

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void Remove()
    {
        if (Selected?.Item is not { } item) return;
        Run(() => LibraryOps.PlanRemove(item), $"Odstrani '{item.Name}' iz {item.Location.DisplayName}");
    }

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void OpenFolder()
    {
        if (Selected?.Item is not { } item) return;
        Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{item.FilePath}\"") { UseShellExecute = true });
    }

    private void Run(Func<FilePlan> planner, string header)
    {
        FilePlan plan;
        try { plan = planner(); }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException) { Error(ex.Message); return; }

        var preview = new PreviewWindow(header, plan.Preview) { Owner = Owner };
        if (preview.ShowDialog() != true) return;
        try
        {
            var res = plan.Commit(_backups);
            Info($"Narejeno: {res.FilePath}" + (res.BackupPath is not null ? $"\nVarnostna kopija: {res.BackupPath}" : "")
                 + "\n\nClaude Code prebere skille in agente ob začetku seje.");
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            Error($"Ni uspelo: {ex.Message}");
        }
        Refresh();
    }

    private static void Info(string msg) => MessageBox.Show(Owner!, msg, "AI Config", MessageBoxButton.OK, MessageBoxImage.Information);
    private static void Error(string msg) => MessageBox.Show(Owner!, msg, "AI Config", MessageBoxButton.OK, MessageBoxImage.Error);
}
