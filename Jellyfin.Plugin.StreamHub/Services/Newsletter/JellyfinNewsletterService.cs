using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Mail;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.StreamHub.Configuration;
using Jellyfin.Plugin.StreamHub.Providers;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.StreamHub.Services.Newsletter;

/// <summary>
/// Built-in Jellyfin newsletter service replacing the external jellyfin-newsletter container.
/// Supports Emby vs Jellyfin source tagging, YouTube/Anime filtering, franchise grouping, and German formatting.
/// </summary>
public sealed class JellyfinNewsletterService
{
    private readonly ILibraryManager _libraryManager;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<JellyfinNewsletterService> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="JellyfinNewsletterService"/> class.
    /// </summary>
    public JellyfinNewsletterService(
        ILibraryManager libraryManager,
        IHttpClientFactory httpClientFactory,
        ILogger<JellyfinNewsletterService> logger)
    {
        _libraryManager = libraryManager;
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    /// <summary>
    /// Collects newly added movies/series and builds the newsletter preview without sending.
    /// </summary>
    public Task<(string Subject, string Html, int MovieCount, int SeriesCount, DateTime PeriodStartUtc, DateTime PeriodEndUtc)> PreviewNewsletterAsync(
        PluginConfiguration config,
        int? observedDaysOverride = null,
        DateTime? sinceUtcOverride = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var (cutoffUtc, nowUtc, movies, series, subject, html) = PrepareNewsletter(config, observedDaysOverride, sinceUtcOverride);
        return Task.FromResult((subject, html, movies.Count, series.Count, cutoffUtc, nowUtc));
    }

    /// <summary>
    /// Collects newly added movies/series and sends the newsletter email via SMTP or Microsoft Graph.
    /// </summary>
    public async Task<(bool Sent, int MovieCount, int SeriesCount, string Message)> SendNewsletterAsync(
        PluginConfiguration config,
        string? recipientOverride = null,
        int? observedDaysOverride = null,
        bool updateLastSent = true,
        CancellationToken cancellationToken = default,
        DateTime? sinceUtcOverride = null)
    {
        _logger.LogInformation("Newsletter run started (recipientOverride={Recipient}, daysOverride={Days}, sinceOverride={Since:O}).",
            recipientOverride ?? "(configured)", observedDaysOverride, sinceUtcOverride);
        var (_, nowUtc, movies, series, subject, html) = PrepareNewsletter(config, observedDaysOverride, sinceUtcOverride);
        if (movies.Count == 0 && series.Count == 0)
        {
            return (false, 0, 0, "No new non-excluded movies or series found in the observed period.");
        }

        var recipients = !string.IsNullOrWhiteSpace(recipientOverride)
            ? SplitCsv(recipientOverride)
            : SplitCsv(config.NewsletterRecipients);
        if (recipients.Count == 0)
        {
            return (false, movies.Count, series.Count, "No newsletter recipients configured.");
        }

        await SendEmailAsync(config, recipients, subject, html, cancellationToken).ConfigureAwait(false);
        if (updateLastSent && string.IsNullOrWhiteSpace(recipientOverride) && Plugin.Instance != null)
        {
            Plugin.Instance.Configuration.NewsletterLastSentUtc = nowUtc;
            Plugin.Instance.SaveConfiguration();
        }

        _logger.LogInformation("Newsletter sent to {Count} recipient(s): {Movies} movies, {Series} series.", recipients.Count, movies.Count, series.Count);
        return (true, movies.Count, series.Count, $"Newsletter sent to {string.Join(", ", recipients)} ({movies.Count} movies, {series.Count} series).");
    }

    private (DateTime CutoffUtc, DateTime NowUtc, List<NewsletterEntry> Movies, List<NewsletterEntry> Series, string Subject, string Html) PrepareNewsletter(
        PluginConfiguration config,
        int? observedDaysOverride,
        DateTime? sinceUtcOverride)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var nowUtc = DateTime.UtcNow;
        var days = observedDaysOverride is > 0 ? observedDaysOverride.Value : Math.Max(1, config.NewsletterObservedDays);
        var cutoffUtc = sinceUtcOverride.HasValue
            ? sinceUtcOverride.Value.ToUniversalTime()
            : observedDaysOverride is > 0
                ? nowUtc.AddDays(-days)
                : (config.NewsletterLastSentUtc ?? nowUtc.AddDays(-days));

        var excludedLibraries = SplitCsv(config.NewsletterExcludedLibraries);
        var excludedPaths = SplitCsv(config.NewsletterExcludedPaths);
        var excludedGenres = SplitCsv(config.NewsletterExcludedGenres);
        var jfUrl = !string.IsNullOrWhiteSpace(config.NewsletterJellyfinUrl)
            ? config.NewsletterJellyfinUrl.TrimEnd('/')
            : config.PublicServerUrl?.TrimEnd('/');

        var folderMap = BuildCollectionFolderMap();
        var movies = CollectMovies(cutoffUtc, config, folderMap, excludedLibraries, excludedPaths, excludedGenres, jfUrl);
        var series = CollectSeries(cutoffUtc, config, folderMap, excludedLibraries, excludedPaths, excludedGenres, jfUrl);
        _logger.LogInformation("Newsletter collected {Movies} movies and {Series} series since {Cutoff:O} in {ElapsedMs}ms.",
            movies.Count, series.Count, cutoffUtc, sw.ElapsedMilliseconds);

        var html = NewsletterHtmlBuilder.BuildHtml(movies, series, cutoffUtc, nowUtc, jfUrl, config.NewsletterMaxDisplayedItems, config);
        var mJf = movies.Count(m => string.Equals(m.Source, "Jellyfin", StringComparison.OrdinalIgnoreCase));
        var mEm = movies.Count(m => string.Equals(m.Source, "Emby", StringComparison.OrdinalIgnoreCase));
        var sJf = series.Count(s => string.Equals(s.Source, "Jellyfin", StringComparison.OrdinalIgnoreCase));
        var sEm = series.Count(s => string.Equals(s.Source, "Emby", StringComparison.OrdinalIgnoreCase));
        var subject = NewsletterHtmlBuilder.BuildSubject(config, movies.Count, series.Count, mJf, mEm, sJf, sEm, cutoffUtc, nowUtc);
        return (cutoffUtc, nowUtc, movies, series, subject, html);
    }

