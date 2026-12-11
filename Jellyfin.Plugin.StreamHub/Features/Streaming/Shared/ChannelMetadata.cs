using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Channels;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Caching.Memory;

namespace Jellyfin.Plugin.StreamHub.Features.Streaming;

public sealed record Artwork(string? Backdrop = null, string? Logo = null, string? Banner = null);

public static class ArtworkStore
{
    private static readonly MemoryCache Known = new(new MemoryCacheOptions { SizeLimit = 20000 });

    public static void Set(string id, Artwork art)
    {
        if (art.Backdrop is null && art.Logo is null && art.Banner is null)
        {
            return;
        }

        Known.Set(id, art, new MemoryCacheEntryOptions { Size = 1, SlidingExpiration = TimeSpan.FromHours(6) });
    }

    public static Artwork? Get(string id) => Known.TryGetValue<Artwork>(id, out var art) ? art : null;
}

public static class ChannelMetadata
{
    private static readonly SemaphoreSlim Running = new(1, 1);
    private static int waiting;

    public static void InBackground(Func<CancellationToken, Task> work, Microsoft.Extensions.Logging.ILogger logger)
    {
        if (Interlocked.Increment(ref waiting) > 8)
        {
            Interlocked.Decrement(ref waiting);
            return;
        }

        _ = Task.Run(async () =>
        {
            await Running.WaitAsync();
            Interlocked.Decrement(ref waiting);
            await Task.Delay(TimeSpan.FromSeconds(3));
            try
            {
                using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(10));
                await work(limit.Token);
            }
            catch (Exception ex)
            {
                Microsoft.Extensions.Logging.LoggerExtensions.LogInformation(logger, "StreamHub: saved items could not be updated ({ErrorType})", ex.GetType().Name);
            }
            finally
            {
                Running.Release();
            }
        }, CancellationToken.None);
    }

    public static async Task<int> SyncAsync(ILibraryManager library, string channel, IEnumerable<ChannelItemInfo> items, CancellationToken ct)
    {
        var updated = 0;
        foreach (var info in items)
        {
            if (string.IsNullOrEmpty(info.Id) || info.Id.EndsWith("/status", StringComparison.Ordinal))
            {
                continue;
            }

            if (library.GetItemById(library.GetNewItemId(info.Id + channel + "16", TypeFor(info))) is not { } item)
            {
                continue;
            }

            try
            {
                if (await ApplyAsync(library, item, info, ct))
                {
                    updated++;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
            }
        }

        return updated;
    }

    public static async Task<bool> ApplyAsync(ILibraryManager library, BaseItem item, ChannelItemInfo info, CancellationToken ct)
    {
        var changed = Plan(item, info, ArtworkStore.Get(info.Id));
        if (changed)
        {
            await library.UpdateItemAsync(item, item.GetParent(), ItemUpdateType.MetadataEdit, ct);
        }

        if (info.People is { Count: > 0 } people && PeopleDiffer(library.GetPeople(item), people))
        {
            await library.UpdatePeopleAsync(item, people, ct);
        }

        return changed;
    }

    public static bool Plan(BaseItem item, ChannelItemInfo info, Artwork? art)
    {
        var changed = false;
        if (info.Genres is { Count: > 0 } genres && !(item.Genres ?? []).SequenceEqual(genres))
        {
            item.Genres = [.. genres];
            changed = true;
        }

        if (info.Studios is { Count: > 0 } studios && !(item.Studios ?? []).SequenceEqual(studios))
        {
            item.Studios = [.. studios];
            changed = true;
        }

        if (info.CommunityRating is { } rating && item.CommunityRating != rating)
        {
            item.CommunityRating = rating;
            changed = true;
        }

        if (info.OfficialRating is { Length: > 0 } official && item.OfficialRating != official)
        {
            item.OfficialRating = official;
            changed = true;
        }

        if (info.PremiereDate is { } premiere && item.PremiereDate != premiere)
        {
            item.PremiereDate = premiere;
            changed = true;
        }

        var tags = (item.Tags ?? []).Union(info.Tags ?? [], StringComparer.Ordinal).ToArray();
        if (tags.Length != (item.Tags ?? []).Length)
        {
            item.Tags = tags;
            changed = true;
        }

        if ((info.ProviderIds ?? []).Any(pair => !item.ProviderIds.TryGetValue(pair.Key, out var current) || current != pair.Value))
        {
            item.ProviderIds = MergeIds(item.ProviderIds, info.ProviderIds!);
            changed = true;
        }

        if (art is not null)
        {
            changed |= AddImage(item, ImageType.Backdrop, art.Backdrop);
            changed |= AddImage(item, ImageType.Logo, art.Logo);
            changed |= AddImage(item, ImageType.Banner, art.Banner);
            changed |= AddImage(item, ImageType.Thumb, art.Backdrop);
        }

        return changed;
    }

    public static bool AddImage(BaseItem item, ImageType type, string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || item.HasImage(type) || !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
        {
            return false;
        }

        item.SetImagePath(type, url);
        return true;
    }

    public static bool PeopleDiffer(IReadOnlyList<PersonInfo> current, IReadOnlyList<PersonInfo> wanted) =>
        !current.Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(wanted.Select(p => p.Name));

    public static Type TypeFor(ChannelItemInfo info) => info.Type == ChannelItemType.Media
        ? info.ContentType switch
        {
            ChannelMediaContentType.Episode => typeof(Episode),
            ChannelMediaContentType.Movie => typeof(Movie),
            ChannelMediaContentType.Song => typeof(Audio),
            _ => typeof(Video)
        }
        : info.FolderType switch
        {
            ChannelFolderType.Series => typeof(Series),
            ChannelFolderType.Season => typeof(Season),
            ChannelFolderType.MusicAlbum => typeof(MusicAlbum),
            ChannelFolderType.MusicArtist => typeof(MusicArtist),
            _ => typeof(Folder)
        };

    public static Dictionary<string, string> MergeIds(IReadOnlyDictionary<string, string>? current, IReadOnlyDictionary<string, string> add)
    {
        var ids = new Dictionary<string, string>(current ?? new Dictionary<string, string>(), StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in add)
        {
            ids[key] = value;
        }

        return ids;
    }
}
