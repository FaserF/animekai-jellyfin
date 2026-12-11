using System;

namespace Jellyfin.Plugin.StreamHub.Configuration;

public partial class PluginConfiguration
{
    /// <summary>
    /// Gets or sets a value indicating whether the built-in Jellyfin Newsletter scheduled task is enabled.
    /// </summary>
    public bool EnableNewsletter { get; set; }

    /// <summary>
    /// Gets or sets the SMTP server host for sending newsletter emails.
    /// </summary>
    public string NewsletterSmtpHost { get; set; } = "mail-relay";

    /// <summary>
    /// Gets or sets the SMTP server port.
    /// </summary>
    public int NewsletterSmtpPort { get; set; } = 1025;

    /// <summary>
    /// Gets or sets a value indicating whether SMTP uses SSL/STARTTLS.
    /// </summary>
    public bool NewsletterSmtpUseSsl { get; set; }

    /// <summary>
    /// Gets or sets the optional SMTP username.
    /// </summary>
    public string NewsletterSmtpUser { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the optional SMTP password.
    /// </summary>
    public string NewsletterSmtpPass { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the sender address for newsletter emails.
    /// </summary>
    public string NewsletterSenderEmail { get; set; } = "Jellyfin <hermes@fabiseitz.de>";

    /// <summary>
    /// Gets or sets comma-separated recipient email addresses.
    /// </summary>
    public string NewsletterRecipients { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the public Jellyfin base URL used for item links and poster images.
    /// </summary>
    public string NewsletterJellyfinUrl { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the lookback window in days when no previous newsletter timestamp is recorded.
    /// </summary>
    public int NewsletterObservedDays { get; set; } = 7;

    /// <summary>
    /// Gets or sets the maximum number of highlight cards per section (movies/series).
    /// </summary>
    public int NewsletterMaxDisplayedItems { get; set; } = 12;

    /// <summary>
    /// Gets or sets comma-separated library names excluded from the newsletter (e.g. YouTube, TV-Mediathek, Bücher und Mangas).
    /// </summary>
    public string NewsletterExcludedLibraries { get; set; } = "YouTube,TV-Mediathek,Mediathek,Bücher und Mangas";

    /// <summary>
    /// Gets or sets comma-separated path or library substrings excluded from the newsletter.
    /// </summary>
    public string NewsletterExcludedPaths { get; set; } = "youtube,youtube-music,mediathek,tv-mediathek,animekai,rezero,one pace,naruto kai,bleach kai,bücher,books";

    /// <summary>
    /// Gets or sets the email transport mode: auto (SMTP then Graph fallback), smtp, or graph.
    /// </summary>
    public string NewsletterEmailTransport { get; set; } = "auto";

    /// <summary>
    /// Gets or sets the Microsoft Entra ID (Azure AD) Tenant ID for Microsoft Graph Mail.Send.
    /// </summary>
    public string NewsletterGraphTenantId { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the Microsoft Entra App Client ID for Microsoft Graph Mail.Send.
    /// </summary>
    public string NewsletterGraphClientId { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the Microsoft Entra App Client Secret for Microsoft Graph Mail.Send.
    /// </summary>
    public string NewsletterGraphClientSecret { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the sender mailbox UPN for Microsoft Graph (/users/{upn}/sendMail).
    /// </summary>
    public string NewsletterGraphSenderUpn { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets comma-separated title substrings to exclude from the newsletter.
    /// </summary>
    public string NewsletterExcludedTitles { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the highlight sorting mode ("rating_newest", "newest", "rating", "title").
    /// </summary>
    public string NewsletterHighlightSortMode { get; set; } = "rating_newest";

    /// <summary>
    /// Gets or sets comma-separated genres or tags excluded from the newsletter.
    /// </summary>
    public string NewsletterExcludedGenres { get; set; } = "Anime";

    /// <summary>
    /// Gets or sets a value indicating whether anime content is automatically excluded from the newsletter.
    /// </summary>
    public bool NewsletterExcludeAnime { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether YouTube content is automatically excluded from the newsletter.
    /// </summary>
    public bool NewsletterExcludeYouTube { get; set; } = true;

    /// <summary>
    /// Gets or sets the UTC timestamp of the last successfully sent newsletter.
    /// </summary>
    public DateTime? NewsletterLastSentUtc { get; set; }

    /// <summary>
    /// Gets or sets the configurable email subject template (supports {{Title}}, {{PeriodStart}}, {{PeriodEnd}}, {{TotalMovies}}, {{TotalSeries}}).
    /// </summary>
    public string NewsletterEmailSubject { get; set; } = "{{Title}} ({{TotalMovies}} Filme, {{TotalSeries}} Serien) | {{PeriodEnd}}";

    /// <summary>
    /// Gets or sets the configurable email heading title.
    /// </summary>
    public string NewsletterEmailTitle { get; set; } = "Media Highlights";

    /// <summary>
    /// Gets or sets the configurable email subtitle template.
    /// </summary>
    public string NewsletterEmailSubtitle { get; set; } = "New additions from {{PeriodStart}} to {{PeriodEnd}}";

    /// <summary>
    /// Gets or sets the configurable call-to-action button label.
    /// </summary>
    public string NewsletterCtaLabel { get; set; } = "Discover now";

    /// <summary>
    /// Gets or sets the configurable footer text template.
    /// </summary>
    public string NewsletterEmailFooterText { get; set; } = "Automated Media Newsletter";

    /// <summary>
    /// Gets or sets the newsletter language ("en" default, or "de").
    /// </summary>
    public string NewsletterLanguage { get; set; } = "en";

    /// <summary>
    /// Gets or sets the optional public Seerr / Jellyseerr URL shown in the newsletter footer.
    /// </summary>
    public string NewsletterSeerrUrl { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets an optional full custom HTML template overriding the built-in modern layout.
    /// </summary>
    public string NewsletterCustomHtmlTemplate { get; set; } = string.Empty;
}
