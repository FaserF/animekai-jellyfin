const express = require('express');
const { ANIME, MOVIES } = require('@consumet/extensions');
const { createDefaultExtractorRegistry } = require('../extractors/hosterExtractors');
const fmhyRegistry = require('../fmhyExtractors');
const vpnClient = require('../vpnClient');
const { assertSafeHttpsUrl } = require('../security');

const DEFAULT_ANIME_PROVIDERS = ['hianime'];
const DEFAULT_MOVIE_PROVIDERS = ['flixhq', 'sflix', 'himovies', 'goku', 'dramacool'];
const OPTIONAL_ANIME_PROVIDERS = ['animepahe'];

function parseCsvList(raw, fallback) {
    if (!raw || !String(raw).trim()) return [...fallback];
    return String(raw).split(',').map((s) => s.trim().toLowerCase()).filter(Boolean);
}

function createConsumetProvider(name) {
    let inst = null;
    switch (name) {
        case 'hianime':
        case 'zoro':
            inst = new ANIME.Hianime();
            break;
        case 'animepahe':
            inst = new ANIME.AnimePahe();
            break;
        case 'flixhq':
            inst = new MOVIES.FlixHQ();
            break;
        case 'sflix':
            inst = new MOVIES.SFlix();
            break;
        case 'himovies':
            inst = new MOVIES.HiMovies();
            break;
        case 'goku':
            inst = new MOVIES.Goku();
            break;
        case 'dramacool':
            inst = new MOVIES.DramaCool();
            break;
        default:
            return null;
    }
    const agent = vpnClient.getHttpsAgent(name);
    if (agent && inst.client && inst.client.defaults) {
        inst.client.defaults.httpsAgent = agent;
    }
    return inst;
}

class CloudStreamRegistry {
    constructor(extractorRegistry = createDefaultExtractorRegistry()) {
        this.extractorRegistry = extractorRegistry;
        this.feedCache = new Map();
    }

    getConfig(query = {}) {
        const defaultProviders = [...DEFAULT_ANIME_PROVIDERS, ...DEFAULT_MOVIE_PROVIDERS];
        const envProviders = parseCsvList(process.env.CS_ENABLED_PROVIDERS, defaultProviders);
        const providers = query.providers ? parseCsvList(query.providers, envProviders) : envProviders;
        const extractors = query.extractors
            ? parseCsvList(query.extractors, [])
            : parseCsvList(process.env.CS_ENABLED_EXTRACTORS, []);
        const autoFallback = query.fallback !== undefined
            ? String(query.fallback).toLowerCase() === 'true'
            : String(process.env.CS_AUTO_FALLBACK || 'false').toLowerCase() === 'true';
        return { providers, extractors, autoFallback };
    }

    inferMediaType(providerName, itemType) {
        if (itemType) return String(itemType);
        if (DEFAULT_ANIME_PROVIDERS.includes(providerName) || OPTIONAL_ANIME_PROVIDERS.includes(providerName)) {
            return 'Anime';
        }
        return 'Movie';
    }

    async searchProvider(providerName, query) {
        await vpnClient.ensureVpnStarted(providerName);
        const fmhy = fmhyRegistry.get(providerName);
        if (fmhy) {
            return await fmhy.search(query);
        }
        const inst = createConsumetProvider(providerName);
        if (!inst) return [];
        const res = await inst.search(query);
        return (res.results || []).map((r) => ({
            id: r.id,
            title: r.title,
            url: r.url || null,
            image: r.image || null,
            releaseDate: r.releaseDate || null,
            type: this.inferMediaType(providerName, r.type),
            provider: providerName
        }));
    }

