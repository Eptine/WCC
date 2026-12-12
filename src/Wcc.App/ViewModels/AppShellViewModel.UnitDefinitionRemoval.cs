using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Wcc.App.ViewModels.Wcc;
using Wcc.Core.Projects;
using Wcc.Core.Scenarios;
using Wcc.Core.Units;
using Wcc.Core.Wml;

namespace Wcc.App.ViewModels;

public partial class AppShellViewModel
{
    public sealed class UnitRemovalPrompt
    {
        internal UnitRemovalPrompt(WccProject project,UnitFileAsset asset,string id,WccUnitDefinitionRemoval removal,bool savePending,Func<bool> current)
            => (Project,Asset,DocumentId,Removal,SavePendingFirst,StillCurrent)=(project,asset,id,removal,savePending,current);
        internal WccProject Project { get; }
        internal UnitFileAsset Asset { get; }
        internal string DocumentId { get; }
        internal Func<bool> StillCurrent { get; }
        public WccUnitDefinitionRemoval Removal { get; }
        public bool SavePendingFirst { get; }
    }
    public bool CanRemoveSidebarUnitDefinition => CanModifyProjectUnits && UnitSession.Scope == WccEditorSessionScope.Project &&
        SelectedProjectUnitEntry is { OwnedAsset.SourcePath: { } path, OwnedDocumentInternalId: { } documentId } entry &&
        ProjectSession.RootPath is { } root && IsPathInsideRoot(root,path) && ReferenceEquals(UnitEditor.CurrentUnitAsset,entry.OwnedAsset) &&
        UnitEditor.SelectedUnit?.Document.InternalId == documentId && !IsGlobalSaveBusy;
    public bool CanOpenSidebarUnitRemoval => CanRemoveSidebarUnitDefinition || CanDetachSidebarUnit;

    public UnitRemovalPrompt? CaptureSidebarUnitRemoval()
    {
        if (!CanRemoveSidebarUnitDefinition || CampaignEditor.CurrentProject is not { } project ||
            SelectedProjectUnitEntry is not {OwnedAsset: { SourcePath: { } path, RawTextSnapshot: { } text } asset,
                OwnedDocumentInternalId: { } documentId} entry ||
            asset.Documents.SingleOrDefault(d => d.InternalId == documentId) is not { } document)
        { Status="Select a physically owned unit in the writable campaign."; return null; }
        try
        {
            var span=document.BlockSpan;
            var removal=WccUnitDefinitionRemoval.Select(new(path,text),span.StartIndex,span.EndIndexExclusive-span.StartIndex,entry.UnitTypeId);
            var stamp=CapturePendingEditorStamp();
            return new(project,asset,documentId,removal,HasPendingEditorChanges,()=>stamp==CapturePendingEditorStamp());
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException)
        { Status=e.Message; return null; }
    }

    public async Task<bool> RemoveSidebarUnitDefinitionAsync(UnitRemovalPrompt confirmed,CancellationToken token=default)
    {
        bool SameSelection() => CanRemoveSidebarUnitDefinition && ReferenceEquals(confirmed.Project,CampaignEditor.CurrentProject) &&
            ReferenceEquals(confirmed.Asset,UnitEditor.CurrentUnitAsset) && UnitEditor.SelectedUnit?.Document.InternalId==confirmed.DocumentId;
        if (!SameSelection() || _flushingProjectSource || ProjectSourceRecovery is not null ||
            !confirmed.StillCurrent() || confirmed.Asset.RawTextSnapshot!=confirmed.Removal.Source.Text ||
            confirmed.SavePendingFirst != HasPendingEditorChanges)
        { Status="The selected unit or its source changed. Open the removal action again."; return false; }
        if (confirmed.SavePendingFirst && !await SavePendingEditorChangesAsync(token)) return false;
        if (!SameSelection() || CaptureSidebarUnitRemoval() is not { } fresh || fresh.SavePendingFirst ||
            fresh.Removal.Id!=confirmed.Removal.Id || !PathsEqual(fresh.Removal.Source.Path,confirmed.Removal.Source.Path))
        { Status="The unit changed before removal. Review the current definition."; return false; }
        var edit=fresh.Removal;
        var root=ProjectSession.RootPath!;
        var version=UnitEditor.EditVersion;
        await _projectMetadataWriteLock.WaitAsync(token);
        var metadataLocked=true;
        _flushingProjectSource=true;
        try
        {
            var writer=_companionRawCoordinator;
            writer.SetUnitDefinitionRemovalSession(root,edit,true);
            var prepared=await writer.PrepareUnitDefinitionRemovalAsync(edit,token);
            if (!prepared.IsPrepared) { Status=prepared.Diagnostic; return false; }
            if (!SameSelection() || HasPendingEditorChanges || version!=UnitEditor.EditVersion || edit.Source.Text!=fresh.Asset.RawTextSnapshot)
            { Status="The selected definition changed while checking its CFG."; return false; }
            var result=await writer.CommitAsync(prepared.Ticket!,token);
            if (!result.IsSuccess) { Status=DescribeCollectedSaveResult(result); return false; }
            if (!SameSelection() || _unitEditorDirty || version!=UnitEditor.EditVersion ||
                !UnitEditor.PublishRemovedUnitDefinition(edit,fresh.DocumentId))
            { Status="The definition was removed on disk. Reload its changed CFG to refresh the editor."; return false; }
            ClearCurrentUnitDirty();
            var metadata=new JsonWccProjectMetadataStore(root);
            if (result.CommittedChanges?.ChangedPaths.Any(path=>PathsEqual(path,metadata.MetadataPath))==true)
                ApplyProjectMetadata(root,await metadata.LoadAsync(token));
            _projectMetadataWriteLock.Release();
            metadataLocked=false;
            await RefreshCommittedProjectSourceIndexAsync(result.CommittedChanges);
            if (ReferenceEquals(fresh.Project,CampaignEditor.CurrentProject))
            {
                RefreshProjectUnitWorkspaceEntries();
                if (SelectedProjectUnitEntry?.OwnedDocumentInternalId==fresh.DocumentId || UnitEditor.SelectedUnit is null)
                    ShowProjectUnitWorkspace();
            }
            Status=result.Status==WccProjectSourceEditStatus.SucceededWithCleanupWarning ? DescribeCollectedSaveResult(result) :
                $"Removed {edit.Id} from {Path.GetFileName(edit.Source.Path)}.";
            return true;
        }
        finally
        {
            if (metadataLocked) _projectMetadataWriteLock.Release();
            _flushingProjectSource=false;
            RaiseUnitWorkspaceStateChanged();
        }
    }
}

public partial class MainWindowViewModel
{
    internal bool PublishRemovedUnitDefinition(WccUnitDefinitionRemoval edit,string id)
    {
        if (_currentUnitAsset is not { } asset || asset.RawTextSnapshot!=edit.Source.Text ||
            asset.Documents.Count(d=>d.InternalId==id)!=1) return false;
        var previous=asset.Documents.Where(d=>d.InternalId!=id).ToArray();
        var text=edit.CandidateText;
        var parsed=UnitTypeImporter.ImportAllFromText(text);
        if (parsed.Count!=previous.Length) return false;
        var updated=parsed.Select((d,i)=>RetainUnitIdentity(d,previous[i])).ToArray();
        var version=EditVersion;
        return ReloadSharedDefinitionUnitSource(asset,text,updated,WmlMacroDefinitionScanner.Scan(text).ToArray(),true,
            Math.Max(0,Units.IndexOf(SelectedUnit!)),0,0,0,()=>ReferenceEquals(asset,_currentUnitAsset) && EditVersion==version);
    }
}
