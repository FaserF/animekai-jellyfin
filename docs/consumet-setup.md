# Consumet Proxy Setup Guide (`consumet-proxy`)

`consumet-proxy` is the bundled Node.js HLS/metadata gateway located in [`consumet-proxy/`](../consumet-proxy/). It handles upstream scraping (`@consumet/extensions`), HLS manifest rewriting, subtitle proxying, DNS-over-HTTPS (DoH) sinkhole bypass, and optional VPN tunneling.

---

## 1. Docker Compose Deployment

Add `consumet-proxy` to the same Docker network as Jellyfin:

```yaml
services:
  consumet-proxy:
    build: ./consumet-proxy
    container_name: consumet-proxy
    restart: unless-stopped
    environment:
      - PORT=3000
      - PROXY_API_KEY=your-shared-secret-key
      - STREAM_SIGNING_SECRET=your-hmac-signing-secret
      - DOH_ENABLED=true
      # Optional VPN routing (e.g. Gluetun)
      - VPN_MODE=off
      - VPN_PROXY_URL=http://gluetun:8888
      - VPN_ROUTE_SCOPE=uncertain_only
    ports:
      - "127.0.0.1:3005:3000"
    healthcheck:
      test: ["CMD", "wget", "-qO-", "http://127.0.0.1:3000/health"]
      interval: 30s
      timeout: 5s
      retries: 3
```

Then configure **Jellyfin Dashboard → Plugins → Anime Kai & Fan-Edits**:

1. Enable **Consumet HLS Gateway** (`EnableConsumet = true`).
2. Set **Consumet API URL** to `http://consumet-proxy:3000` (Docker internal) or `http://127.0.0.1:3005` (host network).
3. Set `ConsumetProxyApiKey` to match `PROXY_API_KEY` and `StreamSigningSecret` to match `STREAM_SIGNING_SECRET`.

---

## 2. Environment Variables

| Variable | Default | Description |
|---|---|---|
| `PORT` | `3000` | HTTP listen port inside the container. |
| `PROXY_API_KEY` | `""` | When set, requires `X-Proxy-Api-Key` header on API requests. |
| `STREAM_SIGNING_SECRET` | `""` | Enables HMAC-SHA256 expiring signatures on stream URLs. |
| `DOH_ENABLED` | `true` | Resolves upstream CDN hostnames via Cloudflare/Google DoH when local DNS returns `0.0.0.0`/`::`. |
| `VPN_MODE` | `off` | `off`, `always`, `ondemand`, or `komodo_ondemand`. |
| `VPN_PROXY_URL` | `""` | Upstream HTTP/SOCKS5 VPN proxy URL (e.g. `http://gluetun:8888`). |
| `VPN_ROUTE_SCOPE` | `uncertain_only` | `uncertain_only` (third-party scrapers/CDNs) or `all`. |

---

## 3. Security & Transport Hardening (`security.js`)

- **HTTPS-Only Enforcement:** Rejects non-HTTPS external stream and subtitle URLs to prevent downgrade or SSRF attacks.
- **DNS Sinkhole Resilience:** If your LAN DNS (Pi-hole, AdGuard, ShieldDNS) sinkholes an upstream HLS CDN to `0.0.0.0` or `::`, `consumet-proxy` automatically falls back to `1.1.1.1` / `8.8.8.8` over DoH.
- **No-Cache Error Guard:** Sets `Cache-Control: no-store` on proxied manifests and remux streams so transient upstream errors are never cached by reverse proxies or clients.
- **EBML Duration Injection:** Live `pipe:1` Matroska remuxes inject EBML `Duration` headers so Jellyfin clients can seek accurately.

---

## 4. Troubleshooting

- **Container health:** Run `curl http://127.0.0.1:3005/health` (or `docker logs consumet-proxy`).
- **403 / 502 from upstream CDN:** Enable `DOH_ENABLED=true` or route scrapers through a VPN proxy (see [VPN & Privacy Routing](vpn-and-privacy.md)).
- **Missing episode titles / broken metadata:** AnimeKai automatically falls back to **AniList → TVMaze → Jikan** and strips `"Streamed via..."` placeholder plots. Run a Jellyfin library refresh if old `.nfo` files were locked.
