namespace Wcc.App.ViewModels;

public sealed partial class EventDialogueNodeVm
{
    private string? _inspectorProblem;
    private string? _rawPathDraft;

    public string? RawPathDraft
    {
        get => _rawPathDraft ?? RawPathBody;
        set
        {
            if (!CanEdit || !IsRawPath || value == RawPathDraft || _owner.ParentPort(this) is not { } port) return;
            _rawPathDraft = value ?? "";
            var valid = port.WithBody(_rawPathDraft);
            if (valid is not null) RawPathBody = _rawPathDraft;
            InspectorProblem = valid is null ? "Enter complete WML actions for this path." : null;
            OnPropertyChanged();
            _owner.ActionChanged();
        }
    }

    public string? InspectorProblem
    {
        get => _inspectorProblem;
        internal set
        {
            if (!SetField(ref _inspectorProblem, value)) return;
            OnPropertyChanged(nameof(HasInspectorProblem));
            _owner.ActionChanged();
        }
    }
    public bool HasInspectorProblem => _inspectorProblem is not null;
}
