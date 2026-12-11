using AiConfig.Core.Mcp;
using AiConfig.Core.Sql;
using AiConfig.Core.Text;

namespace AiConfig.Core.Targets;

/// <summary>Predlog zapisa ene datoteke: predogled + izvedba (z varnostno kopijo).</summary>
public sealed record FilePlan(ChangePreview Preview, Func<BackupStore, WriteResult> Commit);
