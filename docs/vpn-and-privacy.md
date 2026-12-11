# VPN & Privacy Routing (Features, Architecture & Risks)

`Jellyfin.Plugin.StreamHub` and `consumet-proxy` include universal VPN proxy routing compatible with any HTTP, HTTPS, or SOCKS5 proxy (such as **Gluetun**, WireGuard/OpenVPN proxy containers, or external VPN gateways).

---

## 1. Routing Modes & Scope

### Modes (`VpnMode` / `VPN_MODE`)

- **`Off` *(default)*:** All requests connect directly over HTTPS.
- **`Always`:** Routes matching traffic through `VpnProxyUrl` at all times.
- **`OnDemand`:** Activates proxy routing only when streaming/scraping requests occur.
- **`KomodoOnDemand`:** Automatically wakes an idle VPN Docker stack via Komodo Core API (`VpnKomodoUrl`, `VpnKomodoApiKey`, `VpnKomodoApiSecret`, `VpnKomodoStackId`) when a stream/scrape request arrives, and waits until the proxy is reachable.

### Route Scope (`VpnRouteScope` / `VPN_ROUTE_SCOPE`)

- **`UncertainOnly` *(default, recommended)*:** Routes third-party scraping and streaming hosts (`hianime`, `zoro`, `animepahe`, `flixhq`, `sflix`, `himovies`, `goku`, `dramacool`, `narutokai`, `bleachkai`) through the VPN tunnel while keeping official metadata APIs (`AniList`, `AniSkip`, `Jikan`, `TVMaze`, `Seerr`) direct for minimal latency.
- **`All`:** Routes all outbound HTTP requests from the plugin and `consumet-proxy` through the VPN proxy.

### Streaming-Optimized Tunneling

- Persistent `CONNECT` keep-alive agents (`consumet-proxy/vpnClient.js`) and `SocketsHttpHandler.Proxy` (`VpnRoutingService.cs`) minimize TLS handshake overhead when proxying short HLS `.ts` video segments.
- **Control Endpoints:**
  - Jellyfin: `GET /StreamHub/Vpn/Status`, `POST /StreamHub/Vpn/Start`
  - `consumet-proxy`: `GET /vpn/status`, `POST /vpn/start`

---

## 2. Privacy & Security Risks (Important)

> [!WARNING]
> **Direct HTTPS is NOT anonymity.** While AnimeKai strictly enforces a **Zero-Torrent / Zero-P2P policy** (no BitTorrent swarms, no DHT, no seeding, no public swarm IP exposure), direct HTTPS streaming still carries distinct privacy and operational risks that you must understand:

1. **Upstream IP Visibility:** Without a VPN proxy (`VpnMode = Off`), third-party streaming CDNs and scraper targets see your server's public IP address.
2. **ISP / DNS Metadata:** Even with HTTPS, unencrypted DNS queries and TLS SNI headers reveal the domains contacted to your ISP or local network operator. Enable `DOH_ENABLED=true` in `consumet-proxy` and route through a trusted VPN proxy (e.g., Gluetun with built-in kill-switch) if you require transport-level privacy.
3. **VPN Kill-Switch & Fail-Open Risk:** If your VPN container crashes or restarts while `VpnMode = Off` or misconfigured, traffic may fail or fall back depending on container networking. For strict isolation, attach `consumet-proxy` to a Gluetun container network (`network_mode: service:gluetun`) with firewall kill-switch enabled.
4. **On-Demand Wake Latency:** `KomodoOnDemand` adds a one-time cold-start delay (typically 5–15 seconds) on the first stream request while the VPN stack boots.
5. **Upstream Rate Limits & Blocks:** Shared VPN exit IPs are more frequently rate-limited (`HTTP 429`) or challenged by Cloudflare/upstream CDNs. Keep `VpnRouteScope = UncertainOnly` so AniList/AniSkip/Jikan are not affected by shared VPN IP blocks.
6. **Legal & Compliance Responsibility:** Streaming copyrighted material from unauthorized third-party sources may violate local laws or terms of service in your jurisdiction. You are solely responsible for ensuring your use of this plugin, any configured third-party providers, and any VPN services complies with applicable laws.

## Provider traffic policy

- External provider media and site requests made through SafeHttp are HTTPS-only (port 443) and restricted to allowed hosts.
- When EnableVpn is set and VpnProxyUrl is configured, these requests are routed through the VPN proxy. Metadata hosts (AniList, TMDB, MusicBrainz, etc.) stay direct.

