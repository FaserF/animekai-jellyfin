const express = require('express');
const dns = require('dns');
const http = require('http');
const https = require('https');
const { URL } = require('url');

const publicDns = new dns.Resolver();
publicDns.setServers(['1.1.1.1', '8.8.8.8']);
const dnsCache = new Map();

function fallbackLookup(hostname, options, callback) {
    if (typeof options === 'function') {
        callback = options;
        options = {};
    }
    const wantAll = Boolean(options && options.all);
    dns.lookup(hostname, options, (err, address, family) => {
        const blocked = wantAll
            ? (!err && Array.isArray(address) && address.every(a => a.address === '0.0.0.0' || a.address === '::'))
            : (!err && (address === '0.0.0.0' || address === '::'));
        if (!err && !blocked) return callback(null, address, family);

        const cached = dnsCache.get(hostname);
        if (cached && Date.now() - cached.ts < 300000) {
            return wantAll ? callback(null, [{ address: cached.ip, family: 4 }]) : callback(null, cached.ip, 4);
        }
        publicDns.resolve4(hostname, (rErr, addrs) => {
            if (!rErr && addrs && addrs.length > 0) {
                const ip = addrs[0];
                dnsCache.set(hostname, { ip, ts: Date.now() });
                return wantAll ? callback(null, [{ address: ip, family: 4 }]) : callback(null, ip, 4);
            }
            return callback(err || rErr);
        });
    });
}

const httpAgent = new http.Agent({ keepAlive: true, lookup: fallbackLookup });
const httpsAgent = new https.Agent({ keepAlive: true, lookup: fallbackLookup });

const app = express();
const PORT = process.env.PORT || 3000;

// Caches
const episodeCache = new Map();
const animeInfoCache = new Map();
const trendingCache = new Map();

// Naruto Kai Volume to Episode mapping
// Vol 1-27: Naruto (anime ID 1335)
// Vol 28-72: Naruto Shippuden (anime ID 600)
const NARUTO_KAI_MAP = {
    1: { anime: 'naruto-1335', epNum: 1 },
    2: { anime: 'naruto-1335', epNum: 6 },
    3: { anime: 'naruto-1335', epNum: 11 },
    4: { anime: 'naruto-1335', epNum: 16 },
    5: { anime: 'naruto-1335', epNum: 21 },
    6: { anime: 'naruto-1335', epNum: 26 },
    7: { anime: 'naruto-1335', epNum: 31 },
    8: { anime: 'naruto-1335', epNum: 37 },
    9: { anime: 'naruto-1335', epNum: 42 },
    10: { anime: 'naruto-1335', epNum: 46 },
    11: { anime: 'naruto-1335', epNum: 51 },
    12: { anime: 'naruto-1335', epNum: 56 },
    13: { anime: 'naruto-1335', epNum: 61 },
    14: { anime: 'naruto-1335', epNum: 67 },
    15: { anime: 'naruto-1335', epNum: 72 },
    16: { anime: 'naruto-1335', epNum: 77 },
    17: { anime: 'naruto-1335', epNum: 82 },
    18: { anime: 'naruto-1335', epNum: 87 },
    19: { anime: 'naruto-1335', epNum: 92 },
    20: { anime: 'naruto-1335', epNum: 97 },
    21: { anime: 'naruto-1335', epNum: 102 },
    22: { anime: 'naruto-1335', epNum: 107 },
    23: { anime: 'naruto-1335', epNum: 112 },
    24: { anime: 'naruto-1335', epNum: 118 },
    25: { anime: 'naruto-1335', epNum: 123 },
    26: { anime: 'naruto-1335', epNum: 128 },
    27: { anime: 'naruto-1335', epNum: 133 }
};
for (let v = 28; v <= 72; v++) {
    const epNum = Math.min(500, Math.max(1, Math.round((v - 28) * (479 / 44)) + 1));
    NARUTO_KAI_MAP[v] = { anime: 'naruto-shippuden-600', epNum: epNum };
}

