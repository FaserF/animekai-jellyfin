# Built-in Jellyfin Newsletter

StreamHub includes a native weekly highlights newsletter (`Send Jellyfin Newsletter` scheduled task, `StreamHubNewsletter`), eliminating the need for an external newsletter container.

## Features
- **Summary Header**: Displays total new movies and series split by **Jellyfin** vs **Emby** source libraries.
- **Per-Item Badges**: Every card shows `[Jellyfin]` or `[Emby]`, release year, rating, and German `dd.MM.yyyy` dates.
- **Smart Highlight Selection & Franchise Grouping**: When more than `NewsletterMaxDisplayedItems` items are added, multi-part movie collections are grouped into single franchise cards and only the top-rated / newest highlights are shown.
- **Library, Genre & Path Exclusions**: Automatically skips YouTube, Mediathek, Books, and Anime (by library name, path, `Anime` genre, or `Animation` + `ja` original language).

## Email Transport (`SMTP` & `Microsoft Graph`)
Set `NewsletterEmailTransport` to `auto` (default: SMTP first, Graph fallback), `smtp`, or `graph`.

### SMTP
Configure `NewsletterSmtpHost` (e.g. `mail-relay`), `NewsletterSmtpPort` (`1025` / `587`), `NewsletterSmtpUseSsl`, and optional credentials.

### Microsoft Graph (App-Only OAuth2)
To use Microsoft Graph (`POST /v1.0/users/{upn}/sendMail`), register an App in **Microsoft Entra ID** with:
- **API Permission**: Microsoft Graph → **Application permissions** → **`Mail.Send`** (Admin Consent granted).
- *(Optional security hardening)*: Restrict the app to the sender mailbox via Exchange Online `New-ApplicationAccessPolicy` / RBAC for Applications.
- Configure `NewsletterGraphTenantId`, `NewsletterGraphClientId`, `NewsletterGraphClientSecret`, and `NewsletterGraphSenderUpn`.

## Test Endpoint
Trigger a one-time test email without advancing `NewsletterLastSentUtc`:
```http
POST /StreamHub/Newsletter/Test?recipient=user@example.com&days=14
```
