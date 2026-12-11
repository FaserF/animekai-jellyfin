using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.StreamHub.Services.Newsletter;

internal sealed record NewsletterEntry(
    string Id,
    string Title,
    string Source,
    int? ProductionYear,
    double? Rating,
    DateTime AddedUtc,
    string Overview,
    string? PosterUrl,
    string? MediaUrl,
    string? CollectionName = null,
    string? SubtitleDetail = null);

internal static class NewsletterHtmlBuilder
{
    private static readonly CultureInfo GermanCulture = CultureInfo.GetCultureInfo("de-DE");
    private static readonly Regex SequelSuffixRegex = new(@"\s*(?::\s*Part\s+\d+|Part\s+\d+|\s+\d{1,2}|\s+[IVX]{1,4})$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    internal static string BuildSubject(
        Configuration.PluginConfiguration config,
        int totalMovies,
        int totalSeries,
        int moviesJellyfin,
        int moviesEmby,
        int seriesJellyfin,
        int seriesEmby,
        DateTime periodStartUtc,
        DateTime periodEndUtc)
    {
        var title = string.IsNullOrWhiteSpace(config.NewsletterEmailTitle) ? "Media Highlights" : config.NewsletterEmailTitle;
        var subjTmpl = string.IsNullOrWhiteSpace(config.NewsletterEmailSubject) ? "{{Title}} · {{PeriodEnd}}" : config.NewsletterEmailSubject;
        var vars = BuildVarMap(title, string.Empty, periodStartUtc, periodEndUtc, totalMovies, totalSeries, moviesJellyfin, moviesEmby, seriesJellyfin, seriesEmby, config.NewsletterJellyfinUrl, config.NewsletterCtaLabel, config.NewsletterEmailFooterText, string.Empty, string.Empty, 0, 0);
        return ApplyVariables(subjTmpl, vars, htmlEncodeValues: false);
    }