    async fetchFeed(providerName, category = 'trending', page = 1) {
        const cacheKey = `${providerName}:${category}:${page}`;
        const cached = this.feedCache.get(cacheKey);
        if (cached && Date.now() - cached.ts < 30 * 60 * 1000) {
            return cached.items;
        }
        await vpnClient.ensureVpnStarted(providerName);
        const inst = createConsumetProvider(providerName);
        if (!inst) return [];

        let raw = [];
        if (providerName === 'hianime' || providerName === 'zoro') {
            if (category === 'airing' && inst.fetchTopAiring) raw = (await inst.fetchTopAiring(page)).results || [];
            else if (category === 'popular' && inst.fetchMostPopular) raw = (await inst.fetchMostPopular(page)).results || [];
            else if (inst.fetchTopAiring) raw = (await inst.fetchTopAiring(page)).results || [];
        } else if (category === 'trending' && inst.fetchTrendingMovies) {
            raw = await inst.fetchTrendingMovies();
        } else if (inst.fetchRecentMovies) {
            raw = await inst.fetchRecentMovies();
        }

        const items = (raw || []).map((r) => ({
            id: r.id,
            title: r.title,
            url: r.url || null,
            image: r.image || null,
            releaseDate: r.releaseDate || null,
            type: this.inferMediaType(providerName, r.type),
            provider: providerName
        }));
        this.feedCache.set(cacheKey, { ts: Date.now(), items });
        return items;
    }

    async fetchInfo(providerName, id) {
        await vpnClient.ensureVpnStarted(providerName);
        const fmhy = fmhyRegistry.get(providerName);
        if (fmhy) return await fmhy.fetchMediaInfo(id);

        const inst = createConsumetProvider(providerName);
        if (!inst) throw new Error(`Unknown provider: ${providerName}`);
        const info = typeof inst.fetchAnimeInfo === 'function'
            ? await inst.fetchAnimeInfo(id)
            : await inst.fetchMediaInfo(id);
        return {
            id: info.id || id,
            title: info.title,
            description: info.description || '',
            image: info.image || null,
            genres: info.genres || [],
            releaseDate: info.releaseDate || null,
            type: this.inferMediaType(providerName, info.type),
            provider: providerName,
            episodes: (info.episodes || []).map((ep, idx) => ({
                id: ep.id,
                title: ep.title || `Episode ${ep.number || idx + 1}`,
                number: ep.number || idx + 1,
                season: ep.season || 1
            }))
        };
    }

    async watchEpisode(providerName, episodeId, mediaId, options = {}) {
        await vpnClient.ensureVpnStarted(providerName);
        const fmhy = fmhyRegistry.get(providerName);
        let raw;
        if (fmhy) {
            raw = await fmhy.fetchEpisodeSources(episodeId, mediaId);
        } else {
            const inst = createConsumetProvider(providerName);
            if (!inst) throw new Error(`Unknown provider: ${providerName}`);
            raw = mediaId
                ? await inst.fetchEpisodeSources(episodeId, mediaId)
                : await inst.fetchEpisodeSources(episodeId);
        }

        const directSources = (raw.sources || []).filter((s) => {
            try { assertSafeHttpsUrl(s.url); return true; } catch { return false; }
        }).map((s) => ({
            url: s.url,
            quality: s.quality || 'auto',
            isM3U8: Boolean(s.isM3U8 || String(s.url).includes('.m3u8')),
            extractor: providerName
        }));

        const subtitles = (raw.subtitles || []).filter((sub) => {
            try { assertSafeHttpsUrl(sub.url); return true; } catch { return false; }
        });

        if (directSources.length > 0 && !options.autoFallback) {
            return { provider: providerName, headers: raw.headers || {}, sources: directSources, subtitles, fallbackUsed: false };
        }

        const candidates = [
            ...directSources.map((s) => ({ ...s, isDirect: true, headers: raw.headers || {} })),
            ...(raw.embeds || [])
        ];
        if (candidates.length > 0 && options.autoFallback) {
            const resolved = await this.extractorRegistry.resolveWithFallback(candidates, {
                enabledExtractors: options.extractors,
                probeHealth: true
            });
            if (resolved.sources.length > 0) {
                return {
                    provider: providerName,
                    headers: resolved.headers,
                    sources: resolved.sources,
                    subtitles: subtitles.length > 0 ? subtitles : resolved.subtitles,
                    fallbackUsed: true,
                    errors: resolved.errors
                };
            }
        }

        return { provider: providerName, headers: raw.headers || {}, sources: directSources, subtitles, fallbackUsed: false };
    }
}

