using System.IO;
using System.Xml.Serialization;
using FluentAssertions;
using Jellyfin.Plugin.StreamHub.Configuration;
using Jellyfin.Plugin.StreamHub.Features.AiSearch.Search;
using Xunit;

namespace Jellyfin.Plugin.StreamHub.Tests;

public class AiSearchIntegrationTests
{
    [Fact]
    public void PluginConfiguration_ShouldXmlSerializeWithAiSearch()
    {
        var serializer = new XmlSerializer(typeof(PluginConfiguration));
        using var sw = new StringWriter();
        serializer.Serialize(sw, new PluginConfiguration());
        sw.ToString().Should().Contain("AiSearch");
    }

    [Fact]
    public void VectorMath_DotAfterNormalize_ShouldScoreIdenticalVectorsAsOne()
    {
        var a = new float[] { 1f, 2f, 3f };
        var b = new float[] { 1f, 2f, 3f };
        VectorMath.NormalizeInPlace(a);
        VectorMath.NormalizeInPlace(b);

        var score = VectorMath.Dot(a, b);
        score.Should().BeApproximately(1.0f, 1e-5f);
    }
}
