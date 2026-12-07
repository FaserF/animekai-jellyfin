const crypto = require('crypto');
const dns = require('dns');
const http = require('http');
const https = require('https');
const { URL } = require('url');

const DOH_ENDPOINTS = [
    'https://cloudflare-dns.com/dns-query',
    'https://dns.google/resolve'
];
const dnsCache = new Map();
const DNS_TTL_MS = 5 * 60 * 1000;

/**
 * Resolves an A record over DNS-over-HTTPS (TLS) so upstream hostnames are never queried over plain UDP.
 */
function resolveOverDoH(hostname) {
    const cached = dnsCache.get(hostname);
    if (cached && Date.now() - cached.ts < DNS_TTL_MS) {
        return Promise.resolve(cached.ip);
    }

    const tryEndpoint = (idx) => {
        if (idx >= DOH_ENDPOINTS.length) {
            return Promise.reject(new Error(`DoH resolution failed for ${hostname}`));
        }
        const endpoint = `${DOH_ENDPOINTS[idx]}?name=${encodeURIComponent(hostname)}&type=A`;
        return new Promise((resolve, reject) => {
            const req = https.get(endpoint, { headers: { Accept: 'application/dns-json' }, timeout: 4000 }, (res) => {
                const chunks = [];
                res.on('data', (c) => chunks.push(c));
                res.on('end', () => {
                    try {
                        const parsed = JSON.parse(Buffer.concat(chunks).toString('utf8'));
                        const answer = (parsed.Answer || []).find((a) => a.type === 1 && a.data);
                        if (answer && answer.data) {
                            dnsCache.set(hostname, { ip: answer.data, ts: Date.now() });
                            return resolve(answer.data);
                        }
                        return reject(new Error('No A record in DoH response'));
                    } catch (err) {
                        return reject(err);
                    }
                });
            });
            req.on('timeout', () => req.destroy(new Error('DoH timeout')));
            req.on('error', reject);
        }).catch(() => tryEndpoint(idx + 1));
    };

    return tryEndpoint(0);
}

/**
 * Custom lookup that prefers OS/container DNS and falls back to encrypted DoH when blocked or missing.
 */
function dohFallbackLookup(hostname, options, callback) {
    if (typeof options === 'function') {
        callback = options;
        options = {};
    }
    const wantAll = Boolean(options && options.all);
    dns.lookup(hostname, options, (err, address, family) => {
        const blocked = wantAll
            ? (!err && Array.isArray(address) && address.every((a) => a.address === '0.0.0.0' || a.address === '::'))
            : (!err && (address === '0.0.0.0' || address === '::'));
        if (!err && !blocked) return callback(null, address, family);

        resolveOverDoH(hostname)
            .then((ip) => (wantAll ? callback(null, [{ address: ip, family: 4 }]) : callback(null, ip, 4)))
            .catch((dohErr) => callback(err || dohErr));
    });
}

const httpAgent = new http.Agent({ keepAlive: true, lookup: dohFallbackLookup });
const httpsAgent = new https.Agent({ keepAlive: true, lookup: dohFallbackLookup, minVersion: 'TLSv1.2' });

/**
 * Rejects non-HTTPS external URLs and any torrent/magnet schemes.
 */
function assertSafeHttpsUrl(rawUrl, allowLocalHttp = false) {
    const u = new URL(rawUrl);
    if (u.protocol === 'magnet:' || u.pathname.endsWith('.torrent')) {
        throw new Error('Torrent and magnet links are strictly forbidden');
    }
    if (u.protocol === 'https:') return u;
    const isLoopback = u.hostname === '127.0.0.1' || u.hostname === 'localhost';
    if (allowLocalHttp && u.protocol === 'http:' && isLoopback) return u;
    throw new Error(`Insecure non-HTTPS upstream URL blocked: ${u.protocol}//${u.hostname}`);
}

/**
 * Performs an HTTPS-only GET request with encrypted DoH DNS fallback and redirect following.
 */
function fetchHttpsUrl(targetUrl, headers = {}, redirectsLeft = 5, provider = null) {
    const u = assertSafeHttpsUrl(targetUrl);
    const vpnClient = require('./vpnClient');
    const agent = (provider ? vpnClient.getHttpsAgent(provider) : null) || httpsAgent;
    return new Promise((resolve, reject) => {
        const req = https.get(u.toString(), {
            agent,
            timeout: 15000,
            headers: {
                'User-Agent': 'Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0.0.0 Safari/537.36',
                ...headers
            }
        }, (res) => {
            if (res.statusCode >= 300 && res.statusCode < 400 && res.headers.location) {
                if (redirectsLeft <= 0) return reject(new Error('Too many redirects'));
                const nextUrl = new URL(res.headers.location, targetUrl).toString();
                return resolve(fetchHttpsUrl(nextUrl, headers, redirectsLeft - 1, provider));
            }
            const data = [];
            res.on('data', (chunk) => data.push(chunk));
            res.on('end', () => {
                const buffer = Buffer.concat(data);
                resolve({ status: res.statusCode, headers: res.headers, body: buffer.toString('utf-8'), buffer });
            });
        });
        req.on('timeout', () => req.destroy(new Error('Upstream HTTPS request timed out')));
        req.on('error', reject);
    });
}

function timingSafeEquals(a, b) {
    const bufA = Buffer.from(String(a || ''), 'utf8');
    const bufB = Buffer.from(String(b || ''), 'utf8');
    if (bufA.length === 0 || bufA.length !== bufB.length) return false;
    return crypto.timingSafeEqual(bufA, bufB);
}

/**
 * Signs a stream path with HMAC-SHA256 for short-lived Jellyfin/FFmpeg playback access.
 */
function signStreamPath(pathOnly, expiresUnix) {
    const secret = process.env.CONSUMET_STREAM_SECRET || process.env.CONSUMET_PROXY_API_KEY || '';
    if (!secret) return '';
    return crypto.createHmac('sha256', secret).update(`${pathOnly}:${expiresUnix}`).digest('hex');
}

function verifyStreamSignature(req) {
    const sig = req.query.sig;
    const exp = parseInt(req.query.exp, 10);
    if (!sig || !exp || Number.isNaN(exp)) return false;
    if (Math.floor(Date.now() / 1000) > exp) return false;
    const expected = signStreamPath(req.path, exp);
    return timingSafeEquals(sig, expected);
}

/**
 * Express middleware enforcing X-Proxy-Api-Key or signed stream tokens when configured.
 */
function authMiddleware(req, res, next) {
    if (req.path === '/health') return next();
    const configuredKey = process.env.CONSUMET_PROXY_API_KEY || '';
    if (!configuredKey) return next();

    const headerKey = req.get('x-proxy-api-key') || (req.get('authorization') || '').replace(/^Bearer\s+/i, '');
    if (timingSafeEquals(headerKey, configuredKey)) return next();
    if (verifyStreamSignature(req)) return next();

    return res.status(401).json({ error: 'Unauthorized: missing or invalid proxy API key or stream signature' });
}

module.exports = {
    httpAgent,
    httpsAgent,
    assertSafeHttpsUrl,
    fetchHttpsUrl,
    signStreamPath,
    authMiddleware
};
