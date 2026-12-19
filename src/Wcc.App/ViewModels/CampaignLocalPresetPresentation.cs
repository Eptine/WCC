using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Wcc.App.ViewModels.Wcc;
using Wcc.Core.Scenarios;

namespace Wcc.App.ViewModels;

public sealed record CampaignPresetCategory(string Label, string Filter, string? Icon = null, bool Enabled = true)
{
    internal static string IconPath(string icon) => "avares://Wcc.App/Assets/Wcc/Icons/Presets/Category/category_" + icon + ".png";
    public string? IconUri => Icon is null ? null : IconPath(Icon);
    public bool HasIcon => Icon is not null;
    public string Hint => Enabled ? Label : "Terrain presets are planned for a later update.";
}

public sealed record CampaignLocalPresetRow(Guid Id, string Name, string Role, string Source, string Description,
    string Text, WccCampaignLocalPresetEntry? Entry, bool IsPending)
{
    public string ScopeLabel { get; init; } = "Whole package";
    public bool IsPackageScope { get; init; } = true;
    public bool IsCurrentCampaignScope { get; init; } = true;
    public string DisplayName { get; init; } = Name;
    public bool ShowsMacroName => Name != DisplayName;
    public bool HasDescription => !string.IsNullOrEmpty(Description);
    public string Detail { get; init; } = "";
    internal string SearchTerms { get; init; } = "";
    public string? ArtworkExpression { get; init; }
    internal string? FirstHaloFrame { get; init; }
    internal string? UnitType { get; init; }
    internal Func<CampaignLocalPresetRow, WccFieldImagePreviewVm?>? GetPreview { get; init; }
    public WccFieldImagePreviewVm? Artwork => GetPreview?.Invoke(this);
    public CatalogPickerOptionVm? PickerArtwork { get; init; }
    internal MapItemPlacementOption? Placement { get; init; }
    public string CategoryIcon => CampaignPresetCategory.IconPath(Role switch
    {
        "Side" => "sideLeader",
        "Unit" or "Leader" or "Event" or "Item" => Role.ToLowerInvariant(),
        _ => "rawCode"
    });
    public bool IsRawOnly => Role == "WML" || Entry?.IsSupported == false || Imported;
    internal bool Imported { get; init; }
    internal int DefinitionOffset { get; init; }

    internal CampaignLocalPresetRow Describe(WccCampaignLocalPresetPayload? payload, CampaignWindowViewModel campaign)
    {
        if (payload is null) return this with { Detail = "WML definition" };
        var fields = payload.Values;
        var firstLeader = payload.Leaders.FirstOrDefault()?.Values;
        string? Value(string key) => fields.GetValueOrDefault(key);
        var type = Value("type") ?? firstLeader?.GetValueOrDefault("type");
        var item = payload.Item;
        var image = item?.Image;
        var firstHaloFrame = item?.Halo is { Length: > 0 } halo ? MapItemAppearanceDraft.FirstHaloFrame(halo) : null;
        image ??= Value("image") ?? firstLeader?.GetValueOrDefault("image");
        var unit = Value("id");
        var graph = payload.EventSeed?.Graph;
        var display = First(item?.Name, Value("name"), Value("user_team_name"), unit, Name, FileName(image), type, Role);
        var detail = payload.Wml is { } wml ? Join("WML macro", wml.HeaderSuffix.Trim())
            : item is not null ? Join(FileName(!string.IsNullOrWhiteSpace(image) ? image : firstHaloFrame), item.EventCount > 0 ? Count(item.EventCount, "linked event") : "Decoration")
            : graph is not null ? Join(graph.Trigger.ToString(), Count(graph.Actions.Count, "action"))
            : Role == "Side" ? Join(Value("controller"), Value("team_name"), type, payload.Leaders.Count > 0 ? Count(payload.Leaders.Count, "leader") : null)
            : Join(type, unit == display ? null : unit);
        return this with { DisplayName = display, Detail = detail, UnitType = type, ArtworkExpression = image, FirstHaloFrame = firstHaloFrame,
            GetPreview = !string.IsNullOrWhiteSpace(image) || !string.IsNullOrWhiteSpace(type) || firstHaloFrame is not null ? campaign.GetManagerPresetArtwork : null,
            SearchTerms = string.Join(' ', fields.Values.Concat(payload.Leaders.SelectMany(leader => leader.Values.Values))
                .Concat(new[] { item?.Image, item?.Halo, image, type, campaign.GetManagerUnitImageReference(type) })) };
    }

    internal static string FileName(string? expression)
    {
        if (string.IsNullOrWhiteSpace(expression)) return "";
        var basePath = expression.Split('~', 2)[0].Trim('"');
        return Path.GetFileName(basePath.Replace('\\', '/'));
    }
    internal static string Join(params string?[] parts) => string.Join(" · ", parts.Where(part => !string.IsNullOrWhiteSpace(part)));
    private static string First(params string?[] choices) => choices.First(value => !string.IsNullOrWhiteSpace(value))!;
    private static string Count(int count, string noun) => count + " " + noun + (count == 1 ? "" : "s");
}
