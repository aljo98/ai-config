using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Text;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using AiConfig.App.Dialogs;
using AiConfig.Core.Secrets;
using AiConfig.Core.Sql;
using AiConfig.Core.Targets;

namespace AiConfig.App.ViewModels;

public sealed partial class DbRowVm : ObservableObject
{
    [ObservableProperty] private string _alias = "";
    [ObservableProperty] private string _label = "";
    [ObservableProperty] private string _role = "both";
    [ObservableProperty] private string _host = "";
    [ObservableProperty] private int _port = 2642;
    [ObservableProperty] private string _name = "";
    [ObservableProperty] private string _engine = "";
    [ObservableProperty] private string _driver = "";
    [ObservableProperty] private string _user = "";
    [ObservableProperty] private bool _readOnly = true;
    [ObservableProperty] private int _maxConnections = 5;
    [ObservableProperty] private bool _hasPassword;
    [ObservableProperty] private string _newPassword = "";
    [ObservableProperty] private string _testStatus = "";

    public string PasswordState => NewPassword.Length > 0 ? "novo" : HasPassword ? "✓" : "manjka";
    public string Endpoint => Host.Contains("SERVER") || Port == 0 ? $"ServerName={Host}" : $"{Host}:{Port}";
    public static IReadOnlyList<string> Roles { get; } = ["both", "metadata", "data"];

    partial void OnNewPasswordChanged(string value) => OnPropertyChanged(nameof(PasswordState));
    partial void OnHostChanged(string value) => OnPropertyChanged(nameof(Endpoint));
    partial void OnPortChanged(int value) => OnPropertyChanged(nameof(Endpoint));

    public static DbRowVm From(SqlDatabase d) => new()
    {
        Alias = d.Alias, Label = d.Label, Role = d.Role, Host = d.Host, Port = d.Port, Name = d.Name, Engine = d.Engine,
        Driver = d.Driver, User = d.User, ReadOnly = d.ReadOnly, MaxConnections = d.MaxConnections, HasPassword = d.HasPassword,
    };

    public SqlDatabase ToModel() => new()
    {
        Alias = Alias.Trim(), Label = Label, Role = Role, Host = Host.Trim(), Port = Port, Name = Name.Trim(), Engine = Engine.Trim(),
        Driver = Driver.Trim(), User = User.Trim(), ReadOnly = ReadOnly, MaxConnections = MaxConnections, HasPassword = HasPassword,
        NewPassword = NewPassword.Length > 0 ? NewPassword : null,
    };
}

/// <summary>Faza 3: baze MCP sql-anywhere po virih (env blok MCP vnosov).</summary>
public sealed partial class SqlTabViewModel : ObservableObject
{
    private readonly AppSettings _settings;
    private readonly Func<string?> _projectDir;
    private readonly TrustStore _trust;
    private readonly HashSet<string> _sqlTestConsents = new(StringComparer.Ordinal);
    private readonly BackupStore _backups = new(BackupStore.DefaultRoot);
    private readonly ISecretStore _secrets = new WindowsCredentialStore();
    private readonly IUserEnvironment _userEnv = new WindowsUserEnvironment();
    private bool _loading;

    public SqlTabViewModel(AppSettings settings, Func<string?> projectDir)
    {
        _settings = settings;
        _projectDir = projectDir;
        _trust = new TrustStore(settings.TrustedFiles);
        Refresh();
    }

