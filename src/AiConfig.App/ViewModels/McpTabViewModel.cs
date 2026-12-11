using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using AiConfig.Core.Mcp;
using AiConfig.Core.Targets;
using Microsoft.Win32;

namespace AiConfig.App.ViewModels;

public sealed record TargetStatusVm(string Name, string Scope, string Path, string Status, int Count, bool IsError);

public sealed partial class OccurrenceVm(McpOccurrence occ) : ObservableObject
{
    public McpOccurrence Occurrence { get; } = occ;
    public string TargetName => Occurrence.Target.DisplayName;
    public string FilePath => Occurrence.Target.FilePath;
    public string Transport => Occurrence.Def.Transport.ToString().ToLowerInvariant();
    public bool IsStdio => Occurrence.Def.Transport == McpTransport.Stdio;
    public string MaskedJson => SecretMask.MaskedJson(Occurrence.Def);

    [ObservableProperty] private string _testStatus = "";
}

public sealed record ServerRowVm(McpInventoryItem Item)
{
    public string Name => Item.Name;
    public string Transport => string.Join("/", Item.Occurrences.Select(o => o.Def.Transport.ToString().ToLowerInvariant()).Distinct());
    public string Where => Item.Where;
    public int Count => Item.Occurrences.Count;
    public string DiffMark => Item.Differs ? "⚠ različno" : "";
    public string Summary => SecretMaskSummary(Item.Occurrences[0].Def);

    private static string SecretMaskSummary(McpServerDef d) =>
        d.Transport == McpTransport.Stdio ? $"{d.Command} {string.Join(' ', SecretMask.Args(d.Args))}".Trim() : d.Url ?? "";
}

public sealed partial class McpTabViewModel : ObservableObject
{
    private readonly AppSettings _settings;
    private readonly TrustStore _trust;
    private string? _projectForTests;
    private IReadOnlyList<JsonSectionTarget> _targets = [];

    public McpTabViewModel(AppSettings settings)
    {
        _settings = settings;
        _trust = new TrustStore(settings.TrustedFiles);
        // Brez shranjene mape: repozitorij, v katerem teče aplikacija (najde .vscode/mcp.json).
        _projectDir = settings.LastProjectDir ?? TargetCatalog.DetectProjectDir() ?? "";
        Refresh();
    }

    /// <summary>Po vsaki osvežitvi (nova projektna mapa) – drugi zavihki se osvežijo.</summary>
    public event Action<string?>? ProjectDirApplied;

    public ObservableCollection<TargetStatusVm> Targets { get; } = [];
    public ObservableCollection<ServerRowVm> Servers { get; } = [];
    public ObservableCollection<OccurrenceVm> Occurrences { get; } = [];

