using System.Collections.Concurrent;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.StreamHub.Services;

/// <summary>
/// Prevents live-piped or missing-runtime Consumet .strm streams from being falsely marked as
/// completely watched (Played = true) when the user backs out before finishing the episode.
/// </summary>
public sealed class ConsumetPlaybackGuardService : IHostedService
{
    private const double CompletionThresholdRatio = 0.85;
    private static readonly long MinValidRuntimeTicks = TimeSpan.FromMinutes(3).Ticks;

    private readonly ISessionManager _sessionManager;
    private readonly IUserDataManager _userDataManager;
    private readonly IUserManager _userManager;
    private readonly ILogger<ConsumetPlaybackGuardService> _logger;
    private readonly ConcurrentDictionary<(Guid UserId, Guid ItemId), bool> _playedAtStart = new();
    private readonly ConcurrentDictionary<(Guid UserId, Guid ItemId), long> _lastProgressTicks = new();

    public ConsumetPlaybackGuardService(
        ISessionManager sessionManager,
        IUserDataManager userDataManager,
        IUserManager userManager,
        ILogger<ConsumetPlaybackGuardService> logger)
    {
        _sessionManager = sessionManager;
        _userDataManager = userDataManager;
        _userManager = userManager;
        _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _sessionManager.PlaybackStart += OnPlaybackStart;
        _sessionManager.PlaybackProgress += OnPlaybackProgress;
        _sessionManager.PlaybackStopped += OnPlaybackStopped;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _sessionManager.PlaybackStart -= OnPlaybackStart;
        _sessionManager.PlaybackProgress -= OnPlaybackProgress;
        _sessionManager.PlaybackStopped -= OnPlaybackStopped;
        _playedAtStart.Clear();
        _lastProgressTicks.Clear();
        return Task.CompletedTask;
    }

    private void OnPlaybackProgress(object? sender, PlaybackProgressEventArgs e)
    {
        try
        {
            if (e.Item == null || e.Session == null || e.Session.UserId.Equals(Guid.Empty) || (e.PlaybackPositionTicks ?? 0) <= 0)
            {
                return;
            }

            if (IsConsumetOrStrmItem(e.Item, e.MediaInfo?.Path, e.MediaSourceId))
            {
                _lastProgressTicks[(e.Session.UserId, e.Item.Id)] = e.PlaybackPositionTicks!.Value;
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "ConsumetPlaybackGuardService failed to record PlaybackProgress");
        }
    }

    private void OnPlaybackStart(object? sender, PlaybackProgressEventArgs e)
    {
        try
        {
            if (e.Item == null || e.Session == null || e.Session.UserId.Equals(Guid.Empty))
            {
                return;
            }

            if (!IsConsumetOrStrmItem(e.Item, e.MediaInfo?.Path, e.MediaSourceId))
            {
                return;
            }

            var user = _userManager.GetUserById(e.Session.UserId);
            if (user == null)
            {
                return;
            }

            var data = _userDataManager.GetUserData(user, e.Item);
            _playedAtStart[(e.Session.UserId, e.Item.Id)] = data?.Played == true;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "ConsumetPlaybackGuardService failed to record PlaybackStart state");
        }
    }

    private void OnPlaybackStopped(object? sender, PlaybackStopEventArgs e)
    {
        try
        {
            if (e.Item == null || e.Session == null || e.Session.UserId.Equals(Guid.Empty))
            {
                return;
            }

            var key = (e.Session.UserId, e.Item.Id);
            var hadStart = _playedAtStart.TryRemove(key, out var wasAlreadyPlayed);
            _lastProgressTicks.TryRemove(key, out var lastProgressTicks);

            if (!IsConsumetOrStrmItem(e.Item, e.MediaInfo?.Path, e.MediaSourceId))
            {
                return;
            }

            var user = _userManager.GetUserById(e.Session.UserId);
            if (user == null)
            {
                return;
            }

            var data = _userDataManager.GetUserData(user, e.Item);
            if (data == null)
            {
                return;
            }

            var positionTicks = Math.Max(e.PlaybackPositionTicks ?? 0, Math.Max(data.PlaybackPositionTicks, lastProgressTicks));
            var wasLive = MkvRemuxHelper.WasLiveStreamedRecently(e.MediaInfo?.Path, e.Item.Path);

            if (!ShouldRevertPlayedOnStop(
                    hadStart && wasAlreadyPlayed,
                    data.Played,
                    e.PlayedToCompletion,
                    positionTicks,
                    e.Item.RunTimeTicks,
                    e.MediaInfo?.RunTimeTicks,
                    e.Item is Movie,
                    wasLive))
            {
                if (positionTicks > 0 && data.PlaybackPositionTicks <= 0)
                {
                    data.PlaybackPositionTicks = positionTicks;
                    _userDataManager.SaveUserData(user, e.Item, data, UserDataSaveReason.PlaybackFinished, CancellationToken.None);
                }

                return;
            }

            data.Played = false;
            if (positionTicks > 0 && data.PlaybackPositionTicks <= 0)
            {
                data.PlaybackPositionTicks = positionTicks;
            }

            if (data.PlayCount > 0 && !(hadStart && wasAlreadyPlayed))
            {
                data.PlayCount = Math.Max(0, data.PlayCount - 1);
            }

            _userDataManager.SaveUserData(user, e.Item, data, UserDataSaveReason.PlaybackFinished, CancellationToken.None);
            _logger.LogInformation(
                "Reverted false Played=true on stop for '{Item}' (pos={PosSec:F0}s, live={Live})",
                e.Item.Name,
                TimeSpan.FromTicks(positionTicks).TotalSeconds,
                wasLive);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "ConsumetPlaybackGuardService error handling PlaybackStopped for '{Item}'", e.Item?.Name);
        }
    }

    internal static bool IsConsumetOrStrmItem(BaseItem item, string? mediaPath, string? mediaSourceId)
    {
        if (!string.IsNullOrWhiteSpace(mediaSourceId) &&
            mediaSourceId.Contains("_consumet_", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(mediaPath) &&
            mediaPath.Contains("/AnimeKai/Stream/", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return !string.IsNullOrWhiteSpace(item.Path) &&
               item.Path.EndsWith(".strm", StringComparison.OrdinalIgnoreCase);
    }

    public static bool ShouldRevertPlayedOnStop(
        bool wasAlreadyPlayedAtStart,
        bool isPlayedNow,
        bool playedToCompletion,
        long positionTicks,
        long? itemRunTimeTicks,
        long? mediaSourceRunTimeTicks,
        bool isMovie,
        bool wasLiveStreamed)
    {
        if (wasAlreadyPlayedAtStart)
        {
            return false;
        }

        if (!isPlayedNow && !playedToCompletion)
        {
            return false;
        }

        if (playedToCompletion && positionTicks >= TimeSpan.FromMinutes(5).Ticks)
        {
            return false;
        }

        var candidateRuntime = Math.Max(itemRunTimeTicks ?? 0, mediaSourceRunTimeTicks ?? 0);
        var effectiveRuntimeTicks = candidateRuntime >= MinValidRuntimeTicks
            ? candidateRuntime
            : TimeSpan.FromMinutes(isMovie ? 105 : 24).Ticks;

        var thresholdTicks = (long)(effectiveRuntimeTicks * CompletionThresholdRatio);
        return positionTicks < thresholdTicks || (wasLiveStreamed && positionTicks <= 0);
    }
}
