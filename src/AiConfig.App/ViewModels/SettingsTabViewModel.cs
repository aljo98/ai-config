using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using AiConfig.App.Dialogs;
using AiConfig.Core.Settings;
using AiConfig.Core.Targets;

namespace AiConfig.App.ViewModels;

public sealed record SettingsFileRow(SettingsFile File, string Status, bool IsError)
{
    public string Name => File.DisplayName;
    public string Scope => File.ScopeText;
    public string Path => File.Path;
}

public sealed record PermissionVm(PermissionRow Row)
{
    public string Kind => Row.Kind;
    public string Rule => Row.Rule;
    public string Source => Row.Source.DisplayName + (Row.AlsoIn.Count > 0 ? $" (tudi: {string.Join(", ", Row.AlsoIn.Select(f => f.DisplayName))})" : "");
}

public sealed record HookVm(HookRow Row)
{
    public string Event => Row.Name.Length > 0 ? $"{Row.Event} · {Row.Name}" : Row.Event;
    public string Matcher => Row.Matcher;
    public string Command => Row.Command;
    public string Source => Row.Source.DisplayName;
    public string Flag => Row.Source.IsRepoShared ? "⚠ repo" : "";
}

public sealed record EnvVm(EnvRow Row)
{
    public string Key => Row.Key;
    public string Value => Row.MaskedValue;
    public string Source => Row.Source.DisplayName + (Row.Overrides.Count > 0 ? $" (prepiše: {string.Join(", ", Row.Overrides.Select(f => f.DisplayName))})" : "");
}

public sealed record OtherVm(SettingRow Row)
{
    public string Key => Row.Key;
    public string Value => Row.Value;
    // Objekte (npr. enabledPlugins) Claude Code lahko združi po ključih – zato "tudi v", ne "prepiše".
    public string Source => Row.Source.DisplayName + (Row.Overrides.Count > 0
        ? $" ({(Row.Value.StartsWith('{') ? "tudi v" : "prepiše")}: {string.Join(", ", Row.Overrides.Select(f => f.DisplayName))})" : "");
}

/// <summary>Faza 6: Claude Code settings.json (uporabnik, projekt, lokalno, upravljano) in efektivni pogled; hooki Antigravity (hooks.json).</summary>
public sealed partial class SettingsTabViewModel : ObservableObject
{
    private readonly Func<string?> _projectDir;
    private readonly BackupStore _backups = new(BackupStore.DefaultRoot);
    private IReadOnlyList<SettingsFile> _files = [];

    public SettingsTabViewModel(Func<string?> projectDir)
    {
        _projectDir = projectDir;
        Refresh();
    }

