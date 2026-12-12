using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Jellyfin.Plugin.StreamHub.Features.Streaming;
using Jellyfin.Plugin.StreamHub.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.StreamHub.Tests;

public sealed class DirectMkvAndSpecialsTests
{
    [Fact]
    public void BuildFfmpegArgs_PipeMode_IncludesReconnectTimeoutsAndSkipsSubtitles()
    {
        var ticket = new Playback(
            "t1",
            "http://127.0.0.1:8096/StreamHub/Internal/Stream/t1/master.m3u8",
            "sec1",
            new[] { "http://127.0.0.1:8096/StreamHub/Internal/Stream/t1/sub/0.vtt?key=k" });
        var dubTicket = new Playback(
            "t2",
            "http://127.0.0.1:8096/StreamHub/Internal/Stream/t2/master.m3u8",
            "sec2",
            Array.Empty<string>());
        var resolved = new ResolvedVideo(
            new Uri("https://example.com/master.m3u8"),
            "1080p",
            new Dictionary<string, string>(),
            false,
            Hls: true,
            Subtitles: new[] { new Subtitle("English", "eng", new Uri("https://example.com/en.vtt")) });

        var pipeArgs = DirectMkvCacheHelper.BuildFfmpegArgs(ticket, resolved, dubTicket, preferEng: false, audioLang: "jpn", "pipe:1", isPipe: true);
        var diskArgs = DirectMkvCacheHelper.BuildFfmpegArgs(ticket, resolved, dubTicket, preferEng: false, audioLang: "jpn", "/tmp/out.mkv.part", isPipe: false);

        pipeArgs.Should().Contain("-rw_timeout");
        pipeArgs.Should().Contain("15000000");
        pipeArgs.Should().Contain("-reconnect_on_network_error");
        pipeArgs.Should().Contain("-reconnect_on_http_error");
        pipeArgs.Should().Contain("429,500,502,503,504");
        pipeArgs.Should().Contain("-avoid_negative_ts");
        pipeArgs.Should().Contain("make_zero");
        pipeArgs.Should().Contain("-start_at_zero");
        pipeArgs.Should().NotContain(a => a.Contains("sub/0.vtt", StringComparison.OrdinalIgnoreCase));
        pipeArgs[^1].Should().Be("pipe:1");

        diskArgs.Should().Contain(a => a.Contains("sub/0.vtt", StringComparison.OrdinalIgnoreCase));
        diskArgs.Should().Contain("-c:s");
        diskArgs.Should().Contain("srt");
        diskArgs[^1].Should().Be("/tmp/out.mkv.part");
    }

