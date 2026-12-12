using System;
using System.Collections.Generic;
using System.Linq;
using Wcc.App.ViewModels.Wcc;
using Wcc.Core.Units;
using Wcc.Core.Wml;

namespace Wcc.App.ViewModels;

public partial class MainWindowViewModel
{
    private UnitTypeDocument? _baseSourceDocument;
    private UnitBaseUnitSource? _baseSource;
    private UnitBaseUnitSource? BaseSource
    {
        get
        {
            var document = SelectedUnit?.Document;
            if (!ReferenceEquals(_baseSourceDocument, document))
            {
                _baseSourceDocument = document;
                _baseSource = document is null ? null : UnitBaseUnitSource.Read(document.EditableBlock.ToRawText());
            }
            return _baseSource;
        }
    }

    private string? RegisteredBaseId => _unitEffectiveDisplay?.SelectedOwner.DirectChildren
        .FirstOrDefault(c => c.TagName == "base_unit")?.GetKnownValue("id") is { } raw &&
        WmlResourceValueTextDecoder.TryDecode(raw, out var value, out _) ? value : null;

    public string? UnitBaseId
    {
        get => SelectedUnit?.Document.Unit.EditedBaseUnitId ?? BaseSource?.Id ?? RegisteredBaseId;
        set
        {
            if (IsSynchronizingUi || !UnitBaseIdIsEditable || UnitBaseId == value || SelectedUnit is not { } selected) return;
            // Keep the text being typed (including the space in multi-word IDs). Rendering validates the complete ID.
            value ??= "";
            var edit = value == (BaseSource?.Id ?? "") ? null : value;
            if (selected.Document.Unit.EditedBaseUnitId == edit) return;
            selected.Document.Unit.EditedBaseUnitId = edit;
            OnPropertyChanged(nameof(UnitBaseId));
            OnPropertyChanged(nameof(UnitHasBaseUnit));
            OnPropertyChanged(nameof(UnitInheritanceInfo));
            NotifyBaseUnitEditingState();
        }
    }

    public bool UnitBaseIdIsEditable => CanEditDocument && BaseSource is { Problem: null };
    public string? BaseUnitIssue => BaseSource?.Problem ??
        (SelectedUnit?.Document.Unit.EditedBaseUnitId is { } id ? UnitBaseUnitSource.ValidateId(id.Trim(), UnitId) : null);
    public bool HasBaseUnitIssue => !string.IsNullOrEmpty(BaseUnitIssue);
    public bool CanPickBaseUnit => UnitBaseIdIsEditable && _advanceToCatalogOptions.Any(option => option.ValueId != DisplayUnitId);
    public bool CanClearBaseUnit => UnitBaseIdIsEditable && !string.IsNullOrEmpty(UnitBaseId) &&
        (BaseSource?.Id is not null || SelectedUnit?.Document.Unit.EditedBaseUnitId is not null);
    internal IReadOnlyList<CatalogPickerOptionVm> GetBaseUnitOptions() =>
        _advanceToCatalogOptions.Where(option => option.ValueId != DisplayUnitId).ToArray();

    private void NotifyBaseUnitEditingState()
    {
        OnPropertyChanged(nameof(UnitBaseIdIsEditable));
        OnPropertyChanged(nameof(CanPickBaseUnit));
        OnPropertyChanged(nameof(CanClearBaseUnit));
        OnPropertyChanged(nameof(BaseUnitIssue));
        OnPropertyChanged(nameof(HasBaseUnitIssue));
    }
}
