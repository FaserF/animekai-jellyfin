using System;
using Jellyfin.Plugin.StreamHub.Configuration;
using Jellyfin.Plugin.StreamHub.Controllers;
using Jellyfin.Plugin.StreamHub.Providers.Movies;
using Jellyfin.Plugin.StreamHub.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.StreamHub.Tests;

public class MovieTvTests
{
    [Fact]
    public void SignedStreamUrl_VerifiesValidAndRejectsTamperedOrExpired()
    {
        var config = new PluginConfiguration
        {
            PublicServerUrl = "https://stream.example.com",
            StreamSigningSecret = "REDACTED_SECRET_76404"
        };

        var url = MovieTvStreamProvider.BuildSignedStreamUrl(config, "cinemeta", "tt1375666", "tt1375666");
        var uri = new Uri(url);
        var query = System.Web.HttpUtility.ParseQueryString(uri.Query);

        var exp = long.Parse(query["exp"]!);
        var sig = query["sig"]!;

        Assert.True(MovieTvController.VerifySignature(config, "cinemeta", "tt1375666", "tt1375666", exp, sig));
        Assert.False(MovieTvController.VerifySignature(config, "cinemeta", "tt9999999", "tt1375666", exp, sig));
        Assert.False(MovieTvController.VerifySignature(config, "cinemeta", "tt1375666", "tt1375666", 1000, sig));
    }

    [Fact]
    public void BuildCapsXml_IncludesMoviesAndTvHdCategories()
    {
        var service = new NewznabIndexerService(new System.Net.Http.HttpClient(), NullLogger<NewznabIndexerService>.Instance);
        var xml = service.BuildCapsXml();

        Assert.Contains("id=\"2040\"", xml);
        Assert.Contains("id=\"5040\"", xml);
        Assert.Contains("id=\"5070\"", xml);
    }
}