// Bleach Kai Volume to Episode mapping (36 volumes across canon episodes)
const BLEACH_CANON_STARTS = [
    1, 4, 8, 11, 14, 17, 19, 20,
    21, 25, 30, 35, 40, 45, 50, 53, 56, 59, 61, 62, 63,
    110, 115, 120, 125, 138, 145, 150, 160, 190, 200, 215, 270, 290, 305,
    343
];
const BLEACH_KAI_MAP = {};
for (let v = 1; v <= 36; v++) {
    const epNum = BLEACH_CANON_STARTS[v - 1] || Math.min(366, v * 8);
    BLEACH_KAI_MAP[v] = { anime: 'bleach-1369', epNum: epNum };
}

function fetchUrl(targetUrl, headers = {}) {
    return new Promise((resolve, reject) => {
        const u = new URL(targetUrl);
        const client = u.protocol === 'https:' ? https : http;
        const req = client.get(targetUrl, {
            agent: u.protocol === 'https:' ? httpsAgent : httpAgent,
            headers: {
                'User-Agent': 'Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36',
                ...headers
            }
        }, (res) => {
            if (res.statusCode >= 300 && res.statusCode < 400 && res.headers.location) {
                const nextUrl = new URL(res.headers.location, targetUrl).toString();
                return resolve(fetchUrl(nextUrl, headers));
            }
            let data = [];
            res.on('data', chunk => data.push(chunk));
            res.on('end', () => resolve({
                status: res.statusCode,
                headers: res.headers,
                body: Buffer.concat(data).toString('utf-8'),
                buffer: Buffer.concat(data)
            }));
        });
        req.on('error', reject);
    });
}

function deobfuscate(blob) {
    const key = Buffer.from('otaku-embed-v1');
    const raw = Buffer.from(blob, 'base64');
    const out = Buffer.alloc(raw.length);
    for (let i = 0; i < raw.length; i++) {
        out[i] = raw[i] ^ key[i % key.length];
    }
    return out.toString('utf-8');
}

let infoQueue = Promise.resolve();
async function getAnimeInfo(animeId) {
    if (animeInfoCache.has(animeId)) return animeInfoCache.get(animeId);
    const rawId = animeId.split('-').pop();
    const run = async () => {
        if (animeInfoCache.has(animeId)) return animeInfoCache.get(animeId);
        let listData = null;
        for (let attempt = 0; attempt < 3; attempt++) {
            try {
                await new Promise(r => setTimeout(r, attempt === 0 ? 250 : 800 * attempt));
                const resp = await fetchUrl(`https://hianime.at/api/theme/episode/list/${rawId}`);
                listData = JSON.parse(resp.body);
                break;
            } catch (e) {
                if (attempt === 2) throw e;
            }
        }
        const epHtml = (listData && listData.html) || '';
        const episodes = [];
        const epRegex = /data-number="(\d+)"[^>]*data-id="(\d+)"/g;
        let epMatch;
        while ((epMatch = epRegex.exec(epHtml)) !== null) {
            episodes.push({
                id: epMatch[2],
                number: parseInt(epMatch[1], 10),
                title: `Episode ${epMatch[1]}`
            });
        }
        animeInfoCache.set(animeId, episodes);
        return episodes;
    };
    const p = infoQueue.then(run, run);
    infoQueue = p.catch(() => {});
    return p;
}

