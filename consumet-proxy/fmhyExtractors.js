const { assertSafeHttpsUrl, fetchHttpsUrl } = require('./security');

/**
 * Registry for Tier-2 FMHY HTTPS/HLS/MP4 API providers (strictly zero-torrent, zero-webscraping, TLS-only).
 */
class FmhyExtractorRegistry {
    constructor() {
        this.adapters = new Map();
    }

    register(name, adapter) {
        this.adapters.set(String(name).toLowerCase(), adapter);
    }

    list() {
        return Array.from(this.adapters.keys());
    }

    get(name) {
        return this.adapters.get(String(name || '').toLowerCase()) || null;
    }

    /**
     * Filters any extractor output so only valid HTTPS HLS/MP4 sources and HTTPS subtitles survive.
     */
    sanitizeWatchPayload(payload) {
        const sources = (payload.sources || []).filter((s) => {
            if (!s || !s.url) return false;
            try {
                assertSafeHttpsUrl(s.url);
                return true;
            } catch {
                return false;
            }
        });
        const subtitles = (payload.subtitles || []).filter((sub) => {
            if (!sub || !sub.url) return false;
            try {
                assertSafeHttpsUrl(sub.url);
                return true;
            } catch {
                return false;
            }
        });
        return { ...payload, sources, subtitles };
    }
}

const registry = new FmhyExtractorRegistry();

// Official Archive.org JSON API adapter (FMHY Film Archives / Public Domain — zero webscraping)
registry.register('archive', {
    async search(query) {
        const url = `https://archive.org/advancedsearch.php?q=${encodeURIComponent(query)}+AND+mediatype%3Amovies+AND+format%3A%22MPEG4%22&fl[]=identifier,title,year&rows=8&output=json`;
        const resp = await fetchHttpsUrl(url);
        const data = JSON.parse(resp.body);
        return ((data.response && data.response.docs) || []).map((d) => ({
            id: d.identifier,
            title: d.title || d.identifier,
            url: `https://archive.org/details/${encodeURIComponent(d.identifier)}`,
            image: `https://archive.org/services/img/${encodeURIComponent(d.identifier)}`,
            releaseDate: d.year ? String(d.year) : null,
            type: 'Movie',
            provider: 'archive'
        }));
    },
    async fetchMediaInfo(id) {
        const resp = await fetchHttpsUrl(`https://archive.org/metadata/${encodeURIComponent(id)}`);
        const data = JSON.parse(resp.body);
        const meta = data.metadata || {};
        return {
            id,
            title: meta.title || id,
            type: 'Movie',
            releaseDate: meta.year ? String(meta.year) : null,
            episodes: [{ id, title: meta.title || id, number: 1, season: 1 }]
        };
    },
    async fetchEpisodeSources(episodeId) {
        const resp = await fetchHttpsUrl(`https://archive.org/metadata/${encodeURIComponent(episodeId)}`);
        const data = JSON.parse(resp.body);
        const files = data.files || [];
        const mp4 = files.find((f) => f.name && f.name.endsWith('.mp4') && (!f.format || f.format.includes('MPEG4')))
            || files.find((f) => f.name && f.name.endsWith('.mp4'));
        if (!mp4) return { sources: [], subtitles: [] };
        const server = data.d1 || 'archive.org';
        const dir = data.dir || `/download/${episodeId}`;
        const url = `https://${server}${dir}/${encodeURIComponent(mp4.name).replace(/%2F/g, '/')}`;
        return {
            headers: { Referer: 'https://archive.org/' },
            sources: [{ url, quality: '720p', isM3U8: false }],
            subtitles: []
        };
    }
});

module.exports = registry;
