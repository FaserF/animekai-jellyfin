const http = require('http');
const https = require('https');
const net = require('net');
const tls = require('tls');
const { URL } = require('url');

const UNCERTAIN_PROVIDERS = new Set([
    'hianime', 'gogoanime', 'zoro', 'animepahe', 'animekai',
    'narutokai', 'bleachkai',
    'flixhq', 'sflix', 'himovies', 'goku', 'dramacool'
]);

class HttpProxyHttpsAgent extends https.Agent {
    constructor(proxyUrl, options = {}) {
        super({ keepAlive: true, minVersion: 'TLSv1.2', ...options });
        this.proxy = new URL(proxyUrl);
    }

    createConnection(options, callback) {
        const proxyHost = this.proxy.hostname;
        const proxyPort = parseInt(this.proxy.port || '8888', 10);
        const targetHost = options.host || options.hostname;
        const targetPort = options.port || 443;

        const socket = net.connect(proxyPort, proxyHost);
        let settled = false;
        const done = (err, res) => {
            if (settled) return;
            settled = true;
            if (callback) callback(err, res);
        };

        socket.setTimeout(15000, () => {
            socket.destroy(new Error('VPN proxy CONNECT timeout'));
        });
        socket.on('error', (err) => done(err));
        socket.on('connect', () => {
            const authHeader = (this.proxy.username || this.proxy.password)
                ? `Proxy-Authorization: Basic ${Buffer.from(`${decodeURIComponent(this.proxy.username)}:${decodeURIComponent(this.proxy.password)}`).toString('base64')}\r\n`
                : '';
            socket.write(`CONNECT ${targetHost}:${targetPort} HTTP/1.1\r\nHost: ${targetHost}:${targetPort}\r\n${authHeader}Connection: Keep-Alive\r\n\r\n`);
        });

        let buffer = Buffer.alloc(0);
        const onData = (chunk) => {
            buffer = Buffer.concat([buffer, chunk]);
            const headerEnd = buffer.indexOf('\r\n\r\n');
            if (headerEnd === -1) return;

            socket.removeListener('data', onData);
            const head = buffer.slice(0, headerEnd).toString('utf8');
            const statusLine = head.split('\r\n')[0] || '';
            if (!statusLine.includes(' 200 ')) {
                socket.destroy();
                return done(new Error(`VPN proxy CONNECT failed: ${statusLine}`));
            }

            const tlsSocket = tls.connect({
                socket,
                servername: options.servername || targetHost,
                minVersion: 'TLSv1.2'
            });
            tlsSocket.on('error', (err) => done(err));
            done(null, tlsSocket);
        };
        socket.on('data', onData);
    }
}

let cachedProxyUrl = '';
let cachedHttpsAgent = null;
let startPromise = null;

function getVpnConfig() {
    return {
        mode: String(process.env.VPN_MODE || 'off').trim().toLowerCase(),
        proxyUrl: String(process.env.VPN_PROXY_URL || '').trim(),
        routeScope: String(process.env.VPN_ROUTE_SCOPE || 'uncertain_only').trim().toLowerCase(),
        komodoUrl: String(process.env.VPN_KOMODO_URL || process.env.KOMODO_API_URL || 'http://host.docker.internal:9120').trim().replace(/\/+$/, ''),
        komodoApiKey: String(process.env.VPN_KOMODO_API_KEY || process.env.KOMODO_API_KEY || '').trim(),
        komodoApiSecret: String(process.env.VPN_KOMODO_API_SECRET || process.env.KOMODO_API_SECRET || '').trim(),
        komodoStackId: String(process.env.VPN_KOMODO_STACK_ID || '').trim()
    };
}

function isUncertainProvider(provider) {
    if (!provider) return true;
    return UNCERTAIN_PROVIDERS.has(String(provider).trim().toLowerCase());
}

function shouldUseVpn(provider) {
    const cfg = getVpnConfig();
    if (cfg.mode === 'off' || !cfg.proxyUrl) return false;
    if (cfg.routeScope === 'all') return true;
    return isUncertainProvider(provider);
}