async function computePlaylistDuration(m3u8Url, referer) {
    try {
        const res = await fetchUrl(m3u8Url, { 'Referer': referer });
        let body = res.body || '';
        let base = m3u8Url;
        if (!body.includes('#EXTINF:')) {
            const firstVariant = body.split('\n').map(l => l.trim()).find(l => l && !l.startsWith('#'));
            if (!firstVariant) return null;
            base = new URL(firstVariant, m3u8Url).toString();
            body = (await fetchUrl(base, { 'Referer': referer })).body || '';
        }
        let total = 0;
        for (const m of body.matchAll(/#EXTINF:\s*([\d.]+)/g)) {
            total += parseFloat(m[1]);
        }
        return total > 0 ? Math.round(total) : null;
    } catch {
        return null;
    }
}

async function resolveEpisodeStream(episodeId, category = 'sub') {
    const cat = category === 'dub' ? 'dub' : 'sub';
    const cacheKey = `${episodeId}:${cat}`;
    const existing = episodeCache.get(cacheKey);
    if (existing && (Date.now() - existing.fetchedAt < 4 * 3600 * 1000)) {
        return existing;
    }

    const srvData = JSON.parse((await fetchUrl(`https://hianime.at/api/theme/episode/servers?episodeId=${episodeId}`)).body);
    const srvHtml = srvData.html || '';
    const hasDub = /data-type="dub"/i.test(srvHtml);

    const hashes = [];
    const prefRe = new RegExp(`data-type="${cat}"[^>]*data-server-name="ZokoAnime"[^>]*data-hash="([^"]+)"`);
    const prefMatch = srvHtml.match(prefRe);
    if (prefMatch) hashes.push(prefMatch[1]);
    const allRe = new RegExp(`data-type="${cat}"[^>]*data-hash="([^"]+)"`, 'g');
    for (const m of srvHtml.matchAll(allRe)) {
        if (!hashes.includes(m[1])) hashes.push(m[1]);
    }
    if (hashes.length === 0) {
        for (const m of srvHtml.matchAll(/data-hash="([^"]+)"/g)) {
            if (!hashes.includes(m[1])) hashes.push(m[1]);
        }
    }

    if (hashes.length === 0) {
        throw new Error('No video server found for episode');
    }

    let embedUrl = '';
    let streamData = null;
    for (const h of hashes) {
        try {
            const candidateEmbed = Buffer.from(h, 'base64').toString('utf-8');
            const embedRes = await fetchUrl(candidateEmbed, { 'Referer': 'https://hianime.at/' });
            const blobMatch = embedRes.body.match(/window\.__P\s*=\s*"([^"]+)"/);
            if (!blobMatch) continue;
            const parsed = JSON.parse(deobfuscate(blobMatch[1]));
            const src = parsed.src || (parsed.sources && parsed.sources[0] ? (parsed.sources[0].file || parsed.sources[0].url) : null);
            if (src) {
                embedUrl = candidateEmbed;
                streamData = parsed;
                break;
            }
        } catch {
            // Try next mirror hash
        }
    }

    if (!streamData) {
        throw new Error('Failed to extract stream payload');
    }

    const upstreamM3u8 = streamData.src || (streamData.sources && streamData.sources[0] ? (streamData.sources[0].file || streamData.sources[0].url) : null);

    if (!upstreamM3u8) {
        throw new Error('Stream M3U8 source not found');
    }

    const durationSeconds = await computePlaylistDuration(upstreamM3u8, embedUrl);
    const entry = {
        upstreamM3u8,
        referer: embedUrl,
        segments: new Map(),
        subtitles: (streamData.subtitles || []).map(s => ({ url: s.src, lang: s.label || s.lang })),
        hasDub,
        durationSeconds,
        fetchedAt: Date.now()
    };
    episodeCache.set(cacheKey, entry);
    return entry;
}

async function resolveKaiVolume(map, volumeNumber) {
    const mapping = map[volumeNumber];
    if (!mapping) throw new Error(`Volume ${volumeNumber} not mapped`);
    const episodes = await getAnimeInfo(mapping.anime);
    const target = episodes.find(e => e.number === mapping.epNum) || episodes[0];
    if (!target) throw new Error(`Episode ${mapping.epNum} not found in ${mapping.anime}`);
    return { episodeId: target.id, anime: mapping.anime, epNum: target.number };
}

// Health check
app.get('/health', (req, res) => {
    res.json({ status: 'ok', uptime: process.uptime(), providers: ['hianime', 'zoro'] });
});

// Search
app.get('/anime/:provider/search/:query', async (req, res) => {
    const { query } = req.params;
    try {
        const html = (await fetchUrl(`https://hianime.at/search?keyword=${encodeURIComponent(query)}`)).body;
        const shows = [];
        const regex = /<h3 class="film-name">\s*<a href="[^"]*\/([^"\/]+)"\s*title="([^"]+)"/g;
        let match;
        while ((match = regex.exec(html)) !== null && shows.length < 20) {
            shows.push({
                id: match[1],
                title: match[2]
            });
        }
        res.json({ results: shows });
    } catch (err) {
        res.status(500).json({ error: err.message });
    }
});