    internal static string BuildHtml(
        IReadOnlyList<NewsletterEntry> movies,
        IReadOnlyList<NewsletterEntry> series,
        DateTime periodStartUtc,
        DateTime periodEndUtc,
        string? jellyfinUrl,
        int maxDisplayedItems,
        Configuration.PluginConfiguration? config = null)
    {
        var maxItems = maxDisplayedItems > 0 ? maxDisplayedItems : 12;
        var movieJellyfinCount = movies.Count(m => string.Equals(m.Source, "Jellyfin", StringComparison.OrdinalIgnoreCase));
        var movieEmbyCount = movies.Count(m => string.Equals(m.Source, "Emby", StringComparison.OrdinalIgnoreCase));
        var seriesJellyfinCount = series.Count(s => string.Equals(s.Source, "Jellyfin", StringComparison.OrdinalIgnoreCase));
        var seriesEmbyCount = series.Count(s => string.Equals(s.Source, "Emby", StringComparison.OrdinalIgnoreCase));

        var groupedMovies = GroupMovieFranchises(movies);
        var movieHighlights = SelectHighlights(groupedMovies, maxItems);
        var seriesHighlights = SelectHighlights(series, maxItems);

        var remainingMovies = Math.Max(0, groupedMovies.Count - movieHighlights.Count);
        var remainingSeries = Math.Max(0, series.Count - seriesHighlights.Count);

        var titleText = !string.IsNullOrWhiteSpace(config?.NewsletterEmailTitle) ? config!.NewsletterEmailTitle : "Media Highlights";
        var subtitleTmpl = !string.IsNullOrWhiteSpace(config?.NewsletterEmailSubtitle) ? config!.NewsletterEmailSubtitle : "New additions from {{PeriodStart}} to {{PeriodEnd}}";
        var ctaText = !string.IsNullOrWhiteSpace(config?.NewsletterCtaLabel) ? config!.NewsletterCtaLabel : "Discover now";
        var footerText = !string.IsNullOrWhiteSpace(config?.NewsletterEmailFooterText) ? config!.NewsletterEmailFooterText : "Automated Media Newsletter";

        var moviesSectionSb = new StringBuilder();
        if (movieHighlights.Count > 0)
        {
            AppendSection(moviesSectionSb, "Film-Highlights", movieHighlights, remainingMovies);
        }

        var seriesSectionSb = new StringBuilder();
        if (seriesHighlights.Count > 0)
        {
            AppendSection(seriesSectionSb, "Serien-Highlights", seriesHighlights, remainingSeries);
        }

        var vars = BuildVarMap(
            titleText,
            subtitleTmpl,
            periodStartUtc,
            periodEndUtc,
            movies.Count,
            series.Count,
            movieJellyfinCount,
            movieEmbyCount,
            seriesJellyfinCount,
            seriesEmbyCount,
            jellyfinUrl,
            ctaText,
            footerText,
            moviesSectionSb.ToString(),
            seriesSectionSb.ToString(),
            remainingMovies,
            remainingSeries);

        if (!string.IsNullOrWhiteSpace(config?.NewsletterCustomHtmlTemplate))
        {
            return ApplyVariables(config!.NewsletterCustomHtmlTemplate, vars, htmlEncodeValues: true, rawHtmlKeys: new[] { "MovieHighlightsHtml", "SeriesHighlightsHtml" });
        }

        var resolvedSubtitle = ApplyVariables(subtitleTmpl, vars, htmlEncodeValues: false);
        var resolvedFooter = ApplyVariables(footerText, vars, htmlEncodeValues: false);

        var sb = new StringBuilder();
        sb.Append("""
<!doctype html>
<html lang="de" dir="ltr">
<head>
<meta charset="UTF-8" />
<meta name="viewport" content="width=device-width, initial-scale=1.0" />
<title>Media Highlights</title>
</head>
<body style="margin:0;padding:0;background:#0b0f19;color:#e5e7eb;font-family:Arial,Helvetica,sans-serif;">
<table role="presentation" width="100%" cellspacing="0" cellpadding="0" style="background:#0b0f19;padding:24px 12px;">
<tr><td align="center">
<table role="presentation" width="100%" cellspacing="0" cellpadding="0" style="max-width:640px;background:#111827;border-radius:12px;border:1px solid #1f2937;overflow:hidden;">
""");

        sb.Append($"""
<tr><td style="padding:28px 24px 18px;text-align:center;background:linear-gradient(135deg,#0f172a,#1e293b);border-bottom:1px solid #1f2937;">
  <h1 style="margin:0 0 8px;font-size:24px;color:#38bdf8;">{WebUtility.HtmlEncode(titleText)}</h1>
  <p style="margin:0;font-size:14px;color:#9ca3af;">{WebUtility.HtmlEncode(resolvedSubtitle)}</p>
</td></tr>
""");

        sb.Append($"""
<tr><td style="padding:18px 24px;background:#0f172a;border-bottom:1px solid #1f2937;">
  <table role="presentation" width="100%" cellspacing="0" cellpadding="0">
    <tr>
      <td width="50%" style="padding:8px;vertical-align:top;">
        <div style="background:#1e293b;border-radius:8px;padding:12px;text-align:center;">
          <div style="font-size:22px;font-weight:bold;color:#38bdf8;">{movies.Count} neue Filme</div>
          <div style="font-size:12px;color:#9ca3af;margin-top:4px;">Jellyfin: {movieJellyfinCount} · Emby: {movieEmbyCount}</div>
        </div>
      </td>
      <td width="50%" style="padding:8px;vertical-align:top;">
        <div style="background:#1e293b;border-radius:8px;padding:12px;text-align:center;">
          <div style="font-size:22px;font-weight:bold;color:#34d399;">{series.Count} neue Serien</div>
          <div style="font-size:12px;color:#9ca3af;margin-top:4px;">Jellyfin: {seriesJellyfinCount} · Emby: {seriesEmbyCount}</div>
        </div>
      </td>
    </tr>
  </table>
</td></tr>
""");

        sb.Append(moviesSectionSb);
        sb.Append(seriesSectionSb);

        var safeUrl = !string.IsNullOrWhiteSpace(jellyfinUrl) ? WebUtility.HtmlEncode(jellyfinUrl.TrimEnd('/')) : "#";
        sb.Append($"""
<tr><td style="padding:20px 24px;text-align:center;border-top:1px solid #1f2937;background:#0f172a;">
  <a href="{safeUrl}" style="display:inline-block;padding:12px 24px;background:#0284c7;color:#ffffff;text-decoration:none;border-radius:8px;font-weight:bold;font-size:14px;">{WebUtility.HtmlEncode(ctaText)}</a>
  <p style="margin:12px 0 0;font-size:11px;color:#6b7280;">{WebUtility.HtmlEncode(resolvedFooter)}</p>
</td></tr>
</table>
</td></tr>
</table>
</body>
</html>
""");

        return sb.ToString();
    }

