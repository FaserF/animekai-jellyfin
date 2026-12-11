using System.Net;
using System.Net.Sockets;
using System.Text;
using Jellyfin.Plugin.StreamHub.Configuration;

namespace Jellyfin.Plugin.StreamHub.Features.Streaming;

/// <summary>
/// SSRF-safe HTTP client that validates DNS resolution, IP addresses, redirects, and response sizes.
/// </summary>
public sealed class SafeHttp : IDisposable
{
    public const string UserAgent = "Mozilla/5.0 StreamHub/1.2";
    private readonly HttpClient client;
    private readonly object proxyLock = new();
    private HttpClient? proxyClient;
    private string? activeProxyUrl;

    private static readonly HashSet<string> DirectMetadataHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "graphql.anilist.co",
        "api.themoviedb.org",
        "api.jikan.moe",
        "api.aniskip.com",
        "api.ani.zip",
        "lrclib.net",
        "musicbrainz.org",
        "api.listenbrainz.org",
        "ws.audioscrobbler.com",
        "api.deezer.com",
        "e-cdns-images.dzcdn.net",
        "cdn-images.dzcdn.net",
        "api.spotify.com",
        "127.0.0.1",
        "localhost"
    };

    private sealed record Interfaces(DateTime At, IPAddress[] Addresses);
    private static Interfaces own = new(DateTime.MinValue, []);

    public SafeHttp()
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            AutomaticDecompression = DecompressionMethods.All,
            ConnectTimeout = TimeSpan.FromSeconds(15),
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            ConnectCallback = async (context, ct) =>
            {
                var addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, ct);
                if (addresses.Length == 0 || addresses.Any(a => !IsPublicAddress(a)))
                {
                    throw new HttpRequestException("Source resolved to a non-public address.");
                }

                var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
                try
                {
                    await socket.ConnectAsync(addresses, context.DnsEndPoint.Port, ct);
                    return new NetworkStream(socket, true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            }
        };

        client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
    }

    public static bool IsPublicAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (IPAddress.IsLoopback(address))
        {
            return false;
        }

        var b = address.GetAddressBytes();
        if (b.Length == 16 && b[0] == 0 && b[1] == 0x64 && b[2] == 0xff && b[3] == 0x9b && b[4..12].All(x => x == 0))
        {
            return IsPublicAddress(new IPAddress(b[12..]));
        }

        if (b.Length == 16 && b[0] == 0x20 && b[1] == 0x02)
        {
            return IsPublicAddress(new IPAddress(b[2..6]));
        }

        if (b.Length == 16 && b[0] == 0x20 && b[1] == 0x01 && ((b[2] == 0 && b[3] == 0) || (b[2] == 0x0d && b[3] == 0xb8)))
        {
            return false;
        }

        if (b.Length == 16)
        {
            return (b[0] & 0xe0) == 0x20 && !OwnNetwork(address);
        }

        return b[0] != 0 && b[0] != 10 && b[0] != 127 && b[0] < 224
            && !(b[0] == 169 && b[1] == 254)
            && !(b[0] == 172 && b[1] is >= 16 and <= 31)
            && !(b[0] == 192 && b[1] == 168)
            && !(b[0] == 100 && b[1] is >= 64 and <= 127)
            && !(b[0] == 198 && b[1] is 18 or 19)
            && !(b[0] == 192 && b[1] == 0 && b[2] is 0 or 2)
            && !(b[0] == 198 && b[1] == 51 && b[2] == 100)
            && !(b[0] == 203 && b[1] == 0 && b[2] == 113)
            && !(b[0] == 192 && b[1] == 88 && b[2] == 99)
            && !OwnNetwork(address);
    }

    private static bool OwnNetwork(IPAddress address)
    {
        var known = Volatile.Read(ref own);
        if (DateTime.UtcNow - known.At > TimeSpan.FromMinutes(5))
        {
            try
            {
                known = new(DateTime.UtcNow, System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
                    .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                    .Select(u => u.Address)
                    .Select(a => a.IsIPv4MappedToIPv6 ? a.MapToIPv4() : a)
                    .ToArray());
            }
            catch (System.Net.NetworkInformation.NetworkInformationException)
            {
                known = new(DateTime.UtcNow, []);
            }

            Volatile.Write(ref own, known);
        }

        var bytes = address.GetAddressBytes();
        return known.Addresses.Any(local => local.Equals(address)
            || (bytes.Length == 16
                && local.AddressFamily == AddressFamily.InterNetworkV6
                && local.GetAddressBytes().AsSpan(0, 8).SequenceEqual(bytes.AsSpan(0, 8))));
    }

    public static bool IsKnownSite(string host) => host is "www.animegg.org" or "animegg.org" or "graphql.anilist.co" or "animeheaven.me"
        or "zokoanime.video" or "api.themoviedb.org" or "flixhqz.net" or "flixhq.ws" or MusicLyrics.Host
        or MusicRadio.MusicBrainzHost or MusicRadio.ListenBrainzHost or MusicRadio.LastFmHost or Deezer.Host or Deezer.ImageHost
        || host == MusicCatalog.ApiHost;

    private static string Host(Uri uri)
    {
        try
        {
            return uri.IdnHost;
        }
        catch (UriFormatException)
        {
            throw new ProviderException("Source returned an unsupported destination.");
        }
    }

    public static void Validate(Uri uri, bool media)
    {
        var host = Host(uri).ToLowerInvariant();
        var site = IsKnownSite(host);
        var heaven = media && AnimeHeavenSource.IsMediaHost(host);
        var cdn = media && (host == "vidcache.net" || host.EndsWith(".vidcache.net", StringComparison.Ordinal));
        if (uri.Scheme != "https"
            || uri.UserInfo.Length > 0
            || (!site && !cdn && !heaven)
            || (!cdn && uri.Port != 443)
            || (cdn && uri.Port is not (443 or 8161 or 8162 or 8163 or 8164 or 8165 or 8166)))
        {
            throw new ProviderException("Source returned an unsupported destination.");
        }
    }

    public static bool Allowed(Uri uri, bool media)
    {
        try
        {
            Validate(uri, media);
            return true;
        }
        catch (ProviderException)
        {
            return false;
        }
    }

    public static void ValidateOpen(Uri uri)
    {
        if (uri.Scheme is not ("https" or "http")
            || uri.UserInfo.Length > 0
            || uri.HostNameType is UriHostNameType.Unknown
            || !(uri.IsDefaultPort || uri.Port >= 1024))
        {
            throw new ProviderException("Source returned an unsupported destination.");
        }

        if (IPAddress.TryParse(Host(uri).Trim('[', ']'), out var literal) && !IsPublicAddress(literal))
        {
            throw new ProviderException("Source returned an unsupported destination.");
        }
    }

    internal static bool ShouldUseVpnProxy(PluginConfiguration? config, Uri uri)
    {
        if (config is not { EnableVpn: true } ||
            string.Equals(config.VpnMode, "Off", StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(config.VpnProxyUrl) ||
            !Uri.TryCreate(config.VpnProxyUrl.Trim(), UriKind.Absolute, out _))
        {
            return false;
        }

        if (string.Equals(config.VpnRouteScope, "All", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var host = Host(uri);
        return !DirectMetadataHosts.Contains(host);
    }

    private HttpClient SelectClient(Uri uri)
    {
        var config = Plugin.Instance?.Configuration;
        if (!ShouldUseVpnProxy(config, uri) || config is null)
        {
            return client;
        }

        var rawProxy = config.VpnProxyUrl.Trim();
        lock (proxyLock)
        {
            if (proxyClient is not null && string.Equals(activeProxyUrl, rawProxy, StringComparison.Ordinal))
            {
                return proxyClient;
            }

            proxyClient?.Dispose();
            var handler = new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                UseProxy = true,
                Proxy = new WebProxy(new Uri(rawProxy, UriKind.Absolute)),
                AutomaticDecompression = DecompressionMethods.All,
                ConnectTimeout = TimeSpan.FromSeconds(15),
                PooledConnectionLifetime = TimeSpan.FromMinutes(2)
            };
            var created = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
            created.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
            proxyClient = created;
            activeProxyUrl = rawProxy;
            return created;
        }
    }

    public async Task<HttpResponseMessage> OpenAsync(
        Uri uri,
        bool media,
        CancellationToken ct,
        string? range = null,
        string? json = null,
        bool head = false,
        IReadOnlyDictionary<string, string>? headers = null,
        bool open = false,
        IReadOnlyDictionary<string, string>? form = null)
    {
        var originalHost = uri.IdnHost;
        var secure = uri.Scheme == Uri.UriSchemeHttps;
        for (var redirect = 0; redirect < 6; redirect++)
        {
            if (open)
            {
                ValidateOpen(uri);
            }
            else
            {
                Validate(uri, media);
            }

            using var request = new HttpRequestMessage(
                head ? HttpMethod.Head : json is null && form is null ? HttpMethod.Get : HttpMethod.Post,
                uri);

            if (json is not null)
            {
                request.Content = new StringContent(json, Encoding.UTF8, "application/json");
            }
            else if (form is not null)
            {
                request.Content = new FormUrlEncodedContent(form);
            }

            if (headers is not null)
            {
                foreach (var pair in headers)
                {
                    if (pair.Key is not ("Referer" or "Origin" or "Cookie" or "Authorization" or "x-embed-parent")
                        || (pair.Key == "Authorization" && originalHost is not ("api.themoviedb.org" or PlaylistImport.SpotifyPlayerApi)))
                    {
                        throw new ProviderException("Unsupported source header.");
                    }

                    if (pair.Key is not ("Cookie" or "Authorization") || (uri.IdnHost == originalHost && (!secure || uri.Scheme == Uri.UriSchemeHttps)))
                    {
                        request.Headers.TryAddWithoutValidation(pair.Key, pair.Value);
                    }
                }
            }

            if (uri.IdnHost is MusicRadio.MusicBrainzHost or MusicRadio.ListenBrainzHost)
            {
                request.Headers.TryAddWithoutValidation("User-Agent", MusicRadio.ContactAgent);
            }

            if (range is not null)
            {
                request.Headers.Range = System.Net.Http.Headers.RangeHeaderValue.Parse(range);
            }

            var response = await SelectClient(uri).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is { } location)
            {
                var next = new Uri(uri, location);
                if ((json is not null || form is not null) && ((int)response.StatusCode is not (307 or 308) || next.IdnHost != uri.IdnHost))
                {
                    (json, form) = (null, null);
                }

                uri = next;
                response.Dispose();
                continue;
            }

            return response;
        }

        throw new ProviderException("Too many source redirects.");
    }

    public async Task<string> TextAsync(
        Uri uri,
        CancellationToken ct,
        string? json = null,
        IReadOnlyDictionary<string, string>? headers = null,
        bool open = false,
        IReadOnlyDictionary<string, string>? form = null,
        TimeSpan? limit = null) =>
        (await PageAsync(uri, ct, json, headers, open, form, limit)).Text;

    public async Task<(Uri Final, string Text)> PageAsync(
        Uri uri,
        CancellationToken ct,
        string? json = null,
        IReadOnlyDictionary<string, string>? headers = null,
        bool open = false,
        IReadOnlyDictionary<string, string>? form = null,
        TimeSpan? limit = null)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(limit ?? TimeSpan.FromSeconds(30));
        using var response = await OpenAsync(uri, false, timeout.Token, json: json, headers: headers, open: open, form: form);
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            throw new RateLimitedException($"{uri.IdnHost} is rate limiting requests. Please try again in a minute.", RetryAfter(response));
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new SourceStatusException((int)response.StatusCode);
        }

        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
        using var output = new MemoryStream();
        var buffer = new byte[16384];
        int count;
        while ((count = await stream.ReadAsync(buffer, timeout.Token)) > 0)
        {
            if (output.Length + count > 4 * 1024 * 1024)
            {
                throw new ProviderException("Source response is too large.");
            }

            output.Write(buffer, 0, count);
        }

        return (response.RequestMessage?.RequestUri ?? uri, Encoding.UTF8.GetString(output.ToArray()));
    }

    public static async Task<HttpResponseMessage> PatientAsync(
        Func<Task<HttpResponseMessage>> open,
        CancellationToken ct,
        int attempts = 3,
        bool outages = false)
    {
        for (var attempt = 1; ; attempt++)
        {
            HttpResponseMessage response;
            try
            {
                response = await open();
            }
            catch (Exception ex) when (outages && attempt < attempts && ex is HttpRequestException)
            {
                await Task.Delay(TimeSpan.FromSeconds(attempt), ct);
                continue;
            }

            var again = response.StatusCode == HttpStatusCode.TooManyRequests || (outages && (int)response.StatusCode >= 500);
            if (!again || attempt >= attempts)
            {
                return response;
            }

            var wait = RetryAfter(response) is { } after && after > TimeSpan.Zero && after <= TimeSpan.FromSeconds(5)
                ? after
                : TimeSpan.FromSeconds(attempt);
            response.Dispose();
            await Task.Delay(wait, ct);
        }
    }

    public async Task<HttpResponseMessage> MediaAsync(Uri uri, TimeSpan limit, CancellationToken ct, string? range = null, bool head = false)
    {
        using var headers = CancellationTokenSource.CreateLinkedTokenSource(ct);
        headers.CancelAfter(limit);
        return await OpenAsync(uri, true, headers.Token, range, head: head);
    }

    public static TimeSpan? RetryAfter(HttpResponseMessage response) => response.Headers.RetryAfter switch
    {
        { Delta: { } delta } => delta,
        { Date: { } date } => date - DateTimeOffset.UtcNow,
        _ => null
    };

    public void Dispose()
    {
        client.Dispose();
        lock (proxyLock)
        {
            proxyClient?.Dispose();
            proxyClient = null;
        }
    }
}