    [Fact]
    public async Task SyncLibrarySeasonZeroSpecialsAsync_LinksMushokuSpecialWithoutNfo()
    {
        var seriesId = Guid.NewGuid();
        var s01e01 = new Episode
        {
            Id = Guid.NewGuid(),
            SeriesId = seriesId,
            ParentIndexNumber = 1,
            IndexNumber = 1,
            Name = "Jobless Reincarnation",
            PremiereDate = new DateTime(2021, 1, 11, 0, 0, 0, DateTimeKind.Utc),
            Path = "/data/animekai/tv/Mushoku tensei/Season 01/ep1.strm"
        };
        var s02e01 = new Episode
        {
            Id = Guid.NewGuid(),
            SeriesId = seriesId,
            ParentIndexNumber = 2,
            IndexNumber = 1,
            Name = "The Brokenhearted Mage",
            PremiereDate = new DateTime(2023, 7, 3, 0, 0, 0, DateTimeKind.Utc),
            Path = "/data/animekai/tv/Mushoku tensei/Season 02/ep1.strm"
        };
        var special = new Episode
        {
            Id = Guid.NewGuid(),
            SeriesId = seriesId,
            ParentIndexNumber = 0,
            IndexNumber = 2,
            Name = "Eris the Goblin Slayer",
            PremiereDate = new DateTime(2022, 3, 16, 0, 0, 0, DateTimeKind.Utc),
            Path = "/data/animekai/tv/Mushoku tensei/Season 00/eris.strm"
        };
        var fanEditSpecial = new Episode
        {
            Id = Guid.NewGuid(),
            SeriesId = seriesId,
            ParentIndexNumber = 0,
            IndexNumber = 100,
            Name = "[Arc 01] Fan Edit",
            PremiereDate = new DateTime(2022, 3, 16, 0, 0, 0, DateTimeKind.Utc),
            Path = "/data/animekai/tv/Mushoku tensei/Season 00/arc1.strm"
        };

        var libMock = new Mock<ILibraryManager>();
        libMock.Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(new List<BaseItem> { s01e01, s02e01, special, fanEditSpecial });
        libMock.Setup(l => l.UpdateItemAsync(It.IsAny<BaseItem>(), It.IsAny<BaseItem>(), It.IsAny<ItemUpdateType>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var updated = await AnimeInlineSpecialsLinker.SyncLibrarySeasonZeroSpecialsAsync(
            libMock.Object,
            NullLogger.Instance,
            CancellationToken.None);

        updated.Should().Be(1);
        special.AirsBeforeSeasonNumber.Should().Be(2);
        special.AirsBeforeEpisodeNumber.Should().Be(1);
        special.AirsAfterSeasonNumber.Should().BeNull();
        fanEditSpecial.AirsBeforeSeasonNumber.Should().BeNull();
        fanEditSpecial.AirsAfterSeasonNumber.Should().BeNull();
        libMock.Verify(
            l => l.UpdateItemAsync(special, It.IsAny<BaseItem>(), ItemUpdateType.MetadataEdit, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public void EvaluateDualAudioSync_DetectsIntroDurationMismatchAndPreventsDesync()
    {
        var engMismatch = DirectMkvCacheHelper.EvaluateDualAudioSync(subDurationSec: 1420.0, dubDurationSec: 1423.5, preferEng: true);
        engMismatch.UseDubVideo.Should().BeTrue();
        engMismatch.IncludeAltAudio.Should().BeFalse();

        var subMismatch = DirectMkvCacheHelper.EvaluateDualAudioSync(subDurationSec: 1420.0, dubDurationSec: 1423.5, preferEng: false);
        subMismatch.UseDubVideo.Should().BeFalse();
        subMismatch.IncludeAltAudio.Should().BeFalse();

        var synced = DirectMkvCacheHelper.EvaluateDualAudioSync(subDurationSec: 1420.0, dubDurationSec: 1420.4, preferEng: true);
        synced.UseDubVideo.Should().BeFalse();
        synced.IncludeAltAudio.Should().BeTrue();

        var unknownEng = DirectMkvCacheHelper.EvaluateDualAudioSync(subDurationSec: null, dubDurationSec: 1423.5, preferEng: true);
        unknownEng.UseDubVideo.Should().BeTrue();
        unknownEng.IncludeAltAudio.Should().BeFalse();
    }

    [Fact]
    public void BuildFfmpegArgs_DubOnlyMode_UsesDubTicketAsPrimaryVideoAndAudioAndSkipsSubSubs()
    {
        var subTicket = new Playback("t1", "http://127.0.0.1:8096/sub/master.m3u8", "sec-sub", new[] { "http://127.0.0.1:8096/sub/0.vtt" });
        var dubTicket = new Playback("t2", "http://127.0.0.1:8096/dub/master.m3u8", "sec-dub", Array.Empty<string>());
        var resolved = new ResolvedVideo(
            new Uri("https://example.com/sub.m3u8"),
            "1080p",
            new Dictionary<string, string>(),
            false,
            Hls: true,
            Subtitles: new[] { new Subtitle("English", "eng", new Uri("https://example.com/en.vtt")) });

        var args = DirectMkvCacheHelper.BuildFfmpegArgs(
            subTicket,
            resolved,
            dubTicket,
            preferEng: true,
            audioLang: "jpn",
            "/tmp/out.mkv.part",
            isPipe: false,
            useDubVideo: true,
            includeAltAudio: false);

        args.Should().Contain("http://127.0.0.1:8096/dub/master.m3u8");
        args.Should().NotContain("http://127.0.0.1:8096/sub/master.m3u8");
        args.Should().NotContain(a => a.Contains("sub/0.vtt", StringComparison.OrdinalIgnoreCase));
        args.Should().Contain("language=eng");
    }
}