    [ObservableProperty] private string _projectDir;
    [ObservableProperty] private string _filter = "";
    [ObservableProperty] private ServerRowVm? _selectedServer;
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(TestCommand), nameof(EditCommand), nameof(CopyCommand), nameof(RemoveCommand), nameof(MoveSecretsCommand))]
    private OccurrenceVm? _selectedOccurrence;
    [ObservableProperty] private string _diffText = "";
    [ObservableProperty] private string _testOutput = "";
    [ObservableProperty] private string _statusText = "";
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(TestCommand), nameof(TestAllCommand))]
    private bool _isTesting;

    private List<ServerRowVm> _allRows = [];

    partial void OnFilterChanged(string value) => ApplyFilter();

    partial void OnSelectedServerChanged(ServerRowVm? value)
    {
        Occurrences.Clear();
        if (value is null) { SelectedOccurrence = null; DiffText = ""; return; }
        foreach (var o in value.Item.Occurrences) Occurrences.Add(new OccurrenceVm(o));
        SelectedOccurrence = Occurrences.FirstOrDefault();
        DiffText = BuildDiffText(value.Item);
    }

    [RelayCommand]
    private void Browse()
    {
        var dlg = new OpenFolderDialog
        {
            Title = "Izberi projektno mapo",
            InitialDirectory = Directory.Exists(ProjectDir) ? ProjectDir : null,
        };
        if (dlg.ShowDialog() == true)
        {
            ProjectDir = dlg.FolderName;
            Refresh();
        }
    }

    [RelayCommand]
    private void Refresh()
    {
        var dir = string.IsNullOrWhiteSpace(ProjectDir) ? null : ProjectDir.Trim();
        if (dir is not null && !Directory.Exists(dir))
        {
            StatusText = $"Mapa ne obstaja: {dir} – prikazani so samo globalni cilji.";
            dir = null;
        }
        else if (dir is not null)
        {
            // Prazno polje (npr. prvi zagon izven repozitorija) ne prepiše zadnje izbrane mape.
            _settings.LastProjectDir = dir;
            _settings.Save();
        }
        _projectForTests = dir;

        _targets = TargetCatalog.For(dir);
        var loaded = TargetCatalog.All(dir).Select(t => (Target: t, Snapshot: t.Load())).ToList();

        Targets.Clear();
        foreach (var (t, s) in loaded)
        {
            var status = s.Error is not null ? "Napaka: " + s.Error : !s.Exists ? "ne obstaja" : $"{s.Servers.Count} strežnikov";
            Targets.Add(new TargetStatusVm(t.DisplayName, t.Scope == ConfigScope.Global ? "globalno" : "lokalno",
                s.FilePath, status, s.Servers.Count, s.Error is not null));
        }

        var keep = SelectedServer?.Name;
        _allRows = McpInventory.Build(loaded).Select(i => new ServerRowVm(i)).ToList();
        ApplyFilter();
        SelectedServer = Servers.FirstOrDefault(s => s.Name == keep) ?? Servers.FirstOrDefault();

        ProjectDirApplied?.Invoke(dir);
        if (dir is not null || string.IsNullOrWhiteSpace(ProjectDir))
            StatusText = $"{_allRows.Count} strežnikov v {loaded.Count(l => l.Snapshot.Exists)} od {loaded.Count} ciljev · prebrano {DateTime.Now:HH:mm:ss}";
    }

    private void ApplyFilter()
    {
        var f = Filter.Trim();
        Servers.Clear();
        foreach (var r in _allRows.Where(r => f.Length == 0
                     || r.Name.Contains(f, StringComparison.OrdinalIgnoreCase)
                     || r.Where.Contains(f, StringComparison.OrdinalIgnoreCase)))
            Servers.Add(r);
    }

    private bool CanTest() => !IsTesting && SelectedOccurrence is not null;

    [RelayCommand(CanExecute = nameof(CanTest))]
    private async Task TestAsync()
    {
        if (SelectedOccurrence is not { } occ) return;
        if (!ConfirmTrust(occ.Occurrence)) { TestOutput = "Test preklican – ukaz iz projektne datoteke ni bil potrjen."; return; }
        IsTesting = true;
        try
        {
            TestOutput = $"Testiram {occ.Occurrence.Def.Name} ({occ.TargetName}) …";
            var res = await RunTest(occ);
            TestOutput = Format(occ, res);
        }
        finally { IsTesting = false; }
    }

    private bool CanTestAll() => !IsTesting;

    [RelayCommand(CanExecute = nameof(CanTestAll))]
    private async Task TestAllAsync()
    {
        IsTesting = true;
        var sb = new StringBuilder();
        try
        {
            var stdio = _allRows.SelectMany(r => r.Item.Occurrences).ToList();
            // Nepotrjene projektne datoteke (.mcp.json, .vscode/mcp.json) pri "Testiraj vse" preskočimo.
            var all = stdio.Where(o => _trust.IsTrusted(o.Target)).ToList();
            var untrusted = stdio.Count - all.Count;
            var i = 0;
            foreach (var o in all)
            {
                TestOutput = sb + $"[{++i}/{all.Count}] {o.Def.Name} ({o.Target.DisplayName}) …";
                var vm = Occurrences.FirstOrDefault(x => x.Occurrence == o) ?? new OccurrenceVm(o);
                var res = await RunTest(vm);
                sb.AppendLine(res.Success
                    ? $"✔ {o.Def.Name,-28} {o.Target.DisplayName,-32} {res.Tools.Count,3} orodij  {res.Duration.TotalSeconds,5:0.0} s"
                    : $"✖ {o.Def.Name,-28} {o.Target.DisplayName,-32} {res.Error}");
            }
            if (untrusted > 0) sb.AppendLine($"(preskočenih {untrusted} iz nepotrjenih projektnih datotek – potrdi jih s posameznim testom)");
            TestOutput = sb.ToString();
        }
        finally { IsTesting = false; }
    }

    /// <summary>
    /// Ukazi iz deljenih projektnih datotek so lahko podtaknjeni (kloniran repo). Pred zagonom pokažemo
    /// točen ukaz, argumente (zakrite) in ključe env; potrditev velja za trenutno vsebino datoteke.
    /// </summary>
    private bool ConfirmTrust(McpOccurrence o)
    {
        if (_trust.IsTrusted(o.Target)) return true;
        var d = o.Def;
        var exe = d.Transport == McpTransport.Stdio ? StdioMcpTester.ResolveExecutable(d.Command ?? "") ?? d.Command : d.Url;
        var msg = new StringBuilder()
            .AppendLine($"Strežnik '{d.Name}' je definiran v projektni datoteki:")
            .AppendLine(o.Target.FilePath).AppendLine()
            .AppendLine(d.Transport == McpTransport.Stdio ? "Test bo zagnal:" : "Test bo poslal zahteve (z glavami iz datoteke) na:")
            .AppendLine($"  {exe}")
            .AppendLine($"  {string.Join(' ', SecretMask.Args(d.Args))}")
            .AppendLine(d.Env.Count > 0 ? $"  env: {string.Join(", ", d.Env.Keys)}" : "  env: (brez)")
            .AppendLine(d.Headers.Count > 0 ? $"  glave: {string.Join(", ", d.Headers.Keys)}" : "")
            .AppendLine()
            .AppendLine("Zaupaš tej datoteki? Potrditev velja, dokler se vsebina datoteke ne spremeni.")
            .ToString();
        var ok = System.Windows.MessageBox.Show(msg, "Potrdi zagon ukaza iz projekta",
            System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Warning,
            System.Windows.MessageBoxResult.No) == System.Windows.MessageBoxResult.Yes;
        if (ok)
        {
            _trust.Trust(o.Target);
            _settings.Save();
        }
        return ok;
    }

    private async Task<McpTestResult> RunTest(OccurrenceVm occ)
    {
        occ.TestStatus = "…";
        var res = await Task.Run(() => McpTester.TestAsync(occ.Occurrence.Def, _projectForTests, TimeSpan.FromSeconds(45)));
        occ.TestStatus = res.Success ? $"✔ {res.Tools.Count} orodij" : res.RequiresAuth ? "🔒 prijava" : "✖ napaka";
        return res;
    }

    private static string Format(OccurrenceVm occ, McpTestResult r)
    {
        var sb = new StringBuilder();
        sb.AppendLine(r.Success
            ? $"✔ OK  {r.Duration.TotalSeconds:0.00} s  ·  {r.ServerName} {r.ServerVersion}  ·  protokol {r.ProtocolVersion}"
            : $"✖ NAPAKA  {r.Duration.TotalSeconds:0.00} s  ·  {r.Error}");
        sb.AppendLine($"Cilj: {occ.TargetName}");
        if (r.ResolvedCommand is not null) sb.AppendLine($"Ukaz: {r.ResolvedCommand}");
        if (r.Success)
        {
            sb.AppendLine();
            sb.AppendLine($"Orodja ({r.Tools.Count}):");
            foreach (var t in r.Tools) sb.AppendLine("  · " + t);
        }
        if (!string.IsNullOrWhiteSpace(r.Stderr))
        {
            sb.AppendLine();
            sb.AppendLine("--- stderr ---");
            sb.Append(r.Stderr);
        }
        return sb.ToString();
    }

    private static string BuildDiffText(McpInventoryItem item)
    {
        if (item.Occurrences.Count < 2) return "";
        if (!item.Differs) return $"Definicija je enaka v vseh {item.Occurrences.Count} ciljih.";
        var baseOcc = item.Occurrences[0];
        var sb = new StringBuilder($"Razlike glede na {baseOcc.Target.DisplayName}:");
        foreach (var o in item.Occurrences.Skip(1))
        {
            var f = McpDiff.ChangedFields(baseOcc.Def, o.Def);
            sb.AppendLine().Append($"  {o.Target.DisplayName}: ").Append(f.Count == 0 ? "enako" : string.Join(", ", f));
        }
        return sb.ToString();
    }
}
