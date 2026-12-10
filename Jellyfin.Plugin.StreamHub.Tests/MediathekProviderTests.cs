using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Jellyfin.Plugin.StreamHub.Configuration;
using Jellyfin.Plugin.StreamHub.Providers;
using Jellyfin.Plugin.StreamHub.Providers.Mediathek;
using Jellyfin.Plugin.StreamHub.Providers.Mediathek.Configuration;
using Jellyfin.Plugin.StreamHub.Providers.Mediathek.Services.Subscriptions;
using MediathekView.Api;
using MediathekView.Api.External;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;
using RootPluginConfiguration = Jellyfin.Plugin.StreamHub.Configuration.PluginConfiguration;

namespace Jellyfin.Plugin.StreamHub.Tests;

public class MediathekProviderTests
{
    [Fact]
    public void MediathekStreamProvider_ShouldBelongToMediathekCategory()
    {
        var subProcessor = new Mock<ISubscriptionProcessor>();
        var apiClient = new Mock<IMediathekViewApiClient>();
        var configProvider = new Mock<IConfigurationProvider>();

        var provider = new MediathekStreamProvider(
            NullLogger<MediathekStreamProvider>.Instance,
            subProcessor.Object,
            apiClient.Object,
            configProvider.Object);

        provider.ProviderId.Should().Be("mediathek");
        provider.Category.Should().Be(ProviderCategory.Mediathek);
    }

    [Fact]
    public async Task MediathekStreamProvider_WhenDisabled_ShouldReturnZeroSynced()
    {
        var subProcessor = new Mock<ISubscriptionProcessor>();
        var apiClient = new Mock<IMediathekViewApiClient>();
        var configProvider = new Mock<IConfigurationProvider>();

        var provider = new MediathekStreamProvider(
            NullLogger<MediathekStreamProvider>.Instance,
            subProcessor.Object,
            apiClient.Object,
            configProvider.Object);

        var config = new RootPluginConfiguration();
        provider.IsEnabled(config).Should().BeFalse();

        var result = await provider.SyncEpisodesAsync(
            new SyncContext(config, "/data/mediathek", false),
            null,
            CancellationToken.None);

        result.Success.Should().BeTrue();
        result.EpisodesSynced.Should().Be(0);
    }

    [Fact]
    public void QueryParser_ShouldParseExclusionTerms()
    {
        var parser = new QueryParser();
        var parsed = parser.Parse("Terra X !Wetter !Trailer", null, null, null);

        parsed.Should().NotBeEmpty();
    }

    [Fact]
    public void PluginConfiguration_ShouldXmlSerializeWithMediathek()
    {
        var serializer = new System.Xml.Serialization.XmlSerializer(typeof(RootPluginConfiguration));
        using var sw = new System.IO.StringWriter();
        serializer.Serialize(sw, new RootPluginConfiguration());
        sw.ToString().Should().Contain("Mediathek");
    }
}