// Anime Info
app.get('/anime/:provider/info/:id', async (req, res) => {
    const { id } = req.params;
    try {
        const episodes = await getAnimeInfo(id);
        const safeTitle = id.replace(/-\d+$/, '').replace(/-/g, ' ');
        const capTitle = safeTitle.charAt(0).toUpperCase() + safeTitle.slice(1);

        res.json({
            id: id,
            title: capTitle,
            description: 'Streamed via HiAnime / Consumet HLS Gateway',
            totalEpisodes: episodes.length,
            episodes: episodes
        });
    } catch (err) {
        res.status(500).json({ error: err.message });
    }
});

// Watch / Stream resolution
app.get('/anime/:provider/watch/:episodeId', async (req, res) => {
    const { episodeId, provider } = req.params;
    const cat = req.query.category === 'dub' ? 'dub' : 'sub';
    try {
        const entry = await resolveEpisodeStream(episodeId, cat);
        const reqHost = req.get('host') || `127.0.0.1:${PORT}`;
        const streamUrl = `http://${reqHost}/anime/${provider}/stream/${episodeId}/master.m3u8?category=${cat}`;

        res.json({
            sources: [
                {
                    url: streamUrl,
                    isM3U8: true,
                    quality: 'default'
                }
            ],
            dubUrl: entry.hasDub ? `http://${reqHost}/anime/${provider}/stream/${episodeId}/master.m3u8?category=dub` : null,
            durationSeconds: entry.durationSeconds || null,
            subtitles: (entry.subtitles || []).map((s, idx) => ({
                url: `http://${reqHost}/anime/${provider}/stream/${episodeId}/sub_${idx}.vtt?category=${cat}`,
                lang: s.lang
            }))
        });
    } catch (err) {
        res.status(500).json({ error: err.message });
    }
});

function registerSegment(entry, fullSeg, reqHost, provider, episodeId, cat = 'sub') {
    if (!entry.segments) entry.segments = new Map();
    if (!entry.segIds) entry.segIds = new Map();
    let id = entry.segIds.get(fullSeg);
    if (id === undefined) {
        id = (entry.nextSegId || 0);
        entry.nextSegId = id + 1;
        entry.segIds.set(fullSeg, id);
        entry.segments.set(id, fullSeg);
    }
    return `http://${reqHost}/anime/${provider}/stream/${episodeId}/seg_${id}.ts?category=${cat}`;
}

function rewritePlaylist(m3u8Text, baseUrl, episodeId, provider, reqHost, entry, cat = 'sub') {
    const lines = m3u8Text.split('\n');
    const isMedia = m3u8Text.includes('#EXTINF:');
    if (isMedia) {
        return lines.map(line => {
            const trimmed = line.trim();
            if (!trimmed) return line;
            if (trimmed.startsWith('#')) {
                return line.replace(/URI="([^"]+)"/g, (_, uri) => {
                    const fullUri = new URL(uri, baseUrl).toString();
                    return `URI="${registerSegment(entry, fullUri, reqHost, provider, episodeId, cat)}"`;
                });
            }
            const fullSeg = new URL(trimmed, baseUrl).toString();
            return registerSegment(entry, fullSeg, reqHost, provider, episodeId, cat);
        }).join('\n');
    } else {
        return lines.map(line => {
            const trimmed = line.trim();
            if (!trimmed) return line;
            if (trimmed.startsWith('#')) {
                return line.replace(/URI="([^"]+)"/g, (_, uri) => {
                    const fullUri = new URL(uri, baseUrl).toString();
                    return `URI="http://${reqHost}/anime/${provider}/stream/${episodeId}/variant.m3u8?category=${cat}&u=${encodeURIComponent(fullUri)}"`;
                });
            }
            const fullVariant = new URL(trimmed, baseUrl).toString();
            return `http://${reqHost}/anime/${provider}/stream/${episodeId}/variant.m3u8?category=${cat}&u=${encodeURIComponent(fullVariant)}`;
        }).join('\n');
    }
}

