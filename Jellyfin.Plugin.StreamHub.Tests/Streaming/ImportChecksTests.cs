using FluentAssertions;
using Jellyfin.Plugin.StreamHub.Features.Streaming;
using Xunit;

namespace Jellyfin.Plugin.StreamHub.Tests.Streaming;

public class ImportChecksTests
{
    [Theory]
    [InlineData("https://open.spotify.com/playlist/37i9dQZF1DXcBWIGoYBM5M", ImportKind.SpotifyPlaylist, "37i9dQZF1DXcBWIGoYBM5M")]
    [InlineData("https://open.spotify.com/album/4aawyAB9vmqN3uQ7FjRGTy", ImportKind.SpotifyAlbum, "4aawyAB9vmqN3uQ7FjRGTy")]
    [InlineData("https://www.deezer.com/en/playlist/908622995", ImportKind.Deezer, "908622995")]
    [InlineData("https://music.apple.com/us/playlist/todays-hits/pl.f4d106fed2bd41149aaacabb233eb5eb", ImportKind.AppleMusic, "us/playlist/pl.f4d106fed2bd41149aaacabb233eb5eb")]
    public void ImportReaders_Detect_RecognizesSupportedPlaylistUrls(string input, ImportKind expectedKind, string expectedRef)
    {
        var (kind, reference) = ImportReaders.Detect(input);
        kind.Should().Be(expectedKind);
        reference.Should().Be(expectedRef);
    }

    [Fact]
    public void ImportReaders_ParseText_ParsesArtistDashTitleLines()
    {
        var text = "Daft Punk - One More Time\nJustice - D.A.N.C.E.\n";
        var (kind, _) = ImportReaders.Detect(text);
        kind.Should().Be(ImportKind.Text);

        var tracks = ImportReaders.ParseText(text);
        tracks.Should().HaveCount(2);
        tracks[0].Artist.Should().Be("Daft Punk");
        tracks[0].Title.Should().Be("One More Time");
    }

    [Fact]
    public void ImportReaders_ParseCsv_ParsesExportifyColumns()
    {
        var csv = "Track Name,Artist Name(s),Album Name,Duration (ms),ISRC\n"
                + "\"Instant Crush\",\"Daft Punk\",\"Random Access Memories\",337560,USQX91300108\n";
        var tracks = ImportReaders.ParseCsv(csv);
        tracks.Should().ContainSingle();
        tracks[0].Title.Should().Be("Instant Crush");
        tracks[0].Artist.Should().Be("Daft Punk");
        tracks[0].Isrc.Should().Be("USQX91300108");
        tracks[0].DurationMs.Should().Be(337560);
    }
}
