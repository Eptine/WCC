using Wcc.Core.Wml;

namespace Wcc.Core.Campaigns;

public static class CampaignFileRenderer
{
    public static string RenderPatchedFile(CampaignDocument document)
    {
        if (document is null) throw new ArgumentNullException(nameof(document));

        var campaignBlock = document.CampaignEditableBlock.Clone();
        CampaignPatcher.Apply(document.Campaign, campaignBlock);

        var replacements = new List<(int Start, int End, string Replacement)>
        {
            (
                document.CampaignBlockSpan.StartIndex,
                document.CampaignBlockSpan.EndIndexExclusive,
                campaignBlock.ToRawText()
            )
        };

        if (document.TextDomain is not null && document.TextDomainBlockSpan is not null && document.TextDomainEditableBlock is not null)
        {
            var textDomainBlock = document.TextDomainEditableBlock.Clone();
            CampaignTextDomainPatcher.Apply(document.TextDomain, textDomainBlock);
            replacements.Add(
                (
                    document.TextDomainBlockSpan.StartIndex,
                    document.TextDomainBlockSpan.EndIndexExclusive,
                    textDomainBlock.ToRawText()
                )
            );
        }

        var result = document.OriginalText;
        foreach (var r in replacements.OrderByDescending(r => r.Start))
        {
            result = result.Substring(0, r.Start) + r.Replacement + result.Substring(r.End);
        }

        return result;
    }
}
