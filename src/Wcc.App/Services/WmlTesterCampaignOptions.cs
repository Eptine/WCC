using System.Collections.Generic;
using Wcc.Core.Wml.Checking;

namespace Wcc.App.Services;

/// <summary>Run selection shared by the interactive Tester and the saved-project worker.</summary>
internal sealed record WmlTesterCheckModules(bool Structure = true, bool References = true,
    bool Formatting = true, bool Resources = true)
{
    public static WmlTesterCheckModules All { get; } = new();

    public IReadOnlyList<WmlCheckModuleId> Selected()
    {
        var modules = new List<WmlCheckModuleId>(4);
        if (Structure) modules.Add(WmlCheckModuleId.Structure);
        if (References) modules.Add(WmlCheckModuleId.References);
        if (Formatting) modules.Add(WmlCheckModuleId.Formatting);
        if (Resources) modules.Add(WmlCheckModuleId.Resources);
        return modules.AsReadOnly();
    }
}

/// <summary>Explicit run-local context. Empty entry keeps independent authored-file checks.</summary>
public sealed record WmlTesterCampaignOptions(string EntryPath = "", string DifficultyDefine = "")
{
    /// <summary>Optional add-ons namespace used to capture directory presence, without loading siblings.</summary>
    public string AddonsNamespacePath { get; init; } = "";

    /// <summary>Explicit add-on source folders, one per line. Parsed only by the run-local source capture.</summary>
    public string DependencyRoots { get; init; } = "";

    /// <summary>Check all owned campaign CFGs from one capture; dependencies remain support sources.</summary>
    public bool CheckWholeCampaign { get; init; }

    public bool IsEnabled => !string.IsNullOrWhiteSpace(EntryPath);
}
