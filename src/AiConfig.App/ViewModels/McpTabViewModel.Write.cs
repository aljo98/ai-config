using System.ComponentModel;
using System.IO;
using System.Text;
using System.Text.Json.Nodes;
using System.Windows;
using CommunityToolkit.Mvvm.Input;
using AiConfig.App.Dialogs;
using AiConfig.Core.Mcp;
using AiConfig.Core.Secrets;
using AiConfig.Core.Targets;

namespace AiConfig.App.ViewModels;

/// <summary>Faza 2: urejanje, kopiranje, odstranitev, premik skrivnosti, varnostne kopije.</summary>
public sealed partial class McpTabViewModel
{
    private readonly BackupStore _backups = new(BackupStore.DefaultRoot);
    private static Window? Owner => Application.Current?.MainWindow;

    private bool HasSelection() => SelectedOccurrence is not null;

    private JsonSectionTarget? SelectedTarget => SelectedOccurrence?.Occurrence.Target as JsonSectionTarget;

    /// <summary>Cilj brez urejanja v tem zavihku (Codex config.toml) – razloži, namesto da gumb ne naredi nič.</summary>
    private bool ReadOnlyTarget()
    {
        if (SelectedOccurrence is null || SelectedTarget is not null) return false;
        Info($"{SelectedOccurrence.TargetName} je TOML datoteka: tukaj jo aplikacija bere, testira in kopira v druge cilje. " +
             "Baze sql-anywhere urediš v zavihku SQL Anywhere baze, ostalo ročno v " + SelectedOccurrence.FilePath + ".");
        return true;
    }

    // ---------------- Nov / uredi / kopiraj / odstrani ----------------

    [RelayCommand]
    private void New()
    {
        const string template = """
        {
          "type": "stdio",
          "command": "node",
          "args": ["pot/do/server.js"],
          "env": {}
        }
        """;
        var dlg = new EditServerWindow("Nov MCP strežnik", "", template, _targets, SelectedTarget, targetEditable: true) { Owner = Owner };
        if (dlg.ShowDialog() != true) return;
        var (entry, warn) = PlaceholderConverter.Convert(dlg.Entry!, dlg.Target!);
        PreviewAndCommit($"Dodaj strežnik '{dlg.ServerName}'", dlg.Target!, [new McpEdit.Upsert(dlg.ServerName, entry)], warn);
    }

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void Edit()
    {
        if (ReadOnlyTarget()) return;
        if (SelectedTarget is not { } target || SelectedOccurrence is not { } occ) return;
        var name = occ.Occurrence.Def.Name;
        var raw = target.RawEntry(name);
        if (raw is null) { Info("Vnosa na disku ni več – osveži seznam."); return; }

        var masked = SecretMask.MaskedJson(McpServerDef.FromJson(name, raw));
        var dlg = new EditServerWindow($"Uredi '{name}' · {target.DisplayName}", name, masked, _targets, target, targetEditable: false) { Owner = Owner };
        if (dlg.ShowDialog() != true) return;

        var entry = SecretMask.Unmask(dlg.Entry!, raw);
        var edits = new List<McpEdit>();
        if (dlg.ServerName != name) edits.Add(new McpEdit.Remove(name));
        edits.Add(new McpEdit.Upsert(dlg.ServerName, entry));
        PreviewAndCommit(dlg.ServerName != name ? $"Preimenuj '{name}' → '{dlg.ServerName}'" : $"Uredi '{name}'", target, edits);
    }

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void Copy()
    {
        if (SelectedOccurrence is not { } occ) return;
        var source = occ.Occurrence.Target;
        var name = occ.Occurrence.Def.Name;
        // JSON cilj: sveže z diska; Codex (TOML): vnos, kot je bil prebran.
        var raw = SelectedTarget is { } jsonSource ? jsonSource.RawEntry(name) : occ.Occurrence.Def.Raw;
        if (raw is null) { Info("Vnosa na disku ni več – osveži seznam."); return; }

        var others = _targets.Where(t => t.Id != source.Id).ToList();
        if (others.Count == 0) { Info("Ni drugih ciljev. Izberi projektno mapo za lokalne cilje."); return; }
        var preferred = others.FirstOrDefault(t => !t.Load().Servers.Any(s => s.Name == name)) ?? others[0];

        var masked = SecretMask.MaskedJson(McpServerDef.FromJson(name, raw));
        var dlg = new EditServerWindow($"Kopiraj '{name}' iz {source.DisplayName}", name, masked, others, preferred, targetEditable: true) { Owner = Owner };
        if (dlg.ShowDialog() != true) return;

        var (entry, warn) = PlaceholderConverter.Convert(SecretMask.Unmask(dlg.Entry!, raw), dlg.Target!);
        var exists = dlg.Target!.Load().Servers.Any(s => s.Name == dlg.ServerName);
        var extra = exists ? warn.Prepend($"'{dlg.ServerName}' v {dlg.Target.DisplayName} že obstaja – vnos bo zamenjan.") : warn;
        PreviewAndCommit($"Kopiraj '{name}' → {dlg.Target.DisplayName}", dlg.Target, [new McpEdit.Upsert(dlg.ServerName, entry)], extra);
    }

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void Remove()
    {
        if (ReadOnlyTarget()) return;
        if (SelectedTarget is not { } target || SelectedOccurrence is not { } occ) return;
        var name = occ.Occurrence.Def.Name;
        PreviewAndCommit($"Odstrani '{name}' iz {target.DisplayName}", target, [new McpEdit.Remove(name)]);
    }

