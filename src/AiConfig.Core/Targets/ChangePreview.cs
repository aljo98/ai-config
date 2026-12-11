using AiConfig.Core.Mcp;

namespace AiConfig.Core.Targets;

/// <summary>Kar pokaže okno predogleda – neodvisno od vrste vira (JSON sekcija ali .env).</summary>
public sealed record ChangePreview(
    string TargetName,
    string FilePath,
    string Summary,
    string MaskedDiff,
    IReadOnlyList<string> Warnings,
    bool HasChanges);

public static class ChangePreviewExtensions
{
    public static ChangePreview ToPreview(this WritePlan plan) => new(
        plan.Target.DisplayName,
        plan.Target.FilePath,
        string.Join(" · ", plan.Diff.Entries.Where(e => e.Kind != DiffKind.Same).Select(e => e.Kind switch
        {
            DiffKind.Added => $"+ {e.Name}",
            DiffKind.Removed => $"− {e.Name}",
            _ => $"~ {e.Name} ({string.Join(", ", e.ChangedFields)})",
        })),
        plan.MaskedDiff,
        plan.Warnings,
        plan.HasChanges);
}