    public ObservableCollection<ISqlDbSource> Sources { get; } = [];
    public ObservableCollection<DbRowVm> Databases { get; } = [];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AddCommand), nameof(AddInstanceCommand))]
    private ISqlDbSource? _selectedSource;
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RemoveCommand), nameof(TestCommand))]
    private DbRowVm? _selectedDb;
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand), nameof(DiscardCommand))]
    private bool _isDirty;
    [ObservableProperty] private string _sourceInfo = "";
    [ObservableProperty] private string _testOutput = "";
    [ObservableProperty] private string _statusText = "";
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(TestCommand))]
    private bool _isTesting;

    private static Window? Owner => Application.Current?.MainWindow;

    partial void OnSelectedSourceChanged(ISqlDbSource? oldValue, ISqlDbSource? newValue)
    {
        if (_loading) return;
        if (IsDirty && oldValue is not null && !ConfirmDiscard())
        {
            _loading = true;
            SelectedSource = oldValue; // vrni izbiro
            _loading = false;
            return;
        }
        LoadDatabases();
    }

    private bool ConfirmDiscard() =>
        MessageBox.Show(Owner!, "Neshranjene spremembe baz bodo izgubljene. Nadaljujem?", "SQL Anywhere baze",
            MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;

    [RelayCommand]
    private void Refresh()
    {
        if (IsDirty && !ConfirmDiscard()) return;
        var keep = SelectedSource?.Id;
        var dir = _projectDir();
        _loading = true;
        Sources.Clear();
        foreach (var s in SqlSources.Discover(dir, TargetCatalog.All(dir), _secrets, _userEnv)) Sources.Add(s);
        SelectedSource = Sources.FirstOrDefault(s => s.Id == keep) ?? Sources.FirstOrDefault();
        _loading = false;
        LoadDatabases();
        StatusText = Sources.Count == 0
            ? "Ni virov: ni najdenega MCP vnosa, ki zaganja mcp-sqlanywhere (Claude Desktop, Claude Code, VS Code, ChatGPT/Codex, Grok CLI)."
            : $"{Sources.Count} virov · prebrano {DateTime.Now:HH:mm:ss}";
    }

    private void LoadDatabases()
    {
        foreach (var d in Databases) d.PropertyChanged -= RowChanged;
        Databases.Clear();
        TestOutput = "";
        if (SelectedSource is not { } src) { SourceInfo = ""; IsDirty = false; return; }

        var env = src.ReadEnv();
        foreach (var d in SqlDbConfig.Read(env))
        {
            var row = DbRowVm.From(d);
            row.PropertyChanged += RowChanged;
            Databases.Add(row);
        }
        SelectedDb = Databases.FirstOrDefault();
        IsDirty = false;

        var other = env.Keys.Where(k => k.StartsWith("LOCAL_", StringComparison.Ordinal) || k is "REMOTE_DB_HOST").Select(k => k.Split('_')[0] + "_" + k.Split('_')[1]).Distinct().ToList();
        SourceInfo = $"Instanca: {src.Instance}\nDatoteka: {src.FilePath}"
                     + (src.IsRepoShared ? "\nDeljena datoteka (repo): gesla gredo v Credential Manager + uporabniško spremenljivko, v datoteki ostane ${…}." : "")
                     + (other.Count > 0 ? $"\nDrugi ključi (LOCAL_*, stari REMOTE_DB_*) ostanejo nedotaknjeni." : "");
    }

    private void RowChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(DbRowVm.TestStatus) or nameof(DbRowVm.PasswordState) or nameof(DbRowVm.Endpoint)) return;
        IsDirty = true;
    }

    private bool HasSource() => SelectedSource is not null;

    [RelayCommand(CanExecute = nameof(HasSource))]
    private void Add()
    {
        if (SelectedSource is null) return;
        var n = 1;
        while (Databases.Any(d => d.Alias == $"baza{n}")) n++;
        var row = new DbRowVm { Alias = $"baza{n}", Driver = OdbcTester.DefaultDriver };
        row.PropertyChanged += RowChanged;
        Databases.Add(row);
        SelectedDb = row;
        IsDirty = true;
    }

    private bool HasDb() => SelectedDb is not null;

    [RelayCommand(CanExecute = nameof(HasDb))]
    private void Remove()
    {
        if (SelectedDb is not { } row) return;
        row.PropertyChanged -= RowChanged;
        var i = Databases.IndexOf(row);
        Databases.Remove(row);
        SelectedDb = Databases.Count == 0 ? null : Databases[Math.Min(i, Databases.Count - 1)];
        IsDirty = true;
    }

    [RelayCommand(CanExecute = nameof(IsDirty))]
    private void Discard() => LoadDatabases();

    [RelayCommand(CanExecute = nameof(IsDirty))]
    private void Save()
    {
        if (SelectedSource is not { } src) return;
        SqlSourcePlan plan;
        try
        {
            var updates = SqlDbConfig.PlanUpdate(src.ReadEnv(), Databases.Select(d => d.ToModel()).ToList());
            plan = src.Plan(updates);
        }
        catch (SqlConfigException ex) { Error(ex.Message); return; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or InvalidDataException
                                       or System.Text.Json.JsonException)
        {
            Error(ex.Message);
            return;
        }

        var preview = new PreviewWindow($"Shrani baze · {src.DisplayName}", plan.Preview) { Owner = Owner };
        if (preview.ShowDialog() != true) return;

        var target = (src as McpEnvSource)?.Target;
        var wasTrusted = target is null || _trust.IsTrusted(target);
        try
        {
            var res = plan.Commit(_backups);
            if (target is not null && target.IsRepoShared && wasTrusted) { _trust.Trust(target); _settings.Save(); }
            var sb = new StringBuilder($"Shranjeno: {res.FilePath}");
            if (res.BackupPath is not null) sb.Append($"\nVarnostna kopija: {res.BackupPath}");
            if (res.Merged) sb.Append("\nDatoteka se je vmes spremenila – spremembe so uveljavljene na sveži vsebini.");
            if (target?.AfterWriteHint is { } hint) sb.Append("\n\n").Append(hint);
            if (src is TomlEnvSource) sb.Append("\n\nOrodje prebere config.toml ob zagonu – znova zaženi aplikacijo / novo sejo.");
            Info(sb.ToString());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException)
        {
            Error($"Zapis ni uspel: {ex.Message}");
        }
        IsDirty = false;
        LoadDatabases();
    }

    private bool CanAddInstance() => SelectedSource is not null;

    [RelayCommand(CanExecute = nameof(CanAddInstance))]
    private void AddInstance()
    {
        if (SelectedSource is not { } src) return;
        if (IsDirty && !ConfirmDiscard()) return;
        if (SqlSources.McpEntry(src) is null)
        {
            Error("Izbrani vir ni MCP vnos. Izberi vir iz Claude Desktop, VS Code, Codex, MiniMax …");
            return;
        }

        var srcTarget = (src as McpEnvSource)?.Target;
        var candidates = TargetCatalog.For(_projectDir())
            .Where(t => srcTarget is null || t.Id != srcTarget.Id || t.FilePath != srcTarget.FilePath)
            .Select(t =>
            {
                var s = t.Load();
                var sql = s.Servers.Where(SqlSources.IsSqlAnywhere).Select(x => x.Name).ToList();
                var note = s.Error is not null ? "napaka v datoteki" : !s.Exists ? "datoteka bo ustvarjena"
                         : sql.Count > 0 ? "že ima: " + string.Join(", ", sql) : "brez sql-anywhere";
                return (Target: t, Note: note, Has: sql.Count > 0, Bad: s.Error is not null);
            })
            .Where(c => !c.Bad)
            .OrderBy(c => c.Has)
            .Select(c => (c.Target, c.Note)).ToList();
        if (candidates.Count == 0) { Info("Ni drugih ciljev."); return; }

        var name = (src as McpEnvSource)?.ServerName ?? "sql-anywhere";
        var dlg = new ChooseTargetWindow("Dodaj sql-anywhere instanco",
            $"Kopija vira {src.DisplayName}: isti ukaz in vse baze. Instanca v cilju je nato ločena – spremembe baz veljajo samo zanjo.",
            candidates, name) { Owner = Owner };
        if (dlg.ShowDialog() != true) return;

        SqlSourcePlan plan;
        try { plan = SqlSources.PlanAddInstance(src, dlg.Target!, dlg.ServerName, _secrets, _userEnv); }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or System.Text.Json.JsonException) { Error(ex.Message); return; }

        var preview = new PreviewWindow($"Nova instanca · {dlg.Target!.DisplayName}", plan.Preview) { Owner = Owner };
        if (preview.ShowDialog() != true) return;
        try
        {
            var res = plan.Commit(_backups);
            var sb = new StringBuilder($"Shranjeno: {res.FilePath}");
            if (res.BackupPath is not null) sb.Append($"\nVarnostna kopija: {res.BackupPath}");
            if (dlg.Target.AfterWriteHint is { } hint) sb.Append("\n\n").Append(hint);
            Info(sb.ToString());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException)
        {
            Error($"Zapis ni uspel: {ex.Message}");
            return;
        }
        Refresh();
    }

    private bool CanTest() => SelectedDb is not null && !IsTesting;

    [RelayCommand(CanExecute = nameof(CanTest))]
    private async Task TestAsync()
    {
        if (SelectedDb is not { } row || SelectedSource is not { } src) return;
        var db = row.ToModel();

        string? password = db.NewPassword;
        if (password is null)
        {
            var raw = SqlDbConfig.Get(src.ReadEnv(), db.Alias, "PASS");
            if (string.IsNullOrEmpty(raw)) { TestOutput = "✖ Geslo manjka – vpiši ga v polje Geslo."; return; }
            password = src.Resolve(raw);
            if (password is null) { TestOutput = $"✖ Geslo je sklic, ki ga ni mogoče razrešiti (spremenljivka ni nastavljena)."; return; }
        }

        // Host in uporabnik iz deljene datoteke (repo) – geslo pošljemo tja samo s potrditvijo.
        // Ločeno od zaupanja za zagon ukazov (MCP): potrditev velja samo za ta host/port/uporabnika
        // in to vsebino datoteke, samo v tej seji – ne zapiše se v TrustStore.
        if (src is McpEnvSource { Target: { IsRepoShared: true } t })
        {
            var consentKey = $"{TrustStore.Hash(t.FilePath)}|{db.Host}|{db.Port}|{db.User}|{db.Name}".ToLowerInvariant();
            if (!_sqlTestConsents.Contains(consentKey))
            {
                var ok = MessageBox.Show(Owner!,
                    $"Baza '{db.Alias}' je definirana v deljeni datoteki:\n{t.FilePath}\n\nTest bo poslal geslo na:\n  {db.Host}:{db.Port}  (uporabnik {db.User}, baza {db.Name})\n\nNadaljujem? Potrditev velja samo za ta strežnik v tej seji in ne pomeni zaupanja datoteki za zagon ukazov.",
                    "Potrdi test povezave", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;
                if (!ok) { TestOutput = "Test preklican."; return; }
                _sqlTestConsents.Add(consentKey);
            }
        }

        IsTesting = true;
        row.TestStatus = "…";
        TestOutput = $"Povezujem se na {row.Endpoint} / {db.Name} …";
        try
        {
            var r = await OdbcTester.TestAsync(db, password);
            row.TestStatus = r.Success ? "✔" : "✖";
            var sb = new StringBuilder();
            if (r.Success)
            {
                sb.AppendLine($"✔ OK  {r.Duration.TotalSeconds:0.00} s");
                sb.AppendLine($"Strežnik: SQL Anywhere {r.Version}");
                sb.AppendLine($"Baza: {r.Database} · uporabnik: {r.CurrentUser} · DBA: {(r.IsDba is null ? "neznano" : r.IsDba.Value ? "da" : "ne")}");
                foreach (var n in r.Notes) sb.AppendLine("⚠ " + n);
            }
            else sb.AppendLine($"✖ NAPAKA  {r.Duration.TotalSeconds:0.00} s\n{r.Error}");
            sb.AppendLine().AppendLine("Connection string (kot ga sestavi MCP):").Append(r.ConnectionString);
            TestOutput = sb.ToString();
        }
        finally { IsTesting = false; }
    }

    private static void Info(string msg) => MessageBox.Show(Owner!, msg, "SQL Anywhere baze", MessageBoxButton.OK, MessageBoxImage.Information);
    private static void Error(string msg) => MessageBox.Show(Owner!, msg, "SQL Anywhere baze", MessageBoxButton.OK, MessageBoxImage.Error);
}