    // ---------------- Premik skrivnosti ----------------

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void MoveSecrets()
    {
        if (ReadOnlyTarget()) return;
        if (SelectedTarget is not { } target || SelectedOccurrence is not { } occ) return;
        var def = occ.Occurrence.Def;
        if (!target.IsRepoShared || target.EnvPlaceholder("X") is null)
        {
            Info($"{target.DisplayName} je tvoja zasebna datoteka (ni v repozitoriju) ali ne podpira sklicev ${{…}} – premik ni potreben/možen.");
            return;
        }
        var moves = SecretMover.Find(def);
        if (moves.Count == 0) { Info("V env/headers tega strežnika ni skrivnosti v odprtem besedilu."); return; }
        var raw = target.RawEntry(def.Name);
        if (raw is null) { Info("Vnosa na disku ni več – osveži seznam."); return; }

        var env = new WindowsUserEnvironment();
        JsonObject entry;
        IReadOnlyList<(SecretMove Move, string Value)> values;
        try { (entry, values) = SecretMover.Prepare(target, raw, moves, env); }
        catch (InvalidOperationException ex) { Error(ex.Message); return; }

        var list = string.Join("\n", moves.Select(m => $"  {m.Section}.{m.Key}  →  {target.EnvPlaceholder(m.VarName)}"));
        var warn = new[]
        {
            "Po potrditvi: vrednosti gredo v Windows Credential Manager (AiConfig/…) in v uporabniške spremenljivke okolja (HKCU\\Environment).",
            "Odpri nov terminal / znova zaženi VS Code in Claude Code, da vidijo nove spremenljivke.",
            "Vrednost ostane v varnostni kopiji in v zgodovini gita – če je bila že commitana, jo zamenjaj (rotiraj).",
        };
        PreviewAndCommit($"Premakni skrivnosti iz '{def.Name}':\n{list}", target, [new McpEdit.Upsert(def.Name, entry)], warn,
            beforeCommit: () => SecretMover.Persist(values, new WindowsCredentialStore(), env));
    }

    // ---------------- Varnostne kopije ----------------

    [RelayCommand]
    private void Backups()
    {
        var dlg = new BackupsWindow(_backups) { Owner = Owner };
        dlg.ShowDialog();
        if (dlg.Restored) Refresh();
    }

    // ---------------- Skupno ----------------

    private void PreviewAndCommit(string header, JsonSectionTarget target, IReadOnlyList<McpEdit> edits,
        IEnumerable<string>? extraWarnings = null, Action? beforeCommit = null)
    {
        WritePlan plan;
        try { plan = ConfigWriter.Plan(target, edits); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidDataException)
        {
            Error($"Datoteke ni mogoče prebrati: {ex.Message}");
            return;
        }

        var preview = new PreviewWindow(header, plan.ToPreview(), extraWarnings) { Owner = Owner };
        if (preview.ShowDialog() != true) return;

        var wasTrusted = _trust.IsTrusted(target);
        try
        {
            beforeCommit?.Invoke();
            var res = ConfigWriter.Commit(plan, _backups);
            // Lastni zapis ne sme razveljaviti že dane potrditve (vsebino je uporabnik pravkar videl).
            if (wasTrusted && target.IsRepoShared) { _trust.Trust(target); _settings.Save(); }

            var sb = new StringBuilder($"Shranjeno: {res.FilePath}");
            if (res.BackupPath is not null) sb.Append($"\nVarnostna kopija: {res.BackupPath}");
            if (res.Merged) sb.Append("\nDatoteka se je vmes spremenila – spremembe so uveljavljene na sveži vsebini.");
            if (target.AfterWriteHint is { } hint) sb.Append("\n\n").Append(hint);
            StatusText = $"Shranjeno v {target.DisplayName} · {DateTime.Now:HH:mm:ss}";
            Info(sb.ToString());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException)
        {
            Error($"Zapis ni uspel: {ex.Message}");
        }
        Refresh();
    }

    private static void Info(string msg) =>
        MessageBox.Show(Owner!, msg, "AI Config", MessageBoxButton.OK, MessageBoxImage.Information);

    private static void Error(string msg) =>
        MessageBox.Show(Owner!, msg, "AI Config", MessageBoxButton.OK, MessageBoxImage.Error);
}
