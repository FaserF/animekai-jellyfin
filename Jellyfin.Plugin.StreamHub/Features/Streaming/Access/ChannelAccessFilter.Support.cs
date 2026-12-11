using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Jellyfin.Plugin.StreamHub.Features.Streaming;

public sealed partial class ChannelAccessFilter
{
    private void Countable(BaseItemDto dto)
    {
        if (dto.Type == BaseItemKind.Season && (dto.SeriesId is null || dto.SeriesId == Guid.Empty) && IsOurs(dto.Id) && library.GetItemById(dto.Id) is Season season)
        {
            var series = season.SeriesId != Guid.Empty
                ? season.SeriesId
                : library.GetItemById(season.ParentId) is Series parent ? parent.Id : Guid.Empty;
            if (series != Guid.Empty)
            {
                dto.SeriesId = series;
                dto.SeriesName ??= library.GetItemById(series)?.Name;
            }
        }

        if (dto.Type == BaseItemKind.ChannelFolderItem && IsOurs(dto.Id))
        {
            dto.Type = library.GetItemById(dto.Id) switch
            {
                MusicAlbum => BaseItemKind.MusicAlbum,
                MusicArtist => BaseItemKind.MusicArtist,
                _ => dto.Type
            };
        }

        if (dto.Type == BaseItemKind.Audio && MusicChannel.IsAvailable && IsOurs(dto.Id))
        {
            dto.HasLyrics = true;
        }

        if (dto.Type is not (BaseItemKind.Season or BaseItemKind.MusicAlbum or BaseItemKind.MusicArtist) || dto.ChildCount > 0 || !IsOurs(dto.Id))
        {
            return;
        }

        dto.ChildCount = Math.Max(1, library.GetCount(new InternalItemsQuery { ParentId = dto.Id, Recursive = false }));
    }

    private static MediaBrowser.Controller.Dto.DtoOptions Options(IDictionary<string, object?> arguments)
    {
        T? Get<T>(string name) => arguments.TryGetValue(name, out var value) && value is T typed ? typed : default;
        var options = new MediaBrowser.Controller.Dto.DtoOptions { Fields = Get<ItemFields[]>("fields") ?? [] };
        if (Get<bool?>("enableImages") is { } images) options.EnableImages = images;
        if (Get<bool?>("enableUserData") is { } userData) options.EnableUserData = userData;
        if (Get<int?>("imageTypeLimit") is { } limit) options.ImageTypeLimit = limit;
        if (Get<ImageType[]>("enableImageTypes") is { Length: > 0 } types) options.ImageTypes = types;
        return options;
    }

    private static IEnumerable<Guid> Identifiers(object? value, int depth = 0)
    {
        if (value is Guid guid)
        {
            yield return guid;
            yield break;
        }

        if (value is string text)
        {
            foreach (var part in text.Split(','))
            {
                if (Guid.TryParse(part, out var id))
                {
                    yield return id;
                }
            }

            yield break;
        }

        if (value is System.Collections.IEnumerable list)
        {
            foreach (var item in list)
            {
                foreach (var id in Identifiers(item, depth + 1))
                {
                    yield return id;
                }
            }

            yield break;
        }

        if (value is null || depth > 1)
        {
            yield break;
        }

        foreach (var property in value.GetType().GetProperties().Where(p => p.CanRead && p.GetIndexParameters().Length == 0
            && (p.Name.EndsWith("Id", StringComparison.OrdinalIgnoreCase) || p.Name.EndsWith("Ids", StringComparison.OrdinalIgnoreCase))))
        {
            foreach (var id in Identifiers(property.GetValue(value), depth + 1))
            {
                yield return id;
            }
        }
    }

    private static T? Argument<T>(ActionExecutingContext context, string name) =>
        context.ActionArguments.FirstOrDefault(a => a.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Value is T value ? value : default;
}
