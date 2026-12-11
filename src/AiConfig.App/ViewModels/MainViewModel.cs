using CommunityToolkit.Mvvm.ComponentModel;

namespace AiConfig.App.ViewModels;

public sealed class MainViewModel : ObservableObject
{
    public MainViewModel()
    {
        var settings = AppSettings.Load();
        Mcp = new McpTabViewModel(settings);
        // Projektna mapa je skupna – izbere se v zavihku MCP.
        Func<string?> dir = () => string.IsNullOrWhiteSpace(Mcp.ProjectDir) ? null : Mcp.ProjectDir.Trim();
        Sql = new SqlTabViewModel(settings, dir);
        Skills = new LibraryTabViewModel(AiConfig.Core.Library.LibraryKind.Skill, dir);
        Agents = new LibraryTabViewModel(AiConfig.Core.Library.LibraryKind.Agent, dir);
        Settings = new SettingsTabViewModel(dir);
        // Menjava projektne mape v zavihku MCP osveži vse ostale zavihke.
        Mcp.ProjectDirApplied += _ =>
        {
            Sql.RefreshCommand.Execute(null);
            Skills.RefreshCommand.Execute(null);
            Agents.RefreshCommand.Execute(null);
            Settings.RefreshCommand.Execute(null);
        };
    }

    public McpTabViewModel Mcp { get; }
    public SqlTabViewModel Sql { get; }
    public LibraryTabViewModel Skills { get; }
    public LibraryTabViewModel Agents { get; }
    public SettingsTabViewModel Settings { get; }

    public string Title => $"AI Config {typeof(MainViewModel).Assembly.GetName().Version?.ToString(3)}";
}
