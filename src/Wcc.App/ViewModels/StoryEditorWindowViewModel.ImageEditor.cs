using System;
using Wcc.Core.References;

namespace Wcc.App.ViewModels;

public sealed partial class StoryEditorWindowViewModel
{
    internal Func<string, WccUnitPreviewResolution> CaptureImageEditorResources() =>
        CapturePreviewImageResources(PreviewDefine).Resolve;
}
