using FluentAssertions;
using Jellyfin.Plugin.StreamHub.Features.Streaming;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Model.Entities;
using Xunit;

namespace Jellyfin.Plugin.StreamHub.Tests.Streaming;

public class MetadataChecksTests
{
    [Fact]
    public void ChannelMetadata_Plan_UpdatesFieldsAndMergesTagsWithoutDroppingExisting()
    {
        var series = new Series
        {
            Name = "Frieren",
            Tags = ["Streamable"],
            ProviderIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["AniList"] = "154587" }
        };

        var info = new ChannelItemInfo
        {
            Id = "title/popular/154587",
            Name = "Frieren",
            Genres = ["Adventure", "Fantasy"],
            Studios = ["Madhouse"],
            CommunityRating = 9.1f,
            Tags = ["StreamHub"],
            ProviderIds = new Dictionary<string, string> { ["Mal"] = "52991" }
        };

        var changed = ChannelMetadata.Plan(series, info, new Artwork(Backdrop: "https://image.tmdb.org/t/p/original/bg.jpg"));
        changed.Should().BeTrue();
        series.Genres.Should().Equal("Adventure", "Fantasy");
        series.Studios.Should().Equal("Madhouse");
        series.CommunityRating.Should().Be(9.1f);
        series.Tags.Should().Contain(["Streamable", "StreamHub"]);
        series.ProviderIds.Should().ContainKey("AniList").And.ContainKey("Mal");
    }

    [Fact]
    public void ChannelMetadata_AddImage_RejectsNonHttpsUrls()
    {
        var series = new Series { Name = "Test" };
        ChannelMetadata.AddImage(series, ImageType.Backdrop, "http://insecure.example.com/bg.jpg").Should().BeFalse();
        ChannelMetadata.AddImage(series, ImageType.Backdrop, "https://cdn.example.com/bg.jpg").Should().BeTrue();
    }
}
