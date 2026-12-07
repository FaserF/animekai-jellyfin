const express = require('express');
const { MOVIES, META } = require('@consumet/extensions');
const { httpsAgent, assertSafeHttpsUrl, fetchHttpsUrl, signStreamPath } = require('./security');
const vpnClient = require('./vpnClient');
const fmhyRegistry = require('./fmhyExtractors');

const DEFAULT_MOVIE_PROVIDERS = ['flixhq', 'sflix', 'himovies', 'goku', 'dramacool'];
const movieStreamCache = new Map();
const movieInfoCache = new Map();
const movieTrendingCache = new Map();

function createProviderInstance(name) {
    let inst = null;
    switch ((name || 'flixhq').toLowerCase()) {
        case 'flixhq': inst = new MOVIES.FlixHQ(); break;
        case 'sflix': inst = new MOVIES.SFlix(); break;
        case 'himovies': inst = new MOVIES.HiMovies(); break;
        case 'goku': inst = new MOVIES.Goku(); break;
        case 'dramacool': inst = new MOVIES.DramaCool(); break;
        default: return null;
    }
    const agent = vpnClient.getHttpsAgent(name);
    if (agent && inst.client && inst.client.defaults) {
        inst.client.defaults.httpsAgent = agent;
    }
    return inst;
}

function getEnabledProviders(queryProvider) {
    if (queryProvider) {
        return queryProvider.split(',').map((p) => p.trim().toLowerCase()).filter(Boolean);
    }
    return DEFAULT_MOVIE_PROVIDERS;
}

function normalizeSearchResults(results, providerName) {
    return (results || []).map((r) => ({
        id: r.id,
        title: r.title,
        url: r.url || null,
        image: r.image || null,
        releaseDate: r.releaseDate || null,
        type: r.type || 'Movie',
        provider: providerName
    }));
}

async function resolveMovieEpisodeStream(providerName, episodeId, mediaId) {
    await vpnClient.ensureVpnStarted(providerName);
    const cacheKey = `${providerName}:${mediaId || ''}:${episodeId}`;
    const cached = movieStreamCache.get(cacheKey);
    if (cached && Date.now() - cached.fetchedAt < 4 * 3600 * 1000) {
        return cached;
    }

    const customAdapter = fmhyRegistry.get(providerName);
    let rawData;
    if (customAdapter) {
        rawData = await customAdapter.fetchEpisodeSources(episodeId, mediaId);
    } else {
        const provider = createProviderInstance(providerName);
        if (!provider) throw new Error(`Unknown movie provider: ${providerName}`);
        rawData = await provider.fetchEpisodeSources(episodeId, mediaId);
    }

    const safe = fmhyRegistry.sanitizeWatchPayload(rawData || {});
    if (!safe.sources || safe.sources.length === 0) {
        throw new Error(`No HTTPS video sources returned by ${providerName}`);
    }

    const bestSource = safe.sources.find((s) => s.isM3U8 || (s.url && s.url.includes('.m3u8'))) || safe.sources[0];
    const referer = (safe.headers && (safe.headers.Referer || safe.headers.referer)) || 'https://flixhq.to/';

    const entry = {
        masterUrl: bestSource.url,
        isM3U8: Boolean(bestSource.isM3U8 || bestSource.url.includes('.m3u8')),
        referer,
        sources: safe.sources,
        subtitles: safe.subtitles,
        segments: new Map(),
        nextSegId: 1,
        fetchedAt: Date.now()
    };
    movieStreamCache.set(cacheKey, entry);
    return entry;
}

