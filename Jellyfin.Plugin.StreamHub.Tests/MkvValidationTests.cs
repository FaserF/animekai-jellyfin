using Jellyfin.Plugin.StreamHub.Services;
using Xunit;

namespace Jellyfin.Plugin.StreamHub.Tests;

public class MkvValidationTests
{
    [Fact]
    public void ParseFfprobeDurations_DetectsTruncatedVideoWithFullSubtitle()
    {
        const string sample = """
            [STREAM]
            codec_type=video
            duration=N/A
            TAG:DURATION=00:07:52.097000000
            [/STREAM]
            [STREAM]
            codec_type=audio
            duration=N/A
            TAG:DURATION=00:07:52.100000000
            [/STREAM]
            [STREAM]
            codec_type=subtitle
            duration=N/A
            TAG:DURATION=00:25:29.994000000
            [/STREAM]
            [FORMAT]
            duration=1529.994000
            [/FORMAT]
            """;

        var (videoSec, formatSec) = MkvDualAudioHelper.ParseFfprobeDurations(sample);
        Assert.InRange(videoSec, 472.0, 472.2);
        Assert.InRange(formatSec, 1529.9, 1530.1);
        Assert.True(videoSec < formatSec * 0.90);
    }

    [Fact]
    public void ParseFfprobeDurations_AcceptsCompleteVideo()
    {
        const string sample = """
            [STREAM]
            codec_type=video
            duration=N/A
            TAG:DURATION=00:26:01.143000000
            [/STREAM]
            [FORMAT]
            duration=1561.143000
            [/FORMAT]
            """;

        var (videoSec, formatSec) = MkvDualAudioHelper.ParseFfprobeDurations(sample);
        Assert.InRange(videoSec, 1561.0, 1561.2);
        Assert.InRange(formatSec, 1561.0, 1561.2);
        Assert.True(videoSec >= formatSec * 0.90);
    }

    [Fact]
    public void ParseFfprobeDurations_ReturnsZeroWhenNoVideoStream()
    {
        const string sample = """
            [STREAM]
            codec_type=subtitle
            TAG:DURATION=00:25:29.994000000
            [/STREAM]
            [FORMAT]
            duration=1529.994000
            [/FORMAT]
            """;

        var (videoSec, _) = MkvDualAudioHelper.ParseFfprobeDurations(sample);
        Assert.Equal(0, videoSec);
    }
}