    private static Dictionary<string, string> BuildVarMap(
        string title,
        string subtitle,
        DateTime periodStartUtc,
        DateTime periodEndUtc,
        int totalMovies,
        int totalSeries,
        int moviesJellyfin,
        int moviesEmby,
        int seriesJellyfin,
        int seriesEmby,
        string? serverUrl,
        string ctaLabel,
        string footerText,
        string movieHighlightsHtml,
        string seriesHighlightsHtml,
        int remainingMovies,
        int remainingSeries)
    {
        var days = Math.Max(1, (int)Math.Round((periodEndUtc - periodStartUtc).TotalDays));
        return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Title"] = title,
            ["Subtitle"] = subtitle,
            ["PeriodStart"] = periodStartUtc.ToLocalTime().ToString("dd.MM.yyyy", GermanCulture),
            ["PeriodEnd"] = periodEndUtc.ToLocalTime().ToString("dd.MM.yyyy", GermanCulture),
            ["PeriodDays"] = days.ToString(CultureInfo.InvariantCulture),
            ["TotalMovies"] = totalMovies.ToString(CultureInfo.InvariantCulture),
            ["TotalSeries"] = totalSeries.ToString(CultureInfo.InvariantCulture),
            ["MoviesJellyfin"] = moviesJellyfin.ToString(CultureInfo.InvariantCulture),
            ["MoviesEmby"] = moviesEmby.ToString(CultureInfo.InvariantCulture),
            ["SeriesJellyfin"] = seriesJellyfin.ToString(CultureInfo.InvariantCulture),
            ["SeriesEmby"] = seriesEmby.ToString(CultureInfo.InvariantCulture),
            ["ServerUrl"] = string.IsNullOrWhiteSpace(serverUrl) ? "#" : serverUrl.TrimEnd('/'),
            ["CtaLabel"] = string.IsNullOrWhiteSpace(ctaLabel) ? "Discover now" : ctaLabel,
            ["FooterText"] = string.IsNullOrWhiteSpace(footerText) ? "Automated Media Newsletter" : footerText,
            ["MovieHighlightsHtml"] = movieHighlightsHtml,
            ["SeriesHighlightsHtml"] = seriesHighlightsHtml,
            ["RemainingMoviesCount"] = remainingMovies.ToString(CultureInfo.InvariantCulture),
            ["RemainingSeriesCount"] = remainingSeries.ToString(CultureInfo.InvariantCulture),
            ["DateFormat"] = "TT.MM.JJJJ"
        };
    }

    private static string ApplyVariables(
        string template,
        IReadOnlyDictionary<string, string> vars,
        bool htmlEncodeValues,
        IReadOnlyCollection<string>? rawHtmlKeys = null)
    {
        var result = template;
        foreach (var (key, val) in vars)
        {
            var encoded = htmlEncodeValues && (rawHtmlKeys == null || !rawHtmlKeys.Contains(key))
                ? WebUtility.HtmlEncode(val)
                : val;
            result = result.Replace($"{{{{{key}}}}}", encoded, StringComparison.OrdinalIgnoreCase);
        }

        return result;
    }

    internal static IReadOnlyList<NewsletterEntry> GroupMovieFranchises(IReadOnlyList<NewsletterEntry> movies)
    {
        if (movies.Count <= 12)
        {
            return movies;
        }

        var groups = new Dictionary<string, List<NewsletterEntry>>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in movies)
        {
            var key = !string.IsNullOrWhiteSpace(m.CollectionName)
                ? m.CollectionName.Trim()
                : SequelSuffixRegex.Replace(m.Title, string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(key))
            {
                key = m.Title;
            }

            if (!groups.TryGetValue(key, out var list))
            {
                list = new List<NewsletterEntry>();
                groups[key] = list;
            }

            list.Add(m);
        }

        var result = new List<NewsletterEntry>();
        foreach (var (key, list) in groups)
        {
            if (list.Count == 1)
            {
                result.Add(list[0]);
                continue;
            }

            var ordered = list.OrderBy(x => x.ProductionYear ?? int.MaxValue).ThenBy(x => x.Title).ToList();
            var years = ordered.Where(x => x.ProductionYear is > 1900).Select(x => x.ProductionYear!.Value).ToList();
            var yearRange = years.Count > 0
                ? (years.Min() == years.Max() ? years.Min().ToString(CultureInfo.InvariantCulture) : $"{years.Min()}–{years.Max()}")
                : null;
            var best = ordered.OrderByDescending(x => x.Rating ?? 0).ThenByDescending(x => x.ProductionYear ?? 0).First();
            var sources = ordered.Select(x => x.Source).Distinct(StringComparer.OrdinalIgnoreCase);
            var combinedSource = string.Join("/", sources);
            var summaryTitles = string.Join(", ", ordered.Take(4).Select(x => x.Title)) + (ordered.Count > 4 ? $" (+{ordered.Count - 4} weitere)" : string.Empty);
            result.Add(new NewsletterEntry(
                best.Id,
                $"{key}-Reihe ({ordered.Count} Filme)",
                combinedSource,
                years.Count > 0 ? years.Max() : best.ProductionYear,
                ordered.Max(x => x.Rating),
                ordered.Max(x => x.AddedUtc),
                $"Zusammenfassung ({yearRange ?? "div. Jahre"}): {summaryTitles}",
                best.PosterUrl,
                best.MediaUrl,
                key,
                yearRange));
        }

        return result;
    }

    internal static IReadOnlyList<NewsletterEntry> SelectHighlights(IReadOnlyList<NewsletterEntry> items, int maxItems)
    {
        if (items.Count <= maxItems)
        {
            return items
                .OrderByDescending(x => x.AddedUtc)
                .ThenByDescending(x => x.Rating ?? 0)
                .ToList();
        }

        return items
            .OrderByDescending(x => x.Rating ?? 0)
            .ThenByDescending(x => x.ProductionYear ?? 0)
            .ThenByDescending(x => x.AddedUtc)
            .Take(maxItems)
            .ToList();
    }

    private static void AppendSection(StringBuilder sb, string heading, IReadOnlyList<NewsletterEntry> items, int remainingCount)
    {
        sb.Append($"""
<tr><td style="padding:20px 24px 8px;">
  <h2 style="margin:0 0 12px;font-size:18px;color:#f9fafb;border-bottom:1px solid #1f2937;padding-bottom:8px;">{WebUtility.HtmlEncode(heading)}</h2>
""");
        foreach (var item in items)
        {
            var yearLabel = item.SubtitleDetail ?? (item.ProductionYear is > 1900 ? item.ProductionYear.Value.ToString(CultureInfo.InvariantCulture) : "k. A.");
            var addedDe = item.AddedUtc.ToLocalTime().ToString("dd.MM.yyyy", GermanCulture);
            var badgeBg = item.Source.Contains("Emby", StringComparison.OrdinalIgnoreCase) ? "#059669" : "#0284c7";
            var ratingHtml = item.Rating is > 0
                ? $"<span style=\"background:#374151;color:#fbbf24;padding:2px 6px;border-radius:4px;font-size:11px;margin-left:6px;\">★ {item.Rating.Value.ToString("0.0", GermanCulture)}</span>"
                : string.Empty;
            var overview = string.IsNullOrWhiteSpace(item.Overview)
                ? "Keine Beschreibung verfügbar."
                : (item.Overview.Length > 200 ? item.Overview[..197] + "..." : item.Overview);
            var link = !string.IsNullOrWhiteSpace(item.MediaUrl) ? WebUtility.HtmlEncode(item.MediaUrl) : "#";

            sb.Append($"""
  <table role="presentation" width="100%" cellspacing="0" cellpadding="0" style="background:#1f2937;border-radius:8px;margin-bottom:12px;">
    <tr>
      <td style="padding:12px 14px;">
        <div style="margin-bottom:6px;">
          <span style="background:{badgeBg};color:#ffffff;padding:2px 7px;border-radius:4px;font-size:11px;font-weight:bold;">{WebUtility.HtmlEncode(item.Source)}</span>
          <span style="background:#374151;color:#d1d5db;padding:2px 7px;border-radius:4px;font-size:11px;margin-left:6px;">{WebUtility.HtmlEncode(yearLabel)}</span>
          {ratingHtml}
        </div>
        <div style="font-size:16px;font-weight:bold;margin-bottom:4px;">
          <a href="{link}" style="color:#ffffff;text-decoration:none;">{WebUtility.HtmlEncode(item.Title)}</a>
        </div>
        <div style="font-size:12px;color:#9ca3af;margin-bottom:6px;">Hinzugefügt am {WebUtility.HtmlEncode(addedDe)}</div>
        <div style="font-size:13px;color:#d1d5db;line-height:1.4;">{WebUtility.HtmlEncode(overview)}</div>
      </td>
    </tr>
  </table>
""");
        }

        if (remainingCount > 0)
        {
            sb.Append($"<p style=\"margin:4px 0 12px;font-size:13px;color:#9ca3af;text-align:center;\">… sowie {remainingCount} weitere Neuheiten in Jellyfin / Emby.</p>");
        }

        sb.Append("</td></tr>");
    }
}
