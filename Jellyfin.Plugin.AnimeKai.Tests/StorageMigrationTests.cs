using System;
using System.IO;
using System.Xml.Linq;
using Jellyfin.Plugin.AnimeKai.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.AnimeKai.Tests;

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
            File.WriteAllText(Path.Combine(slimeMainS00, "Slime - S00E05.mkv"), "existing-mkv");

            var slimeOad = Path.Combine(akRoot, "tv", "That time i got reincarnated as a slime oad", "Season 01");
            Directory.CreateDirectory(slimeOad);
            File.WriteAllText(Path.Combine(slimeOad, "OAD - S01E01 - The Tragedy of M.strm"), "https://example.com/1.mkv");
            File.WriteAllText(Path.Combine(slimeOad, "OAD - S01E04 - Teacher Part 2.strm"), "https://example.com/4.mkv");

            AnimeStorageMigration.MigrateLegacyFlatLayout(akRoot, NullLogger.Instance, new[] { tvLibRoot });

            // S00E02 should be added cleanly without S01 prefix, S00E05 should NOT be duplicated, and redundant folder removed
            Assert.True(File.Exists(Path.Combine(slimeMainS00, "That Time I Got Reincarnated as a Slime - S00E02 - The Tragedy of M.strm")));
            Assert.False(File.Exists(Path.Combine(slimeMainS00, "That Time I Got Reincarnated as a Slime - S00E05 - Teacher Part 2.strm")));
            Assert.True(File.Exists(Path.Combine(slimeMainS00, "Slime - S00E05.mkv")));
            Assert.False(Directory.Exists(Path.Combine(akRoot, "tv", "That time i got reincarnated as a slime oad")));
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
