namespace Stratum.Studio.Services.Navigation;

/// <summary>Static description of a section: its title, navigation group, icon and session needs.</summary>
/// <param name="Key">The section.</param>
/// <param name="Title">The navigation and page title.</param>
/// <param name="Group">The navigation group the section is listed under.</param>
/// <param name="IconResourceKey">The <c>Icon.*</c> geometry resource drawn next to the title.</param>
/// <param name="RequiresSession">Whether the section works only while a database is open.</param>
internal sealed record PageDescriptor(PageKey Key, string Title, string Group, string IconResourceKey, bool RequiresSession);

/// <summary>The fixed list of Studio sections, grouped as in the navigation pane.</summary>
internal static class PageCatalog
{
    /// <summary>Gets every section in navigation order.</summary>
    public static IReadOnlyList<PageDescriptor> All { get; } =
    [
        new(PageKey.Connection, "Connection", "Database", "Icon.Connection", RequiresSession: false),
        new(PageKey.KeyExplorer, "Key explorer", "Database", "Icon.KeyExplorer", RequiresSession: true),
        new(PageKey.Snapshots, "Snapshots", "Database", "Icon.Snapshots", RequiresSession: true),
        new(PageKey.LsmTree, "LSM tree", "Engine", "Icon.LsmTree", RequiresSession: true),
        new(PageKey.Metrics, "Metrics", "Engine", "Icon.Metrics", RequiresSession: true),
        new(PageKey.SstInspector, "SSTable inspector", "Files", "Icon.SstInspector", RequiresSession: false),
        new(PageKey.WalInspector, "WAL inspector", "Files", "Icon.WalInspector", RequiresSession: false),
        new(PageKey.WorkloadLab, "Workload lab", "Tools", "Icon.WorkloadLab", RequiresSession: false),
    ];

    /// <summary>Returns the descriptor of <paramref name="key"/>.</summary>
    public static PageDescriptor Get(PageKey key)
    {
        foreach (PageDescriptor descriptor in All)
        {
            if (descriptor.Key == key)
            {
                return descriptor;
            }
        }

        throw new ArgumentOutOfRangeException(nameof(key), key, "Unknown section.");
    }
}
