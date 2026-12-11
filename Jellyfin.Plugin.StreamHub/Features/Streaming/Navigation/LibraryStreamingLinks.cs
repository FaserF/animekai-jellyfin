using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.StreamHub.Features.Streaming.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Jellyfin.Plugin.StreamHub.Features.Streaming;

public sealed class LibraryStreamingLinks(ILibraryManager library, StreamingNavigation navigation)
{
    public static readonly string[] Categories = ["anime", "movies", "tv", "music"];
    private static readonly object StateKey = new();

    private sealed record Page(int Start, int? Limit, BaseItemDto Link);

    public static (int Start, int? Limit) NativePage(int start, int? limit) =>
        (Math.Max(0, start - 1), start == 0 && limit.HasValue ? Math.Max(0, limit.Value - 1) : limit);

    public async Task PrepareAsync(ActionExecutingContext context, User user, CancellationToken ct)
    {
        if (!StreamingRuntime.Allows(user.Id)
            || context.HttpContext.Request.Method != "GET"
            || context.ActionDescriptor is not ControllerActionDescriptor { ActionName: "GetItems" or "GetItemsByUserIdLegacy" })
        {
            return;
        }

        string Arg(string name)
        {
            var value = context.ActionArguments.FirstOrDefault(pair => pair.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Value;
            return value is System.Collections.IEnumerable list and not string
                ? string.Join(',', list.Cast<object>())
                : value?.ToString() ?? context.HttpContext.Request.Query.FirstOrDefault(pair => pair.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Value.ToString();
        }

        if (Guid.TryParse(Arg("userId"), out var asked) && asked != Guid.Empty && asked != user.Id)
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(Arg("searchTerm")) || string.Equals(Arg("isFolder"), "false", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (Arg("includeItemTypes").Split(',', StringSplitOptions.RemoveEmptyEntries).Any(type => type is not ("Movie" or "Series" or "MusicAlbum" or "MusicArtist" or "Audio")))
        {
            return;
        }

        if (Arg("fields").Split(',').Contains("MediaSources", StringComparer.OrdinalIgnoreCase))
        {
            return;
        }

        foreach (var key in new[]
        {
            "excludeItemTypes", "mediaTypes", "filters", "genres", "genreIds", "years", "person", "personIds", "studioIds", "tags",
            "isPlayed", "isFavorite", "ids", "hasSubtitles", "isMissing", "minCommunityRating", "nameStartsWith", "nameLessThan"
        })
        {
            if (!string.IsNullOrWhiteSpace(Arg(key)))
            {
                return;
            }
        }

        if (!Guid.TryParse(Arg("parentId"), out var parentId)
            || parentId == Guid.Empty
            || library.GetItemById(parentId) is not CollectionFolder folder
            || !folder.IsVisible(user))
        {
            return;
        }

        var mapping = (StreamingRuntime.Config.StreamingLibraryLinks ?? []).FirstOrDefault(link => Guid.TryParse(link.LibraryId, out var id) && id == parentId);
        if (mapping is null)
        {
            return;
        }

        var start = int.TryParse(Arg("startIndex"), out var askedStart) ? Math.Max(0, askedStart) : 0;
        int? limit = int.TryParse(Arg("limit"), out var askedLimit) ? askedLimit : null;
        if (limit <= 0)
        {
            return;
        }

        var link = await navigation.ResolveTargetAsync(mapping.Category, user, ct);
        if (link is null)
        {
            return;
        }

        link.Name = "StreamHub";
        context.HttpContext.Items[StateKey] = new Page(start, limit, link);
        var native = NativePage(start, limit);

        void Set(string name, object? value) =>
            context.ActionArguments[context.ActionArguments.Keys.FirstOrDefault(key => key.Equals(name, StringComparison.OrdinalIgnoreCase)) ?? name] = value;

        Set("startIndex", native.Start);
        Set("limit", native.Limit == 0 ? 1 : native.Limit);
    }

    public static void Apply(QueryResult<BaseItemDto> result, Microsoft.AspNetCore.Http.HttpContext context)
    {
        if (context.Items[StateKey] is not Page page)
        {
            return;
        }

        if (page.Start == 0)
        {
            result.Items = new[] { page.Link }.Concat(page.Limit == 1 ? [] : result.Items).ToArray();
        }

        result.StartIndex = page.Start;
        result.TotalRecordCount++;
    }
}