function probeTcp(proxyUrl, timeoutMs = 1500) {
    return new Promise((resolve) => {
        try {
            const u = new URL(proxyUrl);
            const sock = net.connect(parseInt(u.port || '8888', 10), u.hostname);
            sock.setTimeout(timeoutMs);
            sock.on('connect', () => { sock.destroy(); resolve(true); });
            sock.on('timeout', () => { sock.destroy(); resolve(false); });
            sock.on('error', () => { sock.destroy(); resolve(false); });
        } catch {
            resolve(false);
        }
    });
}

function triggerKomodoStart(cfg) {
    return new Promise((resolve, reject) => {
        if (!cfg.komodoStackId || !cfg.komodoApiKey || !cfg.komodoApiSecret) {
            return reject(new Error('VPN Komodo on-demand credentials or stack ID missing'));
        }
        const u = new URL(`${cfg.komodoUrl}/execute`);
        const client = u.protocol === 'https:' ? https : http;
        const body = JSON.stringify({ type: 'StartStack', params: { stack: cfg.komodoStackId } });
        const req = client.request(u, {
            method: 'POST',
            timeout: 15000,
            headers: {
                'Content-Type': 'application/json',
                'Content-Length': Buffer.byteLength(body),
                'X-Api-Key': cfg.komodoApiKey,
                'X-Api-Secret': cfg.komodoApiSecret
            }
        }, (res) => {
            const chunks = [];
            res.on('data', (c) => chunks.push(c));
            res.on('end', () => {
                if (res.statusCode >= 200 && res.statusCode < 300) return resolve(true);
                reject(new Error(`Komodo StartStack HTTP ${res.statusCode}: ${Buffer.concat(chunks).toString('utf8')}`));
            });
        });
        req.on('timeout', () => req.destroy(new Error('Komodo StartStack timeout')));
        req.on('error', reject);
        req.write(body);
        req.end();
    });
}

async function ensureVpnStarted(provider = 'hianime') {
    if (!shouldUseVpn(provider)) return false;
    const cfg = getVpnConfig();
    if (await probeTcp(cfg.proxyUrl, 1200)) return true;
    if (cfg.mode !== 'komodo_ondemand') return false;

    if (!startPromise) {
        startPromise = (async () => {
            await triggerKomodoStart(cfg);
            const deadline = Date.now() + 30000;
            while (Date.now() < deadline) {
                if (await probeTcp(cfg.proxyUrl, 1500)) return true;
                await new Promise((r) => setTimeout(r, 1500));
            }
            throw new Error('VPN proxy did not become reachable within 30s after Komodo StartStack');
        })().finally(() => { startPromise = null; });
    }
    return startPromise;
}

function getHttpsAgent(provider = 'hianime') {
    if (!shouldUseVpn(provider)) return null;
    const cfg = getVpnConfig();
    if (cachedProxyUrl !== cfg.proxyUrl || !cachedHttpsAgent) {
        cachedProxyUrl = cfg.proxyUrl;
        cachedHttpsAgent = new HttpProxyHttpsAgent(cfg.proxyUrl);
    }
    return cachedHttpsAgent;
}

async function getVpnStatus() {
    const cfg = getVpnConfig();
    const reachable = cfg.proxyUrl ? await probeTcp(cfg.proxyUrl, 1500) : false;
    let exitIp = null;
    if (reachable && cfg.mode !== 'off') {
        const agent = getHttpsAgent('hianime');
        exitIp = await new Promise((resolve) => {
            const req = https.get('https://api.ipify.org?format=json', { agent, timeout: 6000 }, (res) => {
                const chunks = [];
                res.on('data', (c) => chunks.push(c));
                res.on('end', () => {
                    try { resolve(JSON.parse(Buffer.concat(chunks).toString('utf8')).ip || null); }
                    catch { resolve(null); }
                });
            });
            req.on('timeout', () => { req.destroy(); resolve(null); });
            req.on('error', () => resolve(null));
        });
    }
    return {
        mode: cfg.mode,
        routeScope: cfg.routeScope,
        proxyConfigured: Boolean(cfg.proxyUrl),
        komodoOnDemandConfigured: Boolean(cfg.komodoStackId && cfg.komodoApiKey),
        reachable,
        exitIp
    };
}

module.exports = {
    getVpnConfig,
    isUncertainProvider,
    shouldUseVpn,
    ensureVpnStarted,
    getHttpsAgent,
    getVpnStatus
};
