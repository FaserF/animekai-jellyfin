using Jellyfin.Data.Enums;

namespace Jellyfin.Plugin.StreamHub.Features.Streaming;

public static class CatalogSearch
{
    public static bool IsBrowseAction(string? action) => action is "GetItems" or "GetItemsByUserIdLegacy" or "GetChannelItems";

    public static bool IsCatalog(string? id) => id?.Split('/') is ["catalog", "popular" or "season" or "az", _]
        or ["list", "movies" or "tv" or "trending", _];

    public static BaseItemKind[] Kinds(bool isAnime, BaseItemKind[] include, BaseItemKind[] exclude)
    {
        BaseItemKind[] requested = include.Length > 0 ? include : exclude.Length == 0 ? [BaseItemKind.Movie, BaseItemKind.Series] : [];
        return requested.Where(kind => (isAnime ? kind == BaseItemKind.Series : kind is BaseItemKind.Movie or BaseItemKind.Series)
            && !exclude.Contains(kind)).ToArray();
    }
}