    public ObservableCollection<SettingsFileRow> Files { get; } = [];
    public ObservableCollection<PermissionVm> Permissions { get; } = [];
    public ObservableCollection<HookVm> Hooks { get; } = [];
    public ObservableCollection<EnvVm> Env { get; } = [];
    public ObservableCollection<OtherVm> Other { get; } = [];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(EditCommand), nameof(OpenFolderCommand))]
    private SettingsFileRow? _selectedFile;
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RemovePermissionCommand))]
    private PermissionVm? _selectedPermission;
    [ObservableProperty] private string _summary = "";

    private static Window? Owner => Application.Current?.MainWindow;

    [RelayCommand]
    private void Refresh()
    {
        var keep = SelectedFile?.File.Path;
        _files = [.. ClaudeSettings.Files(_projectDir()), .. AntigravityHooks.Files(_projectDir())];
        var eff = ClaudeSettings.Effective(_files);

        Files.Clear();
        foreach (var f in _files)
        {
            var err = eff.Errors.FirstOrDefault(e => e.File == f).Error;
            Files.Add(new SettingsFileRow(f, err is not null ? "Napaka: " + err : f.Exists ? "obstaja" : "ne obstaja", err is not null));
        }
        SelectedFile = Files.FirstOrDefault(r => r.File.Path == keep) ?? Files.FirstOrDefault(r => r.File.Exists) ?? Files.FirstOrDefault();

        Permissions.Clear(); foreach (var p in eff.Permissions) Permissions.Add(new PermissionVm(p));
        Hooks.Clear(); foreach (var h in eff.Hooks) Hooks.Add(new HookVm(h));
        Env.Clear(); foreach (var e in eff.Env) Env.Add(new EnvVm(e));
        Other.Clear(); foreach (var o in eff.Other) Other.Add(new OtherVm(o));

        var repoHooks = eff.Hooks.Count(h => h.Source.IsRepoShared);
        Summary = $"Claude Code – prednost: upravljano > lokalno > projekt > uporabnik. Dovoljenja se združijo (deny > ask > allow), env in ostale nastavitve prepiše višja raven, hooki se seštejejo. Antigravity ima samo hooke (hooks.json)."
                  + $"\n{eff.Permissions.Count} pravil · {eff.Hooks.Count} hookov{(repoHooks > 0 ? $" (⚠ {repoHooks} iz repozitorija)" : "")} · {eff.Env.Count} env · {eff.Other.Count} drugih nastavitev"
                  + (_projectDir() is null ? " · izberi projektno mapo v zavihku MCP za projektne/lokalne nastavitve" : "");
    }

    private bool HasFile() => SelectedFile is not null;

    [RelayCommand(CanExecute = nameof(HasFile))]
    private void Edit()
    {
        if (SelectedFile?.File is not { } f) return;
        if (!f.Writable) { Info($"{f.Path} upravlja organizacija – samo branje."); return; }
        var text = f.Exists ? File.ReadAllText(f.Path).Replace("\r\n", "\n") : "{\n}\n";
        var dlg = new TextEditWindow($"Uredi {f.DisplayName} · {f.ScopeText}", f.Path, text, (t, _) => ClaudeSettings.Validate(t, f.Tool)) { Owner = Owner };
        if (dlg.ShowDialog() != true) return;
        Run(() => ClaudeSettings.PlanSave(f, dlg.ResultText), $"Shrani {f.DisplayName}");
    }

    [RelayCommand]
    private void AddPermission()
    {
        var writable = _files.Where(f => f.Writable && f.IsClaude).ToList();
        var dlg = new PermissionWindow(writable, SelectedFile?.File is { Writable: true, IsClaude: true } s ? s : null) { Owner = Owner };
        if (dlg.ShowDialog() != true || dlg.File is null) return;
        Run(() => ClaudeSettings.PlanPermission(dlg.File, dlg.Kind, dlg.Rule, add: true), $"Dodaj {dlg.Kind}: {dlg.Rule}");
    }

    private bool HasPermission() => SelectedPermission is not null;

    [RelayCommand(CanExecute = nameof(HasPermission))]
    private void RemovePermission()
    {
        if (SelectedPermission?.Row is not { } r) return;
        Run(() => ClaudeSettings.PlanPermission(r.Source, r.Kind, r.Rule, add: false), $"Odstrani {r.Kind}: {r.Rule} iz {r.Source.DisplayName}");
    }

    [RelayCommand(CanExecute = nameof(HasFile))]
    private void OpenFolder()
    {
        if (SelectedFile?.File is not { } f) return;
        var dir = System.IO.Path.GetDirectoryName(f.Path)!;
        if (f.Exists) Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{f.Path}\"") { UseShellExecute = true });
        else if (Directory.Exists(dir)) Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
        else Info($"Mapa {dir} še ne obstaja.");
    }

    private void Run(Func<FilePlan> planner, string header)
    {
        FilePlan plan;
        try { plan = planner(); }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { Error(ex.Message); return; }
        var preview = new PreviewWindow(header, plan.Preview) { Owner = Owner };
        if (preview.ShowDialog() != true) return;
        try
        {
            var res = plan.Commit(_backups);
            Info($"Shranjeno: {res.FilePath}" + (res.BackupPath is not null ? $"\nVarnostna kopija: {res.BackupPath}" : ""));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Error($"Zapis ni uspel: {ex.Message}"); }
        Refresh();
    }

    private static void Info(string msg) => MessageBox.Show(Owner!, msg, "Nastavitve", MessageBoxButton.OK, MessageBoxImage.Information);
    private static void Error(string msg) => MessageBox.Show(Owner!, msg, "Nastavitve", MessageBoxButton.OK, MessageBoxImage.Error);
}
