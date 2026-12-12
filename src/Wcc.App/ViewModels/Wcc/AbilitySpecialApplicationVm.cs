using Wcc.Core.Units;

namespace Wcc.App.ViewModels.Wcc;

public sealed class AbilitySpecialApplicationVm
{
    public required string ValueId { get; init; }
    public required string DisplayName { get; init; }
    public required CatalogPickerEmissionKind EmissionKind { get; init; }
    public string OverviewName { get; internal set; } = "";
    internal WesnothInlineAbilitySpecialDefinition? Inline { get; init; }
    internal int? AuthoredCallOccurrence { get; init; }
    internal bool IsConditionalCall { get; init; }
    internal string? PreviewWml { get; init; }
    internal string? PreviewOrigin { get; init; }
    internal bool IsPreview => PreviewOrigin is not null;

    public string SourceKindLabel => PreviewOrigin ?? (Inline is not null ? "Inline" : EmissionKind switch
    {
        CatalogPickerEmissionKind.MacroInvocation => "Macro",
        CatalogPickerEmissionKind.RegistryId => "Registry ID",
        _ => "Reference"
    });
}