function rewriteMoviePlaylist(body, baseUrl, provider, episodeId, mediaId, reqHost, entry) {
    const lines = body.split('\n');
    const encodedEp = encodeURIComponent(episodeId);
    const mediaQuery = mediaId ? `mediaId=${encodeURIComponent(mediaId)}` : '';
    const exp = Math.floor(Date.now() / 1000) + 6 * 3600;

    const buildSignedUrl = (pathPart, extraQuery = '') => {
        const sig = signStreamPath(pathPart, exp);
        const authQ = sig ? `sig=${sig}&exp=${exp}` : '';
        const q = [mediaQuery, extraQuery, authQ].filter(Boolean).join('&');
        return `http://${reqHost}${pathPart}${q ? `?${q}` : ''}`;
    };

    const resolveAbs = (ref) => assertSafeHttpsUrl(new URL(ref, baseUrl).toString()).toString();

    return lines.map((line) => {
        const trimmed = line.trim();
        if (!trimmed) return line;
        if (trimmed.startsWith('#')) {
            if (trimmed.startsWith('#EXT-X-MEDIA:') && trimmed.includes('URI="')) {
                return trimmed.replace(/URI="([^"]+)"/, (_, uri) => {
                    const abs = resolveAbs(uri);
                    const pathPart = `/movies/${provider}/stream/${encodedEp}/variant.m3u8`;
                    return `URI="${buildSignedUrl(pathPart, `u=${encodeURIComponent(abs)}`)}"`;
                });
            }
            return line;
        }

        const absUrl = resolveAbs(trimmed);
        if (trimmed.includes('.m3u8') || absUrl.includes('.m3u8')) {
            const pathPart = `/movies/${provider}/stream/${encodedEp}/variant.m3u8`;
            return buildSignedUrl(pathPart, `u=${encodeURIComponent(absUrl)}`);
        }

        const segId = entry.nextSegId++;
        entry.segments.set(segId, absUrl);
        const pathPart = `/movies/${provider}/stream/${encodedEp}/seg_${segId}.ts`;
        return buildSignedUrl(pathPart);
    }).join('\n');
}

async function fetchCinemetaJson(path) {
    const resp = await fetchHttpsUrl(`https://v3-cinemeta.strem.io${path}`);
    return JSON.parse(resp.body);
}

async function searchCinemeta(query) {
    const types = ['movie', 'series'];
    const out = [];
    for (const t of types) {
        try {
            const data = await fetchCinemetaJson(`/catalog/${t}/top/search=${encodeURIComponent(query)}.json`);
            for (const m of (data.metas || []).slice(0, 8)) {
                out.push({
                    id: m.id,
                    title: m.name,
                    url: null,
                    image: m.poster || null,
                    releaseDate: m.releaseInfo || null,
                    type: t === 'series' ? 'TV Series' : 'Movie',
                    provider: 'cinemeta'
                });
            }
        } catch (err) {
            console.warn(`[movies/search] cinemeta ${t} failed:`, err.message);
        }
    }
    return out;
}

