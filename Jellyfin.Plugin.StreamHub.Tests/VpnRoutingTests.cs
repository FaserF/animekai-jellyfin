using Jellyfin.Plugin.StreamHub.Configuration;
using Jellyfin.Plugin.StreamHub.Services;
using Xunit;

namespace Jellyfin.Plugin.StreamHub.Tests;

public class VpnRoutingTests
{
    [Fact]
    public void IsLegallyUncertain_RoutesUncertainProvidersOnlyByDefault()
    {
        var cfg = new PluginConfiguration
        {
            EnableVpn = true,
            VpnMode = "KomodoOnDemand",
            VpnRouteScope = "UncertainOnly",
            VpnProxyUrl = "http://172.17.0.1:18888"
        };

        Assert.True(VpnRoutingService.IsLegallyUncertain(cfg, "sflix"));
        Assert.True(VpnRoutingService.IsLegallyUncertain(cfg, "flixhq"));
        Assert.True(VpnRoutingService.IsLegallyUncertain(cfg, "hianime"));
        Assert.True(VpnRoutingService.IsLegallyUncertain(cfg, "consumet"));
        Assert.False(VpnRoutingService.IsLegallyUncertain(cfg, "consumet", "https://graphql.anilist.co"));
        Assert.False(VpnRoutingService.IsLegallyUncertain(cfg, "aniskip", "https://api.aniskip.com/v2/skip-times/1/1"));
    }

    [Fact]
    public void IsLegallyUncertain_RespectsOffAndAllScopes()
    {
        var offCfg = new PluginConfiguration { EnableVpn = false, VpnMode = "Off" };
        Assert.False(VpnRoutingService.IsLegallyUncertain(offCfg, "sflix"));

        var allCfg = new PluginConfiguration { EnableVpn = true, VpnMode = "HttpProxy", VpnRouteScope = "All" };
        Assert.True(VpnRoutingService.IsLegallyUncertain(allCfg, "aniskip", "https://api.aniskip.com"));
    }

    [Fact]
    public void GetRecommendedPrivadoEndpoint_ReturnsStreamingEndpoints()
    {
        Assert.Equal("zrh-001.vpn.privado.io", VpnRoutingService.GetRecommendedPrivadoEndpoint("CH"));
        Assert.Equal("ams-001.vpn.privado.io", VpnRoutingService.GetRecommendedPrivadoEndpoint("NL"));
        Assert.Equal("tia-005.vpn.privado.io", VpnRoutingService.GetRecommendedPrivadoEndpoint("AL"));
        Assert.Equal("zrh-001.vpn.privado.io", VpnRoutingService.GetRecommendedPrivadoEndpoint(null));
    }

    [Fact]
    public void AnimeMultiSource_DetectsFanEditsAndSafeFallback()
    {
        Assert.True(Jellyfin.Plugin.StreamHub.Providers.AnimeKaiLocalSeriesProvider.IsFanEditPath("/data/animekai/tv/One Pace/Season 01"));
        Assert.True(Jellyfin.Plugin.StreamHub.Providers.AnimeKaiLocalSeriesProvider.IsFanEditPath("/data/animekai/tv/Naruto Kai/Season 01"));
        Assert.False(Jellyfin.Plugin.StreamHub.Providers.AnimeKaiLocalSeriesProvider.IsFanEditPath("/data/animekai/tv/86 Eighty Six"));
        Assert.False(Jellyfin.Plugin.StreamHub.Providers.AnimeKaiLocalSeriesProvider.IsAnimeMultiSourceInstalled());
    }
}