// Naruto Kai on-demand stream
app.get('/anime/narutokai/stream/:volumeNumber/master.m3u8', async (req, res) => {
    try {
        const vol = parseInt(req.params.volumeNumber, 10);
        const { episodeId } = await resolveKaiVolume(NARUTO_KAI_MAP, vol);
        const entry = await resolveEpisodeStream(episodeId);
        const resp = await fetchUrl(entry.upstreamM3u8, { 'Referer': entry.referer });
        const reqHost = req.get('host') || `127.0.0.1:${PORT}`;
        const rewritten = rewritePlaylist(resp.body, entry.upstreamM3u8, episodeId, 'hianime', reqHost, entry);

        res.setHeader('Content-Type', 'application/vnd.apple.mpegurl');
        res.setHeader('Access-Control-Allow-Origin', '*');
        res.send(rewritten);
    } catch (err) {
        res.status(502).send('Error fetching Naruto Kai stream: ' + err.message);
    }
});

// Bleach Kai on-demand stream
app.get('/anime/bleachkai/stream/:volumeNumber/master.m3u8', async (req, res) => {
    try {
        const vol = parseInt(req.params.volumeNumber, 10);
        const { episodeId } = await resolveKaiVolume(BLEACH_KAI_MAP, vol);
        const entry = await resolveEpisodeStream(episodeId);
        const resp = await fetchUrl(entry.upstreamM3u8, { 'Referer': entry.referer });
        const reqHost = req.get('host') || `127.0.0.1:${PORT}`;
        const rewritten = rewritePlaylist(resp.body, entry.upstreamM3u8, episodeId, 'hianime', reqHost, entry);

        res.setHeader('Content-Type', 'application/vnd.apple.mpegurl');
        res.setHeader('Access-Control-Allow-Origin', '*');
        res.send(rewritten);
    } catch (err) {
        res.status(502).send('Error fetching Bleach Kai stream: ' + err.message);
    }
});

// Trending / Top-Airing / Popular feed endpoint
app.get('/anime/:provider/trending', async (req, res) => {
    const feed = String(req.query.feed || 'top-airing').toLowerCase();
    const limit = Math.max(1, Math.min(40, parseInt(req.query.limit || '10', 10) || 10));
    const feedPaths = {
        'trending': 'home',
        'top-airing': 'top-airing',
        'most-popular': 'most-popular',
        'most-favorite': 'most-favorite'
    };
    const targetPath = feedPaths[feed] || 'top-airing';
    const cacheKey = `${targetPath}:${limit}`;
    const cached = trendingCache.get(cacheKey);
    if (cached && Date.now() - cached.ts < 30 * 60 * 1000) {
        return res.json(cached.payload);
    }

    try {
        const resp = await fetchUrl(`https://hianime.at/${targetPath}`);
        const html = resp.body || '';
        const slugs = [];
        const seen = new Set();
        for (const m of html.matchAll(/href="https:\/\/hianime\.(?:fm|at)\/([a-z0-9-]+-\d+)"/g)) {
            const slug = m[1];
            if (!seen.has(slug)) {
                seen.add(slug);
                slugs.push(slug);
                if (slugs.length >= limit) break;
            }
        }
        const payload = { feed, slugs };
        trendingCache.set(cacheKey, { ts: Date.now(), payload });
        res.json(payload);
    } catch (err) {
        res.status(502).json({ error: err.message, feed, slugs: [] });
    }
});

// Master playlist proxy by episodeId
app.get('/anime/:provider/stream/:episodeId/master.m3u8', async (req, res) => {
    const { episodeId, provider } = req.params;
    const cat = req.query.category === 'dub' ? 'dub' : 'sub';
    try {
        const entry = await resolveEpisodeStream(episodeId, cat);
        const resp = await fetchUrl(entry.upstreamM3u8, { 'Referer': entry.referer });
        const reqHost = req.get('host') || `127.0.0.1:${PORT}`;
        const rewritten = rewritePlaylist(resp.body, entry.upstreamM3u8, episodeId, provider, reqHost, entry, cat);

        res.setHeader('Content-Type', 'application/vnd.apple.mpegurl');
        res.setHeader('Access-Control-Allow-Origin', '*');
        res.send(rewritten);
    } catch (err) {
        res.status(502).send('Error fetching master playlist: ' + err.message);
    }
});

