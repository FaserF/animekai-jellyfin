using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.StreamHub.Features.Streaming;
using Jellyfin.Plugin.StreamHub.Features.Streaming.Configuration;
using Xunit;

namespace Jellyfin.Plugin.StreamHub.Tests.Streaming;

public class SubsonicAndAccessTests
{
    [Fact]
    public void SubsonicAuth_Verify_ValidatesTokenSaltAndPlain()
    {
        const string password = "super-secret-app-password";
        const string salt = "randomsalt123";
        var token = Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(password + salt))).ToLowerInvariant();

        SubsonicAuth.Verify(password, token, salt, null).Should().BeTrue();
        SubsonicAuth.Verify(password, "wrongtoken", salt, null).Should().BeFalse();
        SubsonicAuth.Verify(password, null, null, password).Should().BeTrue();
        SubsonicAuth.Verify(password, null, null, "wrong").Should().BeFalse();
    }

    [Fact]
    public void CatalogSearch_Kinds_FiltersCorrectlyForAnimeAndFilms()
    {
        CatalogSearch.Kinds(isAnime: true, [], []).Should().Equal(BaseItemKind.Series);
        CatalogSearch.Kinds(isAnime: false, [], []).Should().Equal(BaseItemKind.Movie, BaseItemKind.Series);
        CatalogSearch.Kinds(isAnime: false, [BaseItemKind.Movie], []).Should().Equal(BaseItemKind.Movie);
        CatalogSearch.Kinds(isAnime: true, [BaseItemKind.Movie], []).Should().BeEmpty();
    }

    [Fact]
    public void LibraryStreamingLinks_NativePage_ShiftsIndicesByOne()
    {
        LibraryStreamingLinks.NativePage(0, 20).Should().Be((0, 19));
        LibraryStreamingLinks.NativePage(1, 20).Should().Be((0, 20));
        LibraryStreamingLinks.NativePage(21, 20).Should().Be((20, 20));
    }

    [Fact]
    public void StreamingConfiguration_DefaultsAllExternalProvidersToFalse()
    {
        var cfg = new StreamingConfiguration();
        cfg.EnableStreamingChannels.Should().BeFalse();
        cfg.EnableHiAnime.Should().BeFalse();
        cfg.EnableAnimeGg.Should().BeFalse();
        cfg.EnableAnimeHeaven.Should().BeFalse();
        cfg.EnableFilmChannel.Should().BeFalse();
        cfg.EnableFlixHq.Should().BeFalse();
        cfg.EnableMusicChannel.Should().BeFalse();
        cfg.EnableMonochrome.Should().BeFalse();
        cfg.EnableDeezer.Should().BeFalse();
        cfg.EnablePlaylistImport.Should().BeFalse();
        cfg.EnableSubsonic.Should().BeFalse();
    }
}
