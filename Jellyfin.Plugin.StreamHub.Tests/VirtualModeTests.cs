using System;
using System.Collections.Generic;
using FluentAssertions;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.StreamHub.Providers.CloudStream;
using Jellyfin.Plugin.StreamHub.Virtual;
using Xunit;

namespace Jellyfin.Plugin.StreamHub.Tests;

public class VirtualModeTests
{
    [Fact]
    public void CreateVirtualGuid_ShouldBeDeterministic()
    {
        var g1 = AnimeVirtualStore.CreateVirtualGuid(AnimeVirtualKind.Series, "hianime", "frieren-1");
        var g2 = AnimeVirtualStore.CreateVirtualGuid(AnimeVirtualKind.Series, "hianime", "frieren-1");
        var g3 = AnimeVirtualStore.CreateVirtualGuid(AnimeVirtualKind.Episode, "hianime", "frieren-1");

        g1.Should().Be(g2);
        g1.Should().NotBe(g3);
    }

    [Fact]
    public void RegisterEpisodeAndToBaseItemDto_ShouldMapSeriesAndSeasonIds()
    {
        var store = new AnimeVirtualStore();
        var ep = new CloudStreamEpisode { Id = "ep-101", Title = "The Journey's End", Season = 1, Number = 1 };

        var entry = store.RegisterEpisode("hianime", "frieren-1", "Frieren", ep, "https://img.example/1.jpg", "Overview");
        store.TryGet(entry.VirtualId, out var fetched).Should().BeTrue();

        var dto = AnimeVirtualStore.ToBaseItemDto(fetched);
        dto.Type.Should().Be(BaseItemKind.Episode);
        dto.SeriesName.Should().Be("Frieren");
        dto.ParentIndexNumber.Should().Be(1);
        dto.IndexNumber.Should().Be(1);
        dto.SeriesId.Should().Be(AnimeVirtualStore.CreateVirtualGuid(AnimeVirtualKind.Series, "hianime", "frieren-1"));
    }
}