function createMoviesRouter(port) {
    const router = express.Router();
    router.use(async (req, res, next) => {
        try {
            const p = String(req.query.provider || 'flixhq').split(',')[0].trim();
            await vpnClient.ensureVpnStarted(p);
            next();
        } catch (err) {
            res.status(502).json({ error: `VPN startup failed: ${err.message}` });
        }
    });

    router.get('/search', async (req, res) => {
        const q = String(req.query.q || '').trim();
        if (!q) return res.status(400).json({ error: 'Missing q parameter' });
        const providers = getEnabledProviders(req.query.provider);
        const aggregated = [];

        for (const pName of providers) {
            try {
                const custom = fmhyRegistry.get(pName);
                if (custom && typeof custom.search === 'function') {
                    aggregated.push(...await custom.search(q));
                    if (aggregated.length > 0 && !req.query.all) break;
                    continue;
                }
                const provider = createProviderInstance(pName);
                if (!provider) continue;
                const data = await provider.search(q);
                aggregated.push(...normalizeSearchResults(data && data.results, pName));
                if (aggregated.length > 0 && !req.query.all) break;
            } catch (err) {
                console.warn(`[movies/search] ${pName} failed:`, err.message);
            }
        }
        if (aggregated.length === 0) {
            aggregated.push(...await searchCinemeta(q));
        }
        return res.json({ results: aggregated });
    });

    router.get('/info', async (req, res) => {
        const id = String(req.query.id || '').trim();
        const providerName = String(req.query.provider || 'flixhq').trim().toLowerCase();
        if (!id) return res.status(400).json({ error: 'Missing id parameter' });

        const cacheKey = `${providerName}:${id}`;
        const cached = movieInfoCache.get(cacheKey);
        if (cached && Date.now() - cached.fetchedAt < 30 * 60 * 1000) {
            return res.json(cached.data);
        }

        try {
            const custom = fmhyRegistry.get(providerName);
            if (custom && typeof custom.fetchMediaInfo === 'function') {
                const info = await custom.fetchMediaInfo(id);
                movieInfoCache.set(cacheKey, { data: info, fetchedAt: Date.now() });
                return res.json(info);
            }
            if (providerName === 'cinemeta' || id.startsWith('tt')) {
                const mediaType = String(req.query.type || '').toLowerCase().includes('tv') ? 'series' : 'movie';
                const data = await fetchCinemetaJson(`/meta/${mediaType}/${encodeURIComponent(id)}.json`);
                const meta = data.meta || {};
                const episodes = mediaType === 'series'
                    ? (meta.videos || []).map((v) => ({ id: v.id, title: v.title || `Episode ${v.episode}`, number: v.episode, season: v.season }))
                    : [{ id: meta.id || id, title: meta.name || id, number: 1, season: 1 }];
                const info = { id: meta.id || id, title: meta.name || id, type: mediaType === 'series' ? 'TV Series' : 'Movie', releaseDate: meta.releaseInfo || null, episodes };
                movieInfoCache.set(cacheKey, { data: info, fetchedAt: Date.now() });
                return res.json(info);
            }
            const provider = createProviderInstance(providerName);
            if (!provider) return res.status(400).json({ error: `Unsupported provider: ${providerName}` });
            const info = await provider.fetchMediaInfo(id);
            movieInfoCache.set(cacheKey, { data: info, fetchedAt: Date.now() });
            return res.json(info);
        } catch (err) {
            return res.status(502).json({ error: err.message });
        }
    });

    router.get('/trending', async (req, res) => {
        const type = String(req.query.type || 'movie').toLowerCase();
        const providerName = String(req.query.provider || 'flixhq').toLowerCase();
        const cacheKey = `${providerName}:${type}`;
        const cached = movieTrendingCache.get(cacheKey);
        if (cached && Date.now() - cached.fetchedAt < 60 * 60 * 1000) {
            return res.json({ results: cached.results });
        }

        try {
            const provider = createProviderInstance(providerName) || new MOVIES.FlixHQ();
            let results = [];
            if (type === 'tv' && typeof provider.fetchTrendingTvShows === 'function') {
                results = await provider.fetchTrendingTvShows();
            } else if (typeof provider.fetchTrendingMovies === 'function') {
                results = await provider.fetchTrendingMovies();
            } else {
                const tmdb = new META.TMDB();
                const fallback = await tmdb.search('2025');
                results = (fallback && fallback.results) || [];
            }
            const normalized = normalizeSearchResults(results, providerName);
            if (normalized.length === 0) {
                const cType = type === 'tv' ? 'series' : 'movie';
                const cData = await fetchCinemetaJson(`/catalog/${cType}/top.json`);
                const cList = (cData.metas || []).slice(0, 20).map((m) => ({
                    id: m.id,
                    title: m.name,
                    url: null,
                    image: m.poster || null,
                    releaseDate: m.releaseInfo || null,
                    type: cType === 'series' ? 'TV Series' : 'Movie',
                    provider: 'cinemeta'
                }));
                movieTrendingCache.set(cacheKey, { results: cList, fetchedAt: Date.now() });
                return res.json({ results: cList });
            }
            movieTrendingCache.set(cacheKey, { results: normalized, fetchedAt: Date.now() });
            return res.json({ results: normalized });
        } catch (err) {
            try {
                const cType = type === 'tv' ? 'series' : 'movie';
                const cData = await fetchCinemetaJson(`/catalog/${cType}/top.json`);
                const cList = (cData.metas || []).slice(0, 20).map((m) => ({
                    id: m.id,
                    title: m.name,
                    url: null,
                    image: m.poster || null,
                    releaseDate: m.releaseInfo || null,
                    type: cType === 'series' ? 'TV Series' : 'Movie',
                    provider: 'cinemeta'
                }));
                return res.json({ results: cList });
            } catch {
                return res.status(502).json({ error: err.message });
            }
        }
    });

    router.get('/watch', async (req, res) => {
        const episodeId = String(req.query.episodeId || '').trim();
        const mediaId = String(req.query.mediaId || '').trim();
        const providerName = String(req.query.provider || 'flixhq').trim().toLowerCase();
        if (!episodeId) return res.status(400).json({ error: 'Missing episodeId parameter' });

        try {
            const entry = await resolveMovieEpisodeStream(providerName, episodeId, mediaId);
            const reqHost = req.get('host') || `127.0.0.1:${port}`;
            const exp = Math.floor(Date.now() / 1000) + 6 * 3600;
            const encodedEp = encodeURIComponent(episodeId);
            const masterPath = `/movies/${providerName}/stream/${encodedEp}/master.m3u8`;
            const sig = signStreamPath(masterPath, exp);
            const qParts = [
                mediaId ? `mediaId=${encodeURIComponent(mediaId)}` : '',
                sig ? `sig=${sig}&exp=${exp}` : ''
            ].filter(Boolean).join('&');

            const subtitles = (entry.subtitles || []).map((s, idx) => {
                const subPath = `/movies/${providerName}/stream/${encodedEp}/sub_${idx}.vtt`;
                const subSig = signStreamPath(subPath, exp);
                const subQ = [mediaId ? `mediaId=${encodeURIComponent(mediaId)}` : '', subSig ? `sig=${subSig}&exp=${exp}` : ''].filter(Boolean).join('&');
                return {
                    lang: s.lang || 'Unknown',
                    url: `http://${reqHost}${subPath}${subQ ? `?${subQ}` : ''}`
                };
            });

            return res.json({
                headers: { Referer: entry.referer },
                sources: entry.isM3U8
                    ? [{ url: `http://${reqHost}${masterPath}${qParts ? `?${qParts}` : ''}`, quality: 'auto', isM3U8: true }]
                    : entry.sources,
                directSources: entry.sources,
                subtitles
            });
        } catch (err) {
            return res.status(502).json({ error: err.message });
        }
    });

    router.get('/:provider/stream/:episodeId/master.m3u8', async (req, res) => {
        const { provider, episodeId } = req.params;
        const mediaId = String(req.query.mediaId || '').trim();
        try {
            const entry = await resolveMovieEpisodeStream(provider, episodeId, mediaId);
            const resp = await fetchHttpsUrl(entry.masterUrl, { Referer: entry.referer }, 5, provider);
            const reqHost = req.get('host') || `127.0.0.1:${port}`;
            const rewritten = rewriteMoviePlaylist(resp.body, entry.masterUrl, provider, episodeId, mediaId, reqHost, entry);
            res.setHeader('Content-Type', 'application/vnd.apple.mpegurl');
            res.setHeader('Access-Control-Allow-Origin', '*');
            return res.send(rewritten);
        } catch (err) {
            return res.status(502).send(`Error fetching movie master playlist: ${err.message}`);
        }
    });

    router.get('/:provider/stream/:episodeId/variant.m3u8', async (req, res) => {
        const { provider, episodeId } = req.params;
        const mediaId = String(req.query.mediaId || '').trim();
        const variantUrl = String(req.query.u || '').trim();
        if (!variantUrl) return res.status(400).send('Missing variant URL parameter');

        try {
            const entry = await resolveMovieEpisodeStream(provider, episodeId, mediaId);
            const resp = await fetchHttpsUrl(variantUrl, { Referer: entry.referer }, 5, provider);
            const reqHost = req.get('host') || `127.0.0.1:${port}`;
            const rewritten = rewriteMoviePlaylist(resp.body, variantUrl, provider, episodeId, mediaId, reqHost, entry);
            res.setHeader('Content-Type', 'application/vnd.apple.mpegurl');
            res.setHeader('Access-Control-Allow-Origin', '*');
            return res.send(rewritten);
        } catch (err) {
            return res.status(502).send(`Error fetching movie variant playlist: ${err.message}`);
        }
    });

    router.get('/:provider/stream/:episodeId/seg_:id.ts', async (req, res) => {
        const { provider, episodeId, id } = req.params;
        const mediaId = String(req.query.mediaId || '').trim();
        try {
            const entry = await resolveMovieEpisodeStream(provider, episodeId, mediaId);
            const segUrl = entry.segments.get(parseInt(id, 10));
            if (!segUrl) return res.status(404).send('Segment not found');
            const safeUrl = assertSafeHttpsUrl(segUrl).toString();
            const upstreamReq = require('https').get(safeUrl, {
                agent: httpsAgent,
                headers: { Referer: entry.referer, 'User-Agent': 'Mozilla/5.0 (Windows NT 10.0; Win64; x64)' }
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

    router.get('/:provider/stream/:episodeId/sub_:idx.vtt', async (req, res) => {
        const { provider, episodeId, idx } = req.params;
        const mediaId = String(req.query.mediaId || '').trim();
        try {
            const entry = await resolveMovieEpisodeStream(provider, episodeId, mediaId);
            const sub = (entry.subtitles || [])[parseInt(idx, 10)];
            if (!sub || !sub.url) return res.status(404).send('Subtitle not found');
            const resp = await fetchHttpsUrl(sub.url, { Referer: entry.referer }, 5, provider);
            res.setHeader('Content-Type', 'text/vtt; charset=utf-8');
            res.setHeader('Access-Control-Allow-Origin', '*');
            res.setHeader('Cache-Control', 'public, max-age=3600');
            return res.send(resp.body);
        } catch (err) {
            if (!res.headersSent) return res.status(502).send(err.message);
        }
    });

    return router;
}

module.exports = createMoviesRouter;