// Variant playlist proxy by episodeId
app.get('/anime/:provider/stream/:episodeId/variant.m3u8', async (req, res) => {
    const { episodeId, provider } = req.params;
    const cat = req.query.category === 'dub' ? 'dub' : 'sub';
    const variantUrl = req.query.u;
    if (!variantUrl) return res.status(400).send('Missing variant URL parameter');

    try {
        const entry = await resolveEpisodeStream(episodeId, cat);
        const resp = await fetchUrl(variantUrl, { 'Referer': entry.referer });
        const reqHost = req.get('host') || `127.0.0.1:${PORT}`;
        const rewritten = rewritePlaylist(resp.body, variantUrl, episodeId, provider, reqHost, entry, cat);

        res.setHeader('Content-Type', 'application/vnd.apple.mpegurl');
        res.setHeader('Access-Control-Allow-Origin', '*');
        res.send(rewritten);
    } catch (err) {
        res.status(502).send('Error fetching variant playlist: ' + err.message);
    }
});

// Chunk segment streaming proxy (pipes raw video/mp2t to client with Referer)
app.get('/anime/:provider/stream/:episodeId/seg_:id.ts', async (req, res) => {
    const { episodeId } = req.params;
    const cat = req.query.category === 'dub' ? 'dub' : 'sub';
    try {
        const entry = await resolveEpisodeStream(episodeId, cat);
        const id = parseInt(req.params.id, 10);
        const segUrl = entry.segments ? entry.segments.get(id) : null;
        if (!segUrl) return res.status(404).send('Segment not found');

        const u = new URL(segUrl);
        const client = u.protocol === 'https:' ? https : http;
        const upstreamReq = client.get(segUrl, {
            agent: u.protocol === 'https:' ? httpsAgent : httpAgent,
            headers: {
                'Referer': entry.referer,
                'User-Agent': 'Mozilla/5.0 (Windows NT 10.0; Win64; x64)'
            }
        }, (upstreamRes) => {
            res.writeHead(upstreamRes.statusCode, {
                'Content-Type': 'video/mp2t',
                'Access-Control-Allow-Origin': '*',
                'Cache-Control': 'public, max-age=3600'
            });
            upstreamRes.pipe(res);
        });
        upstreamReq.on('error', (e) => {
            if (!res.headersSent) res.status(502).send(e.message);
        });
    } catch (err) {
        if (!res.headersSent) res.status(500).send(err.message);
    }
});

app.get('/anime/:provider/stream/:episodeId/sub_:idx.vtt', async (req, res) => {
    const { episodeId, idx } = req.params;
    const cat = req.query.category === 'dub' ? 'dub' : 'sub';
    const subIdx = parseInt(idx, 10);
    try {
        let entry = await resolveEpisodeStream(episodeId, cat);
        let sub = (entry.subtitles || [])[subIdx];
        if (!sub || !sub.url) {
            entry = await resolveEpisodeStream(episodeId, cat === 'dub' ? 'sub' : 'dub');
            sub = (entry.subtitles || [])[subIdx];
        }
        if (!sub || !sub.url) {
            return res.status(404).send('Subtitle not found');
        }

        const resp = await fetchUrl(sub.url, { 'Referer': entry.referer });
        res.setHeader('Content-Type', 'text/vtt; charset=utf-8');
        res.setHeader('Access-Control-Allow-Origin', '*');
        res.setHeader('Cache-Control', 'public, max-age=3600');
        res.send(resp.body);
    } catch (err) {
        if (!res.headersSent) res.status(502).send(err.message);
    }
});

app.listen(PORT, '0.0.0.0', () => {
    console.log(`Consumet-Proxy listening on port ${PORT}`);
});