function createCloudStreamRouter() {
    const router = express.Router();
    const cs = new CloudStreamRegistry();

    router.get('/config', (req, res) => {
        const cfg = cs.getConfig(req.query);
        res.json({
            ...cfg,
            supportedProviders: [...DEFAULT_ANIME_PROVIDERS, ...OPTIONAL_ANIME_PROVIDERS, ...DEFAULT_MOVIE_PROVIDERS, ...fmhyRegistry.list()],
            registeredExtractors: cs.extractorRegistry.list()
        });
    });

    router.get('/feeds', async (req, res) => {
        const cfg = cs.getConfig(req.query);
        const category = String(req.query.category || 'trending').toLowerCase();
        const typeFilter = String(req.query.type || 'all').toLowerCase();
        const page = Math.max(1, parseInt(req.query.page || '1', 10) || 1);

        const targetProviders = cfg.providers.filter((p) => {
            if (typeFilter === 'anime') return DEFAULT_ANIME_PROVIDERS.includes(p) || OPTIONAL_ANIME_PROVIDERS.includes(p);
            if (typeFilter === 'movie' || typeFilter === 'tv') return !DEFAULT_ANIME_PROVIDERS.includes(p) && !OPTIONAL_ANIME_PROVIDERS.includes(p);
            return true;
        });

        const settled = await Promise.allSettled(targetProviders.map((p) => cs.fetchFeed(p, category, page)));
        const results = settled.flatMap((s) => (s.status === 'fulfilled' ? s.value : []));
        res.json({ category, type: typeFilter, page, results });
    });

    router.get('/search', async (req, res) => {
        const q = String(req.query.q || '').trim();
        if (!q) return res.status(400).json({ error: 'Missing query parameter q' });
        const cfg = cs.getConfig(req.query);
        const typeFilter = String(req.query.type || 'all').toLowerCase();

        const targetProviders = cfg.providers.filter((p) => {
            if (typeFilter === 'anime') return DEFAULT_ANIME_PROVIDERS.includes(p) || OPTIONAL_ANIME_PROVIDERS.includes(p);
            if (typeFilter === 'movie' || typeFilter === 'tv') return !DEFAULT_ANIME_PROVIDERS.includes(p) && !OPTIONAL_ANIME_PROVIDERS.includes(p);
            return true;
        });

        const settled = await Promise.allSettled(targetProviders.map((p) => cs.searchProvider(p, q)));
        const results = settled.flatMap((s) => (s.status === 'fulfilled' ? s.value : []));
        res.json({ query: q, results });
    });

    router.get('/info', async (req, res) => {
        const provider = String(req.query.provider || 'hianime').toLowerCase();
        const id = String(req.query.id || '').trim();
        if (!id) return res.status(400).json({ error: 'Missing query parameter id' });
        try {
            const info = await cs.fetchInfo(provider, id);
            res.json(info);
        } catch (err) {
            res.status(502).json({ error: err.message });
        }
    });

    router.get('/watch', async (req, res) => {
        const provider = String(req.query.provider || 'hianime').toLowerCase();
        const episodeId = String(req.query.episodeId || '').trim();
        const mediaId = req.query.mediaId ? String(req.query.mediaId).trim() : null;
        if (!episodeId) return res.status(400).json({ error: 'Missing query parameter episodeId' });
        const cfg = cs.getConfig(req.query);
        try {
            const data = await cs.watchEpisode(provider, episodeId, mediaId, cfg);
            res.json(data);
        } catch (err) {
            res.status(502).json({ error: err.message });
        }
    });

    return router;
}

module.exports = { CloudStreamRegistry, createCloudStreamRouter };
