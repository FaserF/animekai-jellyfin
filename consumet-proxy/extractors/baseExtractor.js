const { URL } = require('url');
const { assertSafeHttpsUrl, fetchHttpsUrl } = require('../security');

/**
 * Base contract modeled after CloudStream's ExtractorApi.
 * Every hoster extractor must only emit validated HTTPS HLS/MP4 URLs and WebVTT subtitles.
 */
class BaseExtractor {
    constructor(name, domains = [], priority = 50) {
        this.name = String(name).toLowerCase();
        this.domains = domains.map((d) => String(d).toLowerCase());
        this.priority = priority;
    }

    canHandle(embedUrl) {
        try {
            const u = assertSafeHttpsUrl(embedUrl);
            const host = u.hostname.toLowerCase();
            return this.domains.some((d) => host === d || host.endsWith(`.${d}`));
        } catch {
            return false;
        }
    }

    /**
     * Extracts playable HTTPS sources and subtitles from an embed URL.
     * Subclasses override this method.
     */
    async extract(_embedUrl, _referer = null) {
        return { sources: [], subtitles: [], headers: {} };
    }
}

/**
 * Universal, config-driven ExtractorApi registry with optional stream health probing and fallback.
 */
class ExtractorRegistry {
    constructor() {
        this.extractors = new Map();
    }

    register(extractor) {
        if (!extractor || !extractor.name) {
            throw new Error('Extractor instance must have a name');
        }
        this.extractors.set(extractor.name, extractor);
    }

    list() {
        return Array.from(this.extractors.values())
            .sort((a, b) => a.priority - b.priority)
            .map((e) => ({ name: e.name, domains: e.domains, priority: e.priority }));
    }

    get(name) {
        return this.extractors.get(String(name || '').toLowerCase()) || null;
    }

    findForUrl(embedUrl, allowlist = null) {
        const allowed = Array.isArray(allowlist) && allowlist.length > 0
            ? new Set(allowlist.map((n) => n.toLowerCase()))
            : null;
        return Array.from(this.extractors.values())
            .filter((e) => (!allowed || allowed.has(e.name)) && e.canHandle(embedUrl))
            .sort((a, b) => a.priority - b.priority);
    }

    sanitizeResult(result, extractorName) {
        const headers = (result && result.headers) || {};
        const sources = ((result && result.sources) || []).filter((s) => {
            if (!s || !s.url) return false;
            try {
                assertSafeHttpsUrl(s.url);
                return true;
            } catch {
                return false;
            }
        }).map((s) => ({
            url: s.url,
            quality: s.quality || 'auto',
            isM3U8: Boolean(s.isM3U8 || String(s.url).includes('.m3u8')),
            extractor: extractorName
        }));

        const subtitles = ((result && result.subtitles) || []).filter((sub) => {
            if (!sub || !sub.url) return false;
            try {
                assertSafeHttpsUrl(sub.url);
                return true;
            } catch {
                return false;
            }
        }).map((sub) => ({
            url: sub.url,
            lang: sub.lang || 'English'
        }));

        return { headers, sources, subtitles };
    }

    async probeSource(sourceUrl, headers = {}) {
        try {
            const resp = await fetchHttpsUrl(sourceUrl, { Range: 'bytes=0-511', ...headers }, 2);
            return resp.status >= 200 && resp.status < 400;
        } catch {
            return false;
        }
    }

    /**
     * Resolves an array of embed links (or direct source objects) using matching extractors,
     * optionally probing stream health and falling back to the next working hoster.
     */
    async resolveWithFallback(candidates = [], options = {}) {
        const allowlist = options.enabledExtractors || null;
        const probeHealth = Boolean(options.probeHealth);
        const errors = [];

        for (const candidate of candidates) {
            const embedUrl = typeof candidate === 'string' ? candidate : candidate && candidate.url;
            const referer = typeof candidate === 'object' && candidate ? candidate.referer : null;
            if (!embedUrl) continue;

            try {
                assertSafeHttpsUrl(embedUrl);
            } catch (err) {
                errors.push({ url: embedUrl, error: err.message });
                continue;
            }

            if (candidate && candidate.isDirect) {
                const sanitized = this.sanitizeResult({ sources: [candidate], headers: candidate.headers || {} }, 'direct');
                if (sanitized.sources.length > 0 && (!probeHealth || await this.probeSource(sanitized.sources[0].url, sanitized.headers))) {
                    return { ...sanitized, errors };
                }
                continue;
            }

            const handlers = this.findForUrl(embedUrl, allowlist);
            for (const handler of handlers) {
                try {
                    const raw = await handler.extract(embedUrl, referer);
                    const sanitized = this.sanitizeResult(raw, handler.name);
                    if (sanitized.sources.length === 0) continue;

                    if (!probeHealth) {
                        return { ...sanitized, errors };
                    }
                    const healthy = await this.probeSource(sanitized.sources[0].url, sanitized.headers);
                    if (healthy) {
                        return { ...sanitized, errors };
                    }
                    errors.push({ extractor: handler.name, url: embedUrl, error: 'Stream health probe failed' });
                } catch (err) {
                    errors.push({ extractor: handler.name, url: embedUrl, error: err.message });
                }
            }
        }

        return { headers: {}, sources: [], subtitles: [], errors };
    }
}

module.exports = { BaseExtractor, ExtractorRegistry };
