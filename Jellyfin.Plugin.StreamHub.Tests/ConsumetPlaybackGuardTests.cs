using Jellyfin.Plugin.StreamHub.Services;
using Xunit;

namespace Jellyfin.Plugin.StreamHub.Tests;

public class ConsumetPlaybackGuardTests
{
    [Fact]
    public void ShouldRevertPlayedOnStop_RevertsWhenLiveStreamStoppedEarly()
    {
        var result = ConsumetPlaybackGuardService.ShouldRevertPlayedOnStop(
            wasAlreadyPlayedAtStart: false,
            isPlayedNow: true,
            playedToCompletion: true,
            positionTicks: TimeSpan.FromSeconds(45).Ticks,
            itemRunTimeTicks: null,
            mediaSourceRunTimeTicks: TimeSpan.FromMinutes(24).Ticks,
            isMovie: false,
            wasLiveStreamed: true);

        Assert.True(result);
    }

    [Fact]
    public void ShouldRevertPlayedOnStop_RevertsWhenProbedRuntimeWasTinyLiveChunk()
    {
        var result = ConsumetPlaybackGuardService.ShouldRevertPlayedOnStop(
            wasAlreadyPlayedAtStart: false,
            isPlayedNow: true,
            playedToCompletion: true,
            positionTicks: TimeSpan.FromSeconds(30).Ticks,
            itemRunTimeTicks: TimeSpan.FromSeconds(30).Ticks,
            mediaSourceRunTimeTicks: null,
            isMovie: false,
            wasLiveStreamed: true);

        Assert.True(result);
    }

    [Fact]
    public void ShouldRevertPlayedOnStop_AllowsLegitimateEpisodeCompletion()
    {
        var result = ConsumetPlaybackGuardService.ShouldRevertPlayedOnStop(
            wasAlreadyPlayedAtStart: false,
            isPlayedNow: true,
            playedToCompletion: true,
            positionTicks: TimeSpan.FromMinutes(22).Ticks,
            itemRunTimeTicks: TimeSpan.FromMinutes(24).Ticks,
            mediaSourceRunTimeTicks: TimeSpan.FromMinutes(24).Ticks,
            isMovie: false,
            wasLiveStreamed: true);

        Assert.False(result);
    }

    [Fact]
    public void ShouldRevertPlayedOnStop_PreservesAlreadyPlayedItemOnRewatch()
    {
        var result = ConsumetPlaybackGuardService.ShouldRevertPlayedOnStop(
            wasAlreadyPlayedAtStart: true,
            isPlayedNow: true,
            playedToCompletion: false,
            positionTicks: TimeSpan.FromSeconds(15).Ticks,
            itemRunTimeTicks: TimeSpan.FromMinutes(24).Ticks,
            mediaSourceRunTimeTicks: TimeSpan.FromMinutes(24).Ticks,
            isMovie: false,
            wasLiveStreamed: true);

        Assert.False(result);
    }

    [Fact]
    public void ConsumetPreferredAudio_DefaultsToJapaneseSub()
    {
        var cfg = new Jellyfin.Plugin.StreamHub.Configuration.PluginConfiguration();
        Assert.Equal("sub", cfg.ConsumetPreferredAudio);
    }

    [Fact]
    public void BuildOrderedAudioIndices_KeepsEnglishFirstWhenDubPreferred()
    {
        var tracks = new List<(string LangCode, string Title)>
        {
            ("jpn", "Japanese"),
            ("deu", "German"),
            ("eng", "English")
        };

        var dubOrder = MkvDualAudioHelper.BuildOrderedAudioIndices(tracks, "dub");
        Assert.Equal(new[] { 2, 1, 0 }, dubOrder);

        var subOrder = MkvDualAudioHelper.BuildOrderedAudioIndices(tracks, "sub");
        Assert.Equal(new[] { 0, 2, 1 }, subOrder);
    }
}
