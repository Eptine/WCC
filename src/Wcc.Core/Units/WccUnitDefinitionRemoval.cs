using Wcc.Core.Scenarios;
using Wcc.Core.Wml;
using Wcc.Core.Library;
using Wcc.Core.Projects;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Wcc.Core.Units;

/// <summary>One literal, selected unit definition in its original physical CFG.</summary>
public sealed class WccUnitDefinitionRemoval
{
    private WccUnitDefinitionRemoval(WmlStaticSourceRange range,string id) => (Range,Id)=(range,id);
    public WmlStaticSourceRange Range { get; }
    public string Id { get; }
    public WmlStaticSource Source => Range.Source;
    public string CandidateText => Source.Text.Remove(Range.StartOffset,Range.Length);

    public static WccUnitDefinitionRemoval Select(WmlStaticSource source,int start,int length,string unitId)
    {
        var structure = WmlAuthoredStructureScanner.Scan(source.Text);
        if (!source.IsAuthored || !WmlSingleBlockValidator.ValidateSourceStructure(structure).IsValid ||
            length <= 0 || !WmlBlockScanner.FindTopLevelBlockSpans(structure.MaskedText).Any(span =>
                span.TagName == "unit_type" && span.StartIndex == start && span.EndIndexExclusive-start == length))
            throw new InvalidOperationException("The selected definition needs an exact, balanced top-level [unit_type] in its CFG.");
        var range = new WmlStaticSourceRange(source,start,length);
        var owned = WmlAuthoredStructureScanner.Scan(range.Text);
        if (owned.Directives.Any(d => d.Name is "define" or "textdomain") ||
            WccScenarioEventSourcePlanner.HasUnsafeControls(range.Text))
            throw new InvalidOperationException("This definition contains preprocessor state that may affect following content. Remove it in the source WML.");
        var block = WmlEditableBlockParser.Parse(new("unit_type",range.Text),new HashSet<string>{"id"});
        var id = WmlFieldSafetyAnalyzer.AnalyzeLiteralTopLevelField(block,"id");
        if (id.Kind != WmlFieldSafetyKind.PlainEditable || !WmlUnitReferenceProjection.TryLiteral(id.PlainValue,out var literal) ||
            literal != unitId)
            throw new InvalidOperationException("The selected source no longer has the same literal unit ID.");
        return new(range,unitId);
    }

    internal WccProjectComposedFile Compose()
    {
        var ranges = new WccAppliedRawRanges(Source);
        ranges.Replace(Range.StartOffset,Range.Length,0);
        return ranges.Compose(CandidateText,false);
    }

    // Include the generated sidecar patch in the same disk-checked transaction.
    // A unit binding is owned by source, type, symbol and physical ordinal.
    internal WccProjectComposedFile? ComposeOwnerBindings(string root)
    {
        var path = new JsonWccProjectMetadataStore(root).MetadataPath;
        string text;
        try
        {
            if (File.GetAttributes(Path.GetDirectoryName(path)!).HasFlag(FileAttributes.ReparsePoint) ||
                File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidOperationException("The project sidecar must be a regular file in its own .wcc directory.");
            text=File.ReadAllText(path);
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        try
        {
            var json=JsonNode.Parse(text)?.AsObject() ?? throw new InvalidOperationException("The project sidecar is empty.");
            var before=new WmlStaticSource(path,text);
            if (json["entityBindings"] is null) return new WccAppliedRawRanges(before).Compose(text,true);
            if (json["entityBindings"] is not JsonArray bindings)
                throw new InvalidOperationException("The project sidecar's entity bindings are unreadable.");
            var docs=UnitTypeImporter.ImportAllFromText(Source.Text);
            var ordinal=Enumerable.Range(0,docs.Count).Single(i=>docs[i].BlockSpan.StartIndex==Range.StartOffset);
            var relative=JsonWccProjectMetadataStore.GetRelativeSourcePath(root,Source.Path);
            var changed=false;
            for (var i=bindings.Count-1;i>=0;i--)
            {
                if (bindings[i] is not JsonObject row ||
                    row["ownerEntityType"]?["value"]?.GetValue<string>()!=WccEntityTypes.UnitType.Value ||
                    !string.Equals(row["ownerRelativeSourcePath"]?.GetValue<string>()?.Replace('\\','/'),relative,
                        OperatingSystem.IsWindows()?StringComparison.OrdinalIgnoreCase:StringComparison.Ordinal)) continue;
                var at=row["ownerEntityOrdinal"]?.GetValue<int>() ?? 0;
                var symbol=row["ownerExportSymbol"]?.GetValue<string>();
                if (at<0 || at>=docs.Count || symbol is not null &&
                    (!WmlUnitReferenceProjection.TryLiteral(docs[at].Unit.Id,out var actual) || actual!=symbol))
                    throw new InvalidOperationException("A picker binding no longer identifies its unit in this CFG. Refresh its source before removing a unit.");
                if (at<ordinal) continue;
                if (at==ordinal) bindings.RemoveAt(i);
                else row["ownerEntityOrdinal"]=at-1;
                changed=true;
            }
            if (!changed) return new WccAppliedRawRanges(before).Compose(text,true);
            var after=json.ToJsonString(new JsonSerializerOptions{WriteIndented=true}).ReplaceLineEndings(text.Contains("\r\n")?"\r\n":"\n");
            if (text.EndsWith('\n')) after+=text.EndsWith("\r\n")?"\r\n":"\n";
            return WccProjectSourceEditComposer.ComposeForReview(new(before,rawPatches:[new(new(before,0,text.Length),after)]),false);
        }
        catch (JsonException error)
        { throw new InvalidOperationException("Could not read the project's unit picker bindings.",error); }
    }
}
