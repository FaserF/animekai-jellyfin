using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.StreamHub.Features.Streaming.Configuration;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Channels;
using MediaBrowser.Model.Drawing;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.StreamHub.Features.Streaming;

public sealed class HubChannel : IChannel, IHasCacheKey
{
    public const string ChannelName = "StreamHub";
    public string Name => ChannelName;
    public string Description => "StreamHub · Anime, movies, TV and lossless music from online sources.";
    public string DataVersion => "streamhub-hub-2-" + StreamingNavigation.Mode + "-" + SourceRegistry.AnyEnabled + "-" + FilmChannel.IsAvailable
        + "-" + MusicChannel.IsAvailable + "-" + StreamingRuntime.Config.CacheRevision;
    public string HomePageUrl => "https://github.com/FaserF/jellyfin-streamhub";
    public ChannelParentalRating ParentalRating => ChannelParentalRating.GeneralAudience;

    public static bool Enabled => StreamingRuntime.Config is { EnableStreamingChannels: true } && StreamingNavigation.Mode is "Hub" or "Both";

    public bool IsEnabledFor(string userId) => Enabled && Guid.TryParse(userId, out var id) && StreamingRuntime.Allows(id);

    public string GetCacheKey(string? userId) => DataVersion + "-" + userId;

    public InternalChannelFeatures GetChannelFeatures() => new()
    {
        MediaTypes = [ChannelMediaType.Video, ChannelMediaType.Audio],
        ContentTypes = [ChannelMediaContentType.Movie, ChannelMediaContentType.Episode, ChannelMediaContentType.Song],
        AutoRefreshLevels = 0,
        SupportsContentDownloading = false
    };

    public IEnumerable<ImageType> GetSupportedChannelImages() => [ImageType.Primary];

    public Task<DynamicImageResponse> GetChannelImage(ImageType type, CancellationToken ct) => Task.FromResult(new DynamicImageResponse
    {
        HasImage = type == ImageType.Primary,
        Format = ImageFormat.Png,
        Stream = typeof(HubChannel).Assembly.GetManifestResourceStream("Jellyfin.Plugin.StreamHub.Artwork.hub.png")
    });

    public static IEnumerable<(string Key, string Name)> Folders() =>
        new[]
        {
            ("anime", AnimeChannel.ChannelName, SourceRegistry.AnyEnabled),
            ("films", FilmChannel.ChannelName, FilmChannel.IsAvailable),
            ("music", MusicChannel.ChannelName, MusicChannel.IsAvailable)
        }
        .Where(f => f.Item3)
        .Select(f => (f.Item1, f.Item2));

    public Task<ChannelItemResult> GetChannelItems(InternalChannelItemQuery query, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (query.UserId != Guid.Empty && !StreamingRuntime.Allows(query.UserId))
        {
            throw new UnauthorizedAccessException();
        }

        var items = Enabled && string.IsNullOrEmpty(query.FolderId)
            ? Folders().Select(f => new ChannelItemInfo
            {
                Id = f.Key,
                Name = f.Name,
                Type = ChannelItemType.Folder,
                FolderType = ChannelFolderType.Container,
                Tags = ["StreamHub"]
            }).ToList()
            : [];

        return Task.FromResult(new ChannelItemResult { Items = items, TotalRecordCount = items.Count });
    }
}

public sealed class StreamingNavigation(ILibraryManager library, IChannelManager channels, IDtoService dtos)
{
    public static string Mode => NormalizeMode(StreamingRuntime.Config.StreamingNavigationMode);
    public static string NormalizeMode(string? value) => value switch { "Hub" => "Hub", "Both" => "Both", _ => "Channels" };

    public static (string Channel, string? Folder, string Name)? Target(string? key) => key switch
    {
        "anime" => (AnimeChannel.ChannelName, null, AnimeChannel.ChannelName),
        "films" => (FilmChannel.ChannelName, null, FilmChannel.ChannelName),
        "movies" => (FilmChannel.ChannelName, "list/movies/1", "Popular movies"),
        "tv" => (FilmChannel.ChannelName, "list/tv/1", "Popular TV"),
        "music" => (MusicChannel.ChannelName, null, MusicChannel.ChannelName),
        _ => null
    };

    private static bool Available(string channel) =>
        channel == AnimeChannel.ChannelName ? SourceRegistry.AnyEnabled :
        channel == FilmChannel.ChannelName ? FilmChannel.IsAvailable :
        MusicChannel.IsAvailable;

    private Guid ChannelId(string name) => library.GetNewItemId("Channel " + name, typeof(Channel));
    public Guid HubId => ChannelId(HubChannel.ChannelName);

    public bool IsPlaceholder(Guid id) =>
        id != Guid.Empty && id != HubId && library.GetItemById(id) is { } item && item.ChannelId == HubId;

    public bool HidesChannel(Guid id) =>
        Mode == "Hub" && (id == ChannelId(AnimeChannel.ChannelName) || id == ChannelId(FilmChannel.ChannelName) || id == ChannelId(MusicChannel.ChannelName));

    public async Task<BaseItemDto?> ResolveAsync(BaseItemDto dto, User? user, CancellationToken ct)
    {
        if (!IsPlaceholder(dto.Id))
        {
            return dto;
        }

        if (user is null || !StreamingRuntime.Allows(user.Id) || !HubChannel.Enabled)
        {
            return null;
        }

        return await ResolveTargetAsync(library.GetItemById(dto.Id)?.ExternalId, user, ct);
    }

    public async Task<BaseItemDto?> ResolveTargetAsync(string? key, User user, CancellationToken ct)
    {
        if (!StreamingRuntime.Allows(user.Id) || Target(key) is not { } target || !Available(target.Channel))
        {
            return null;
        }

        if (library.GetItemById(ChannelId(target.Channel)) is not Channel channel)
        {
            return null;
        }

        BaseItem? found = channel;
        if (target.Folder is not null)
        {
            await ChannelNavigation.Gate.WaitAsync(ct);
            try
            {
                var children = await channels.GetChannelItemsInternal(
                    new InternalItemsQuery(user) { Parent = channel, ChannelIds = [channel.Id] },
                    new Progress<double>(),
                    ct);
                found = children.Items.FirstOrDefault(item => item.ExternalId == target.Folder);
            }
            finally
            {
                ChannelNavigation.Gate.Release();
            }
        }

        if (found is null)
        {
            return null;
        }

        var resolved = dtos.GetBaseItemDtos([found], new DtoOptions(true), user).FirstOrDefault();
        if (resolved is not null)
        {
            resolved.Name = target.Name;
        }

        return resolved;
    }
}
