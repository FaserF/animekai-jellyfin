using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.StreamHub.Providers.Mediathek.Services.Library;

/// <summary>
/// Builds the .nfo documents and safe directory names for the virtual Mediathek library.
/// </summary>
internal static class VirtualLibraryNfoWriter
{
    /// <summary>
    /// Replaces characters that are invalid in file names.
    /// </summary>
    /// <param name="name">The raw name.</param>
    /// <returns>A file-system safe name.</returns>
    internal static string SanitizePath(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return string.Concat(name.Select(c => invalid.Contains(c) ? '_' : c)).Trim();
    }

    /// <summary>
    /// Builds a tvshow.nfo document.
    /// </summary>
    /// <param name="title">The show title.</param>
    /// <param name="plot">The plot.</param>
    /// <returns>The XML document.</returns>
    internal static string BuildSeriesNfo(string title, string? plot)
    {
        var sb = new StringBuilder();
        sb.AppendLine("<?xml version=\"1.0\" encoding=\"utf-8\" standalone=\"yes\"?>");
        sb.AppendLine("<tvshow>");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  <title>{WebUtility.HtmlEncode(title)}</title>");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  <originaltitle>{WebUtility.HtmlEncode(title)}</originaltitle>");
        if (!string.IsNullOrWhiteSpace(plot))
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"  <plot>{WebUtility.HtmlEncode(plot)}</plot>");
        }

        sb.AppendLine("</tvshow>");
        return sb.ToString();
    }

    /// <summary>
    /// Builds an episodedetails.nfo document.
    /// </summary>
    /// <param name="title">The episode title.</param>
    /// <param name="plot">The plot.</param>
    /// <param name="season">The season number.</param>
    /// <param name="episode">The episode number.</param>
    /// <param name="aired">The broadcast date.</param>
    /// <param name="webUrl">The Mediathek web URL.</param>
    /// <returns>The XML document.</returns>
    internal static string BuildEpisodeNfo(string title, string? plot, int season, int episode, DateTime aired, string webUrl)
    {
        var sb = new StringBuilder();
        sb.AppendLine("<?xml version=\"1.0\" encoding=\"utf-8\" standalone=\"yes\"?>");
        sb.AppendLine("<episodedetails>");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  <title>{WebUtility.HtmlEncode(title)}</title>");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  <season>{season}</season>");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  <episode>{episode}</episode>");
        if (aired.Year > 1900)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"  <aired>{aired:yyyy-MM-dd}</aired>");
        }

        if (!string.IsNullOrWhiteSpace(plot))
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"  <plot>{WebUtility.HtmlEncode(plot)}</plot>");
        }

        if (!string.IsNullOrWhiteSpace(webUrl))
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"  <uniqueid type=\"MediathekWebUrl\">{WebUtility.HtmlEncode(webUrl)}</uniqueid>");
        }

        sb.AppendLine("</episodedetails>");
        return sb.ToString();
    }

    /// <summary>
    /// Builds a movie.nfo document.
    /// </summary>
    /// <param name="title">The movie title.</param>
    /// <param name="plot">The plot.</param>
    /// <param name="year">The release year.</param>
    /// <param name="webUrl">The Mediathek web URL.</param>
    /// <returns>The XML document.</returns>
    internal static string BuildMovieNfo(string title, string? plot, int? year, string webUrl)
    {
        var sb = new StringBuilder();
        sb.AppendLine("<?xml version=\"1.0\" encoding=\"utf-8\" standalone=\"yes\"?>");
        sb.AppendLine("<movie>");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  <title>{WebUtility.HtmlEncode(title)}</title>");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  <originaltitle>{WebUtility.HtmlEncode(title)}</originaltitle>");
        if (year.HasValue && year.Value >= 1900 && year.Value <= DateTime.UtcNow.Year + 1)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"  <year>{year.Value}</year>");
        }

        if (!string.IsNullOrWhiteSpace(plot))
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"  <plot>{WebUtility.HtmlEncode(plot)}</plot>");
        }

        if (!string.IsNullOrWhiteSpace(webUrl))
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"  <uniqueid type=\"MediathekWebUrl\">{WebUtility.HtmlEncode(webUrl)}</uniqueid>");
        }

        sb.AppendLine("</movie>");
        return sb.ToString();
    }

    /// <summary>
    /// Normalizes punctuation and special Unicode characters in titles to prevent scraper search failures.
    /// </summary>
    /// <param name="title">The raw title string.</param>
    /// <returns>A cleaned title string.</returns>
    internal static string CleanTitlePunctuation(string title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return string.Empty;
        }

        // Replace unicode middle dot, en-dash, em-dash, bullet with standard hyphen
        var normalized = title.Replace('‧', '-')
            .Replace('–', '-')
            .Replace('—', '-')
            .Replace('•', '-');

        // Normalize spacing around hyphens that had spaces (do not alter compound words like Déjà-vu)
        normalized = Regex.Replace(normalized, @"\s+-\s*", " - ");
        normalized = Regex.Replace(normalized, @"\s*-\s+", " - ");
        normalized = Regex.Replace(normalized, @"\s+", " ");

        return normalized.Trim(' ', '-', '.', ':', '…');
    }

    /// <summary>
    /// Parses a raw movie title to strip broadcaster artifacts and extract the actual release year.
    /// </summary>
    /// <param name="rawTitle">The raw movie title.</param>
    /// <param name="broadcastDate">The broadcast date.</param>
    /// <returns>A tuple containing the cleaned movie title and an optional release year.</returns>
    internal static (string Title, int? Year) ParseMovieTitleAndYear(string rawTitle, DateTimeOffset broadcastDate)
    {
        if (string.IsNullOrWhiteSpace(rawTitle))
        {
            return (string.Empty, null);
        }

        var cleaned = rawTitle;

        // 1. Strip language/accessibility markers in parentheses or brackets:
        cleaned = Regex.Replace(cleaned, @"\s*[\(\[](?:klare Sprache|Englisch|Französisch|Originalversion[^)\]]*|OmU|OmeU|OV|DF)[\)\]]", string.Empty, RegexOptions.IgnoreCase);

        // 2. Strip pipe categories often added by ARD/ZDF/Arte (e.g. "Zero | Thriller"):
        cleaned = Regex.Replace(cleaned, @"\s*\|\s*(?:Thriller|Krimi|Drama|Komödie|Film|Spielfilm|Dokumentation|Kino|Action|Sci-Fi|Fantasy).*$", string.Empty, RegexOptions.IgnoreCase);

        // 3. Extract release year and country from broadcaster patterns:
        // "- Spielfilm, Deutschland 2020", "- Spielfilm, USA 1979_2019", "- Fernsehfilm Deutschland 2018", "- Film, F 2021"
        int? year = null;
        var broadMatch = Regex.Match(cleaned, @"\s*-\s*(?:Spielfilm|Fernsehfilm|Kurzfilm|Kino|Film|Drama|Komödie|Thriller|Krimi).*?([12][90]\d{2})", RegexOptions.IgnoreCase);
        if (broadMatch.Success && int.TryParse(broadMatch.Groups[1].Value, out var yearVal))
        {
            year = yearVal;
            cleaned = Regex.Replace(cleaned, @"\s*-\s*(?:Spielfilm|Fernsehfilm|Kurzfilm|Kino|Film|Drama|Komödie|Thriller|Krimi).*$", string.Empty, RegexOptions.IgnoreCase);
        }
        else
        {
            cleaned = Regex.Replace(cleaned, @"\s*-\s*(?:Spielfilm|Fernsehfilm|Kurzfilm|Kino).*$", string.Empty, RegexOptions.IgnoreCase);
        }

        // 4. Extract standalone (YYYY) or [YYYY]
        if (!year.HasValue)
        {
            var yearMatch = Regex.Match(cleaned, @"[\(\[]([12][90]\d{2})[\)\]]");
            if (yearMatch.Success && int.TryParse(yearMatch.Groups[1].Value, out var y))
            {
                year = y;
                cleaned = Regex.Replace(cleaned, @"\s*[\(\[]" + y + @"[\)\]]", string.Empty);
            }
        }

        if (year.HasValue && (year.Value < 1900 || year.Value > DateTime.UtcNow.Year + 1))
        {
            year = null;
        }

        cleaned = CleanTitlePunctuation(cleaned);
        return (cleaned, year);
    }
}