    private List<NewsletterEntry> CollectMovies(
        DateTime cutoffUtc,
        PluginConfiguration config,
        IReadOnlyDictionary<Guid, string> folderMap,
        IReadOnlyList<string> excludedLibraries,
        IReadOnlyList<string> excludedPaths,
        IReadOnlyList<string> excludedGenres,
        string? jfUrl)
    {
        var items = _libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = new[] { BaseItemKind.Movie },
            Recursive = true,
            IsVirtualItem = false,
            MinDateCreated = cutoffUtc
        }).OfType<Movie>();

        var result = new List<NewsletterEntry>();
        foreach (var movie in items)
        {
            var added = movie.DateCreated.ToUniversalTime();
            var folderName = ResolveFolderName(movie, folderMap);
            if (added < cutoffUtc || IsExcluded(movie, folderName, config, excludedLibraries, excludedPaths, excludedGenres))
            {
                continue;
            }

            result.Add(new NewsletterEntry(
                movie.Id.ToString("N"),
                movie.Name ?? "Unbekannter Film",
                ResolveSourceLabel(movie, folderName),
                movie.ProductionYear,
                movie.CommunityRating,
                added,
                movie.Overview ?? string.Empty,
                BuildPosterUrl(jfUrl, movie.Id),
                BuildItemUrl(jfUrl, movie.Id),
                movie.CollectionName));
        }

        return result;
    }

    private List<NewsletterEntry> CollectSeries(
        DateTime cutoffUtc,
        PluginConfiguration config,
        IReadOnlyDictionary<Guid, string> folderMap,
        IReadOnlyList<string> excludedLibraries,
        IReadOnlyList<string> excludedPaths,
        IReadOnlyList<string> excludedGenres,
        string? jfUrl)
    {
        var recentSeries = _libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = new[] { BaseItemKind.Series },
            Recursive = true,
            IsVirtualItem = false,
            MinDateCreated = cutoffUtc
        }).OfType<Series>();

        var recentEpisodes = _libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = new[] { BaseItemKind.Episode },
            Recursive = true,
            IsVirtualItem = false,
            MinDateCreated = cutoffUtc
        }).OfType<Episode>();

        var seriesMap = new Dictionary<Guid, (Series Show, DateTime AddedUtc)>();
        foreach (var show in recentSeries)
        {
            seriesMap[show.Id] = (show, show.DateCreated.ToUniversalTime());
        }

        foreach (var ep in recentEpisodes)
        {
            if (ep.SeriesId == Guid.Empty)
            {
                continue;
            }

            var epAdded = ep.DateCreated.ToUniversalTime();
            if (seriesMap.TryGetValue(ep.SeriesId, out var existing))
            {
                if (epAdded > existing.AddedUtc)
                {
                    seriesMap[ep.SeriesId] = (existing.Show, epAdded);
                }
            }
            else if (_libraryManager.GetItemById(ep.SeriesId) is Series parentShow)
            {
                seriesMap[ep.SeriesId] = (parentShow, epAdded);
            }
        }

        var result = new List<NewsletterEntry>();
        foreach (var (show, added) in seriesMap.Values)
        {
            var folderName = ResolveFolderName(show, folderMap);
            if (added < cutoffUtc || IsExcluded(show, folderName, config, excludedLibraries, excludedPaths, excludedGenres))
            {
                continue;
            }

            result.Add(new NewsletterEntry(
                show.Id.ToString("N"),
                show.Name ?? "Unbekannte Serie",
                ResolveSourceLabel(show, folderName),
                show.ProductionYear,
                show.CommunityRating,
                added,
                show.Overview ?? string.Empty,
                BuildPosterUrl(jfUrl, show.Id),
                BuildItemUrl(jfUrl, show.Id)));
        }

        return result;
    }

    private Dictionary<Guid, string> BuildCollectionFolderMap()
    {
        var map = new Dictionary<Guid, string>();
        foreach (var vf in _libraryManager.GetVirtualFolders())
        {
            if (string.IsNullOrWhiteSpace(vf.Name))
            {
                continue;
            }

            if (Guid.TryParse(vf.ItemId, out var vfId))
            {
                map[vfId] = vf.Name;
                if (_libraryManager.GetItemById(vfId) is CollectionFolder cf)
                {
                    foreach (var pid in cf.PhysicalFolderIds)
                    {
                        map[pid] = vf.Name;
                    }
                }
            }
        }

        return map;
    }

    private string ResolveFolderName(BaseItem item, IReadOnlyDictionary<Guid, string> folderMap)
    {
        var top = item.GetTopParent();
        if (top != null && folderMap.TryGetValue(top.Id, out var topName))
        {
            return topName;
        }

        return folderMap.TryGetValue(item.ParentId, out var pName) ? pName : string.Empty;
    }

    private static string ResolveSourceLabel(BaseItem item, string folderName)
    {
        if (folderName.Contains("Emby", StringComparison.OrdinalIgnoreCase) ||
            (!string.IsNullOrWhiteSpace(item.Path) && item.Path.Contains("/emby", StringComparison.OrdinalIgnoreCase)))
        {
            return "Emby";
        }

        return "Jellyfin";
    }

    private bool IsExcluded(
        BaseItem item,
        string folderName,
        PluginConfiguration config,
        IReadOnlyList<string> excludedLibraries,
        IReadOnlyList<string> excludedPaths,
        IReadOnlyList<string> excludedGenres)
    {
        var path = item.Path ?? string.Empty;
        var title = item.Name ?? string.Empty;
        var excludedTitles = SplitCsv(config.NewsletterExcludedTitles);
        if (excludedTitles.Any(t => title.Contains(t, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }
        var miscLibrary = string.IsNullOrWhiteSpace(config.MiscLibraryName) ? "Z-Misc" : config.MiscLibraryName.Trim();
        var miscPath = string.IsNullOrWhiteSpace(config.MiscStoragePath) ? "/data/z-misc" : config.MiscStoragePath.Trim();
        var miscTag = string.IsNullOrWhiteSpace(config.MiscItemTag) ? "hidden-user" : config.MiscItemTag.Trim();
        if (string.Equals(folderName, miscLibrary, StringComparison.OrdinalIgnoreCase) ||
            (!string.IsNullOrWhiteSpace(path) && path.Contains(miscPath, StringComparison.OrdinalIgnoreCase)) ||
            (item.Tags ?? Array.Empty<string>()).Any(t => string.Equals(t, miscTag, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        if (config.NewsletterExcludeYouTube &&
            (path.Contains("youtube", StringComparison.OrdinalIgnoreCase) ||
             folderName.Contains("YouTube", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        if (excludedLibraries.Any(lib => folderName.Contains(lib, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        if (excludedPaths.Any(p =>
                path.Contains(p, StringComparison.OrdinalIgnoreCase) ||
                folderName.Contains(p, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        var genres = item.Genres ?? Array.Empty<string>();
        var tags = item.Tags ?? Array.Empty<string>();
        if (excludedGenres.Any(g =>
                genres.Any(ig => ig.Contains(g, StringComparison.OrdinalIgnoreCase)) ||
                tags.Any(it => it.Contains(g, StringComparison.OrdinalIgnoreCase))))
        {
            return true;
        }

        if (config.NewsletterExcludeAnime)
        {
            if (AnimeKaiNfoReader.IsAnimeKaiPath(path))
            {
                return true;
            }

            var isAnimation = genres.Any(g => string.Equals(g, "Animation", StringComparison.OrdinalIgnoreCase));
            if (isAnimation && string.Equals(item.OriginalLanguage, "ja", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private async Task SendEmailAsync(
        PluginConfiguration config,
        IReadOnlyList<string> recipients,
        string subject,
        string htmlBody,
        CancellationToken cancellationToken)
    {
        var mode = (config.NewsletterEmailTransport ?? "auto").Trim().ToLowerInvariant();
        var hasGraph = !string.IsNullOrWhiteSpace(config.NewsletterGraphTenantId) &&
                       !string.IsNullOrWhiteSpace(config.NewsletterGraphClientId) &&
                       !string.IsNullOrWhiteSpace(config.NewsletterGraphClientSecret) &&
                       !string.IsNullOrWhiteSpace(config.NewsletterGraphSenderUpn);

        if (mode == "graph")
        {
            await SendGraphAsync(config, recipients, subject, htmlBody, cancellationToken).ConfigureAwait(false);
            return;
        }

        try
        {
            await SendSmtpAsync(config, recipients, subject, htmlBody, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (mode == "auto" && hasGraph && ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "SMTP delivery failed; falling back to Microsoft Graph Mail.Send.");
            await SendGraphAsync(config, recipients, subject, htmlBody, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task SendGraphAsync(
        PluginConfiguration config,
        IReadOnlyList<string> recipients,
        string subject,
        string htmlBody,
        CancellationToken cancellationToken)
    {
        var client = _httpClientFactory.CreateClient();
        var tokenUrl = $"https://login.microsoftonline.com/{Uri.EscapeDataString(config.NewsletterGraphTenantId.Trim())}/oauth2/v2.0/token";
        using var tokenForm = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = config.NewsletterGraphClientId.Trim(),
            ["client_secret"] = config.NewsletterGraphClientSecret.Trim(),
            ["scope"] = "https://graph.microsoft.com/.default",
            ["grant_type"] = "client_credentials"
        });
        using var tokenResp = await client.PostAsync(tokenUrl, tokenForm, cancellationToken).ConfigureAwait(false);
        tokenResp.EnsureSuccessStatusCode();
        using var tokenDoc = JsonDocument.Parse(await tokenResp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
        var accessToken = tokenDoc.RootElement.GetProperty("access_token").GetString();

        var mailUrl = $"https://graph.microsoft.com/v1.0/users/{Uri.EscapeDataString(config.NewsletterGraphSenderUpn.Trim())}/sendMail";
        var payload = new
        {
            message = new
            {
                subject,
                body = new { contentType = "HTML", content = htmlBody },
                toRecipients = recipients.Select(r => new { emailAddress = new { address = r } }).ToArray()
            },
            saveToSentItems = false
        };
        using var mailReq = new HttpRequestMessage(HttpMethod.Post, mailUrl)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };
        mailReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        using var mailResp = await client.SendAsync(mailReq, cancellationToken).ConfigureAwait(false);
        mailResp.EnsureSuccessStatusCode();
    }

    private static async Task SendSmtpAsync(
        PluginConfiguration config,
        IReadOnlyList<string> recipients,
        string subject,
        string htmlBody,
        CancellationToken cancellationToken)
    {
        using var message = new MailMessage
        {
            From = new MailAddress(string.IsNullOrWhiteSpace(config.NewsletterSenderEmail) ? "hermes@fabiseitz.de" : config.NewsletterSenderEmail),
            Subject = subject,
            SubjectEncoding = Encoding.UTF8,
            Body = htmlBody,
            BodyEncoding = Encoding.UTF8,
            HeadersEncoding = Encoding.UTF8,
            IsBodyHtml = true
        };
        foreach (var r in recipients)
        {
            message.To.Add(r);
        }

        using var client = new SmtpClient(config.NewsletterSmtpHost, config.NewsletterSmtpPort > 0 ? config.NewsletterSmtpPort : 25)
        {
            EnableSsl = config.NewsletterSmtpUseSsl,
            DeliveryMethod = SmtpDeliveryMethod.Network,
            UseDefaultCredentials = false,
            Timeout = 15000
        };
        if (!string.IsNullOrWhiteSpace(config.NewsletterSmtpUser))
        {
            client.Credentials = new NetworkCredential(config.NewsletterSmtpUser, config.NewsletterSmtpPass);
        }

        using var smtpCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        smtpCts.CancelAfter(TimeSpan.FromSeconds(15));
        await client.SendMailAsync(message, smtpCts.Token).ConfigureAwait(false);
    }

    private static string? BuildItemUrl(string? jfUrl, Guid id) =>
        string.IsNullOrWhiteSpace(jfUrl) ? null : $"{jfUrl}/web/#/details?id={id:N}";

    private static string? BuildPosterUrl(string? jfUrl, Guid id) =>
        string.IsNullOrWhiteSpace(jfUrl) ? null : $"{jfUrl}/Items/{id:N}/Images/Primary?maxWidth=300&quality=90";

    private static List<string> SplitCsv(string? csv) =>
        (csv ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
}
