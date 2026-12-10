using System;
using System.IO;
using System.Xml.Linq;
using Jellyfin.Plugin.StreamHub.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.StreamHub.Tests;

public class StorageMigrationTests
{
    [Fact]
    public void MigrateLegacyFlatLayout_SplitsTvAndMoviesAndConvertsMovieNfo()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "animekai-mig-" + Guid.NewGuid().ToString("N"));
        try
        {
            var tvLegacy = Path.Combine(tempRoot, "Fairy tail");
            Directory.CreateDirectory(Path.Combine(tvLegacy, "Season 01"));
            File.WriteAllText(Path.Combine(tvLegacy, "tvshow.nfo"), "<tvshow><title>Fairy Tail</title></tvshow>");
            File.WriteAllText(Path.Combine(tvLegacy, "Season 01", "Fairy tail - S01E01.strm"), "https://example.com/1.mkv");

            var movieLegacy = Path.Combine(tempRoot, "Sword art online the movie ordinal scale");
            Directory.CreateDirectory(Path.Combine(movieLegacy, "Season 01"));
            File.WriteAllText(Path.Combine(movieLegacy, "tvshow.nfo"), "<tvshow><title>Ordinal Scale</title><showtitle>Ordinal Scale</showtitle><tmdbid>413594</tmdbid></tvshow>");
            File.WriteAllText(Path.Combine(movieLegacy, "Season 01", "Ordinal Scale - S01E01.strm"), "https://example.com/movie.mkv");

            var migrated = AnimeStorageMigration.MigrateLegacyFlatLayout(tempRoot, NullLogger.Instance);

            Assert.Equal(2, migrated);
            Assert.True(Directory.Exists(Path.Combine(tempRoot, "tv", "Fairy tail", "Season 01")));
            Assert.True(File.Exists(Path.Combine(tempRoot, "tv", "Fairy tail", "tvshow.nfo")));

            var movieDest = Path.Combine(tempRoot, "movies", "Sword art online the movie ordinal scale");
            Assert.True(File.Exists(Path.Combine(movieDest, "Sword art online the movie ordinal scale.strm")));
            Assert.True(File.Exists(Path.Combine(movieDest, "movie.nfo")));
            Assert.False(Directory.Exists(Path.Combine(movieDest, "Season 01")));
            Assert.False(File.Exists(Path.Combine(movieDest, "tvshow.nfo")));

            var movieDoc = XDocument.Load(Path.Combine(movieDest, "movie.nfo"));
            Assert.Equal("movie", movieDoc.Root?.Name.LocalName);
            Assert.Equal("413594", movieDoc.Root?.Element("tmdbid")?.Value);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void MigrateLegacyFlatLayout_DeduplicatesAndMapsSlimeSpecialsToSeason00()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "animekai-slime-" + Guid.NewGuid().ToString("N"));
        var tvLibRoot = Path.Combine(tempRoot, "tvlib");
        var akRoot = Path.Combine(tempRoot, "animekai");
        try
        {
            var slimeMainS00 = Path.Combine(tvLibRoot, "That Time I Got Reincarnated as a Slime (2018)", "Season 00");
            Directory.CreateDirectory(slimeMainS00);
            File.WriteAllText(Path.Combine(slimeMainS00, "Slime - S00E04.mkv"), "existing-mkv");

            var slimeOad = Path.Combine(akRoot, "tv", "That time i got reincarnated as a slime OAD", "Season 01");
            Directory.CreateDirectory(slimeOad);
            File.WriteAllText(Path.Combine(slimeOad, "OAD - S01E01 - The Tragedy of M.strm"), "https://example.com/1.mkv");
            File.WriteAllText(Path.Combine(slimeOad, "OAD - S01E04 - Teacher Part 2.strm"), "https://example.com/4.mkv");

            AnimeStorageMigration.MigrateLegacyFlatLayout(akRoot, NullLogger.Instance, new[] { tvLibRoot });

            // S00E01 should be added cleanly, S00E04 should NOT be duplicated, and redundant folder removed
            Assert.True(File.Exists(Path.Combine(slimeMainS00, "That Time I Got Reincarnated as a Slime - S00E01 - The Tragedy of M.strm")));
            Assert.False(File.Exists(Path.Combine(slimeMainS00, "That Time I Got Reincarnated as a Slime - S00E04 - Teacher Part 2.strm")));
            Assert.True(File.Exists(Path.Combine(slimeMainS00, "Slime - S00E04.mkv")));
            Assert.False(Directory.Exists(Path.Combine(akRoot, "tv", "That time i got reincarnated as a slime OAD")));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Theory]
    [InlineData("The Rising of the Shield Hero Season 2", "the-rising-of-the-shield-hero-season-2-882", "The Rising of the Shield Hero", 2, 0)]
    [InlineData("The Rising of the Shield Hero Season 4", "the-rising-of-the-shield-hero-season-4-271", "The Rising of the Shield Hero", 4, 0)]
    [InlineData("Mushoku Tensei: Jobless Reincarnation Part 2", "mushoku-tensei-jobless-reincarnation-part-2-453", "Mushoku Tensei: Jobless Reincarnation", 1, 11)]
    [InlineData("Mushoku Tensei: Jobless Reincarnation Season 2 Part 2", "mushoku-tensei-jobless-reincarnation-season-2-part-2-147", "Mushoku Tensei: Jobless Reincarnation", 2, 11)]
    [InlineData("Welcome to Demon School! Iruma-kun Season 3", "welcome-to-demon-school-iruma-kun-season-3-954", "Welcome to Demon School! Iruma-kun", 3, 0)]
    [InlineData("Rascal Does Not Dream of Santa Claus", "rascal-does-not-dream-of-santa-claus-249", "Rascal does not dream of bunny girl senpai", 2, 0)]
    public void ResolveCanonicalSeriesAndSeason_MapsMultiSeasonAndCours(string title, string slug, string expectedBase, int expectedSeason, int expectedOffset)
    {
        var (baseTitle, season, offset) = AnimeSeasonMapper.ResolveCanonicalSeriesAndSeason(title, slug);
        Assert.Equal(expectedBase, baseTitle);
        Assert.Equal(expectedSeason, season);
        Assert.Equal(expectedOffset, offset);
    }

    [Fact]
    public void ResolveDynamicMapping_GroupsSpecialsBonusOnasAndTrailingSeasonOne()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"ak-mapper-test-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(Path.Combine(tempRoot, "Lord of mysteries"));
            Directory.CreateDirectory(Path.Combine(tempRoot, "Grimgar ashes and illusions"));
            Directory.CreateDirectory(Path.Combine(tempRoot, "Fate Stay Night Unlimited Blade Works (2014)"));
            var roots = new[] { tempRoot };

            var (dropkickTitle, dropkickSeason, _, dropkickSpecial) = AnimeSeasonMapper.ResolveDynamicMapping(
                "Dropkick on my devil episode 12", "dropkick-on-my-devil-episode-12-4581", null, roots);
            Assert.Equal("Dropkick on my devil", dropkickTitle);
            Assert.Equal(0, dropkickSeason);
            Assert.True(dropkickSpecial);

            var (lomTitle, lomSeason, _, lomSpecial) = AnimeSeasonMapper.ResolveDynamicMapping(
                "Lord of mysteries old neil s mysticism class", "lord-of-mysteries-old-neil-s-mysticism-class-10237", null, roots);
            Assert.Equal("Lord of mysteries", lomTitle);
            Assert.Equal(0, lomSeason);
            Assert.True(lomSpecial);

            var (grimgarTitle, grimgarSeason, _, grimgarSpecial) = AnimeSeasonMapper.ResolveDynamicMapping(
                "Grimgar staking our youths on the bath wall one more centimeter", "grimgar-staking-our-youths-on-the-bath-wall-one-more-centimeter-1186", null, roots);
            Assert.Equal("Grimgar ashes and illusions", grimgarTitle);
            Assert.Equal(0, grimgarSeason);
            Assert.True(grimgarSpecial);

            var (fateTitle, fateSeason, _, fateSpecial) = AnimeSeasonMapper.ResolveDynamicMapping(
                "Fatestay night unlimited blade works 1", "fatestay-night-unlimited-blade-works-1-1113", null, roots);
            Assert.Equal("Fate Stay Night Unlimited Blade Works (2014)", fateTitle);
            Assert.Equal(1, fateSeason);
            Assert.False(fateSpecial);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }
}
