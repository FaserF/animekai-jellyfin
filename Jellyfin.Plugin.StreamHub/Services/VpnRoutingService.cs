using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.StreamHub.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.StreamHub.Services;

/// <summary>
/// Universal VPN routing &amp; on-demand wake service (mirroring ShieldDNS PrivadoVPN/Gluetun integration).
/// Routes legally uncertain streaming/scraping providers through VPN while keeping safe metadata/local traffic direct.
/// </summary>
public class VpnRoutingService
{
    private static readonly HashSet<string> UncertainProviders = new(StringComparer.OrdinalIgnoreCase)
    {
        "consumet", "hianime", "gogoanime", "zoro", "animepahe", "animekai",
        "zoko", "animegg", "animeheaven", "vixsrc", "vidsrc", "monochrome",
        "movietv", "flixhq", "sflix", "himovies", "goku", "dramacool",
        "narutokai", "bleachkai", "rezero"
    };

    private static readonly HashSet<string> SafeMetadataHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "graphql.anilist.co", "api.jikan.moe", "api.aniskip.com", "api.ani.zip",
        "api.themoviedb.org", "lrclib.net", "musicbrainz.org", "api.listenbrainz.org",
        "api.deezer.com", "v3-cinemeta.strem.io", "consumet-proxy", "jellyseerr",
        "sonarr", "radarr", "127.0.0.1", "localhost"
    };

    private static readonly Dictionary<string, string> PrivadoEndpoints = new(StringComparer.OrdinalIgnoreCase)
    {
        ["CH"] = "zrh-001.vpn.privado.io",
        ["NL"] = "ams-001.vpn.privado.io",
        ["AL"] = "tia-005.vpn.privado.io",
        ["DE"] = "fra-001.vpn.privado.io",
        ["US"] = "nyc-001.vpn.privado.io",
        ["GB"] = "lon-001.vpn.privado.io"
    };

    private readonly HttpClient _httpClient;
    private readonly ILogger<VpnRoutingService> _logger;
    private readonly SemaphoreSlim _startLock = new(1, 1);

    public VpnRoutingService(HttpClient httpClient, ILogger<VpnRoutingService> logger)
    {
        _httpClient = httpClient;
        _logger = logger;
    }

    public static string GetRecommendedPrivadoEndpoint(string? countryCode) =>
        !string.IsNullOrWhiteSpace(countryCode) && PrivadoEndpoints.TryGetValue(countryCode.Trim(), out var host)
            ? host
            : PrivadoEndpoints["CH"];

    public static bool IsLegallyUncertain(PluginConfiguration config, string? providerId, string? targetUrl = null)
    {
        if (!config.EnableVpn || string.Equals(config.VpnMode, "Off", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (string.Equals(config.VpnRouteScope, "All", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(targetUrl) && Uri.TryCreate(targetUrl, UriKind.Absolute, out var uri))
        {
            if (SafeMetadataHosts.Contains(uri.Host))
            {
                return false;
            }
        }

        return !string.IsNullOrWhiteSpace(providerId) && UncertainProviders.Contains(providerId.Trim());
    }

    public static HttpMessageHandler CreateHandler(PluginConfiguration config, string? providerId = null, string? targetUrl = null)
    {
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
        };

        if (IsLegallyUncertain(config, providerId, targetUrl) &&
            !string.IsNullOrWhiteSpace(config.VpnProxyUrl) &&
            Uri.TryCreate(config.VpnProxyUrl.Trim(), UriKind.Absolute, out var proxyUri))
        {
            handler.Proxy = new WebProxy(proxyUri);
            handler.UseProxy = true;
        }

        return handler;
    }

    public async Task<bool> EnsureStartedAsync(PluginConfiguration config, CancellationToken cancellationToken = default)
    {
        if (!config.EnableVpn || string.Equals(config.VpnMode, "Off", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (await ProbeProxyAsync(config.VpnProxyUrl, cancellationToken).ConfigureAwait(false))
        {
            return true;
        }

        if (!string.Equals(config.VpnMode, "KomodoOnDemand", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        await _startLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (await ProbeProxyAsync(config.VpnProxyUrl, cancellationToken).ConfigureAwait(false))
            {
                return true;
            }

            if (string.IsNullOrWhiteSpace(config.VpnKomodoUrl) ||
                string.IsNullOrWhiteSpace(config.VpnKomodoApiKey) ||
                string.IsNullOrWhiteSpace(config.VpnKomodoApiSecret) ||
                string.IsNullOrWhiteSpace(config.VpnKomodoStackId))
            {
                _logger.LogWarning("KomodoOnDemand VPN mode enabled, but Komodo URL/credentials/StackId are incomplete.");
                return false;
            }

            var endpoint = $"{config.VpnKomodoUrl.TrimEnd('/')}/execute";
            var payload = JsonSerializer.Serialize(new { type = "StartStack", @params = new { stack = config.VpnKomodoStackId } });
            using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };
            req.Headers.Add("X-Api-Key", config.VpnKomodoApiKey);
            req.Headers.Add("X-Api-Secret", config.VpnKomodoApiSecret);

            using var resp = await _httpClient.SendAsync(req, cancellationToken).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                _logger.LogWarning("Komodo StartStack failed with HTTP {Status}", resp.StatusCode);
                return false;
            }

            for (var i = 0; i < 20; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (await ProbeProxyAsync(config.VpnProxyUrl, cancellationToken).ConfigureAwait(false))
                {
                    return true;
                }
                await Task.Delay(1500, cancellationToken).ConfigureAwait(false);
            }

            return false;
        }
        finally
        {
            _startLock.Release();
        }
    }

    public async Task<object> GetStatusAsync(PluginConfiguration config, CancellationToken cancellationToken = default)
    {
        var proxyReachable = await ProbeProxyAsync(config.VpnProxyUrl, cancellationToken).ConfigureAwait(false);
        string? consumetVpnJson = null;

        if (!string.IsNullOrWhiteSpace(config.ConsumetApiUrl))
        {
            try
            {
                var url = $"{config.ConsumetApiUrl.TrimEnd('/')}/vpn/status";
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                if (!string.IsNullOrWhiteSpace(config.ConsumetProxyApiKey))
                {
                    req.Headers.Add("X-Proxy-Api-Key", config.ConsumetProxyApiKey);
                }
                using var resp = await _httpClient.SendAsync(req, cancellationToken).ConfigureAwait(false);
                if (resp.IsSuccessStatusCode)
                {
                    consumetVpnJson = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug(ex, "Could not query consumet-proxy /vpn/status");
            }
        }

        return new
        {
            Enabled = config.EnableVpn,
            Mode = config.VpnMode,
            RouteScope = config.VpnRouteScope,
            ProxyUrl = config.VpnProxyUrl,
            ProxyReachable = proxyReachable,
            PreferredCountry = config.VpnPreferredCountry,
            RecommendedEndpoint = GetRecommendedPrivadoEndpoint(config.VpnPreferredCountry),
            ConsumetProxyStatus = consumetVpnJson != null ? JsonSerializer.Deserialize<JsonElement>(consumetVpnJson) : (JsonElement?)null
        };
    }

    private static async Task<bool> ProbeProxyAsync(string? proxyUrl, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(proxyUrl) || !Uri.TryCreate(proxyUrl.Trim(), UriKind.Absolute, out var uri))
        {
            return false;
        }

        try
        {
            using var tcp = new TcpClient();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromMilliseconds(1500));
            await tcp.ConnectAsync(uri.Host, uri.Port, cts.Token).ConfigureAwait(false);
            return tcp.Connected;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
