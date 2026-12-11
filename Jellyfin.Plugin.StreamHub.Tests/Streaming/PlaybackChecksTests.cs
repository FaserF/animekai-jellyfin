using System.Net;
using FluentAssertions;
using Jellyfin.Plugin.StreamHub.Features.Streaming;
using Xunit;

namespace Jellyfin.Plugin.StreamHub.Tests.Streaming;

public class PlaybackChecksTests
{
    [Theory]
    [InlineData("127.0.0.1", false)]
    [InlineData("10.0.0.5", false)]
    [InlineData("192.168.1.10", false)]
    [InlineData("172.16.0.1", false)]
    [InlineData("100.64.0.1", false)]
    [InlineData("169.254.169.254", false)]
    [InlineData("::1", false)]
    [InlineData("8.8.8.8", true)]
    [InlineData("1.1.1.1", true)]
    public void SafeHttp_IsPublicAddress_BlocksPrivateAndCgnat(string ip, bool expectedPublic)
    {
        SafeHttp.IsPublicAddress(IPAddress.Parse(ip)).Should().Be(expectedPublic);
    }

    [Fact]
    public void SafeHttp_ValidateOpen_RejectsPrivilegedNonWebPortsAndLiterals()
    {
        Action sshPort = () => SafeHttp.ValidateOpen(new Uri("https://example.com:22/file.m3u8"));
        sshPort.Should().Throw<ProviderException>();

        Action loopback = () => SafeHttp.ValidateOpen(new Uri("http://127.0.0.1:8096/test"));
        loopback.Should().Throw<ProviderException>();

        Action valid = () => SafeHttp.ValidateOpen(new Uri("https://cdn.example.com/playlist.m3u8"));
        valid.Should().NotThrow();
    }

    [Fact]
    public void Hls_Pick_PrefersHeightWithinCap_AndH264WhenRequested()
    {
        var variants = new[]
        {
            new Hls.Variant(2160, false, 15_000_000, "hev1.1.6.L150"),
            new Hls.Variant(1080, false, 6_000_000, "hev1.1.6.L120"),
            new Hls.Variant(1080, true, 5_000_000, "avc1.640028"),
            new Hls.Variant(720, true, 3_000_000, "avc1.4d401f")
        };

        Hls.Pick(variants, maxHeight: 1080, preferH264: true).Should().Be(2);
        Hls.Pick(variants, maxHeight: 720, preferH264: true).Should().Be(3);
        Hls.Pick(variants, maxHeight: null, preferH264: false).Should().Be(0);
    }

    [Fact]
    public void Hls_RewriteMaster_RewritesToLoopbackIndices()
    {
        var links = new HlsLinks();
        var master = """
                     #EXTM3U
                     #EXT-X-STREAM-INF:BANDWIDTH=5000000,RESOLUTION=1920x1080,CODECS="avc1.640028"
                     https://cdn.example.com/1080p/index.m3u8
                     #EXT-X-STREAM-INF:BANDWIDTH=2000000,RESOLUTION=1280x720,CODECS="avc1.4d401f"
                     https://cdn.example.com/720p/index.m3u8
                     """;

        var rewritten = Hls.RewriteMaster(master, new Uri("https://cdn.example.com/master.m3u8"), links, maxHeight: 1080, preferH264: true);
        rewritten.Should().Contain("p/0.m3u8");
        rewritten.Should().NotContain("https://cdn.example.com/1080p");
        links.Get(0).Should().Be(new Uri("https://cdn.example.com/1080p/index.m3u8"));
    }

    [Fact]
    public void Hls_WebVtt_ConvertsSrtTimestamps()
    {
        var srt = "1\n00:00:01,500 --> 00:00:03,000\nHello\n";
        var vtt = Hls.WebVtt(srt);
        vtt.Should().StartWith("WEBVTT");
        vtt.Should().Contain("00:00:01.500 --> 00:00:03.000");
    }
}
