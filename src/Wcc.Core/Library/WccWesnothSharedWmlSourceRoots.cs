namespace Wcc.Core.Library;

/// <summary>
/// Shared installed WML trees available to captured includes beside Core. Inventory
/// does not execute their entry points, define MULTIPLAYER or grant copy/edit authority.
/// Mainline campaigns and metadata-only asset mounts retain their separate policies.
/// </summary>
public static class WccWesnothSharedWmlSourceRoots
{
    public static IReadOnlyList<(string Identifier, string Name)> Definitions { get; } =
        Array.AsReadOnly(new[]
        {
            ("themes", "Wesnoth Themes"),
            ("internal", "Wesnoth Internal Resources"),
            ("ai", "Wesnoth AI Resources"),
            ("multiplayer", "Wesnoth Multiplayer Definitions")
        });
}
