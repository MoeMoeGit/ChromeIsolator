namespace ChromeIsolator.Models;

internal static class ProfileSortOrder
{
    public const string Fixed = "fixed";
    public const string RecentlyOpened = "recentlyOpened";

    public static IEnumerable<T> Sort<T>(IEnumerable<T> items, Func<T, Profile> profile, string order)
    {
        var sorted = order == Fixed
            ? items.OrderBy(item => profile(item).InstanceNumber)
            : items.OrderByDescending(item => profile(item).LastOpened)
                .ThenBy(item => profile(item).InstanceNumber);

        return sorted.ThenBy(item => profile(item).Folder, StringComparer.Ordinal);
    }
}
