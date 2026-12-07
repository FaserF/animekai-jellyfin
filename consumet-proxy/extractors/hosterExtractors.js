const crypto = require('crypto');
const { URL } = require('url');
const { BaseExtractor, ExtractorRegistry } = require('./baseExtractor');
const { fetchHttpsUrl } = require('../security');

/**
 * Unpacks Dean Edwards p,a,c,k,e,d obfuscated JavaScript blocks commonly used by StreamWish/Filemoon/VidHide.
 */
function unpackPacker(packedCode) {
    const match = packedCode.match(/eval\(function\(p,a,c,k,e,[dr]\)\{[\s\S]*?\}\('([\s\S]*?)',\s*(\d+),\s*(\d+),\s*'([^']*)'\.split\('\|'\)/);
    if (!match) return packedCode;
    let [, payload, radixStr, countStr, symStr] = match;
    const radix = parseInt(radixStr, 10);
    let count = parseInt(countStr, 10);
    const symbols = symStr.split('|');

    const encode = (c) => {
        const prefix = c < radix ? '' : encode(Math.floor(c / radix));
        const rem = c % radix;
        return prefix + (rem > 35 ? String.fromCharCode(rem + 29) : rem.toString(36));
    };

    const dict = {};
    while (count--) {
        const key = encode(count);
        dict[key] = symbols[count] || key;
    }
    return payload.replace(/\b\w+\b/g, (word) => dict[word] || word);
}

function extractM3u8AndSubtitles(html, referer) {
    const sources = [];
    const seen = new Set();
    const m3u8Matches = html.match(/https:\/\/[^"'\s\\<>]+\.m3u8[^"'\s\\<>]*/gi) || [];
    for (const rawUrl of m3u8Matches) {
        const clean = rawUrl.replace(/\\u0026/g, '&').replace(/\\/g, '');
        if (!seen.has(clean)) {
            seen.add(clean);
            sources.push({ url: clean, quality: 'auto', isM3U8: true });
        }
    }
    const mp4Matches = html.match(/https:\/\/[^"'\s\\<>]+\.mp4[^"'\s\\<>]*/gi) || [];
    for (const rawUrl of mp4Matches) {
        const clean = rawUrl.replace(/\\u0026/g, '&').replace(/\\/g, '');
        if (!seen.has(clean)) {
            seen.add(clean);
            sources.push({ url: clean, quality: '720p', isM3U8: false });
        }
    }
    const subtitles = [];
    const subRegex = /file["']?\s*:\s*["'](https:\/\/[^"']+\.(?:vtt|srt))["'][^}]*label["']?\s*:\s*["']([^"']+)["']/gi;
    let m;
    while ((m = subRegex.exec(html)) !== null) {
        subtitles.push({ url: m[1], lang: m[2] });
    }
    return { sources, subtitles, headers: referer ? { Referer: referer } : {} };
}

class PackedHlsExtractor extends BaseExtractor {
    async extract(embedUrl, referer = null) {
        const origin = new URL(embedUrl).origin + '/';
        const resp = await fetchHttpsUrl(embedUrl, { Referer: referer || origin }, 3);
        const unpacked = unpackPacker(resp.body);
        return extractM3u8AndSubtitles(`${resp.body}\n${unpacked}`, origin);
    }
}

class Mp4uploadExtractor extends BaseExtractor {
    constructor() {
        super('mp4upload', ['mp4upload.com', 'www.mp4upload.com'], 30);
    }

    async extract(embedUrl, referer = null) {
        const origin = 'https://www.mp4upload.com/';
        const resp = await fetchHttpsUrl(embedUrl, { Referer: referer || origin }, 3);
        const unpacked = unpackPacker(resp.body);
        const combined = `${resp.body}\n${unpacked}`;
        const match = combined.match(/player\.src\(["'](https:\/\/[^"']+\.mp4[^"']*)["']\)/i)
            || combined.match(/src:\s*["'](https:\/\/[^"']+\.mp4[^"']*)["']/i);
        if (!match) return { sources: [], subtitles: [], headers: {} };
        return {
            sources: [{ url: match[1], quality: '1080p', isM3U8: false }],
            subtitles: [],
            headers: { Referer: origin }
        };
    }
}

class DoodStreamExtractor extends BaseExtractor {
    constructor() {
        super('doodstream', ['dood.to', 'dood.la', 'dood.so', 'dood.ws', 'dood.pm', 'dood.wf', 'doodstream.com', 'ds2play.com'], 40);
    }

    async extract(embedUrl, referer = null) {
        const u = new URL(embedUrl);
        const base = u.origin;
        const resp = await fetchHttpsUrl(embedUrl, { Referer: referer || `${base}/` }, 3);
        const passMatch = resp.body.match(/\$\.get\(['"](\/pass_md5\/[^'"]+)['"]/);
        if (!passMatch) return { sources: [], subtitles: [], headers: {} };

        const passPath = passMatch[1];
        const token = passPath.split('/').pop();
        const passResp = await fetchHttpsUrl(`${base}${passPath}`, { Referer: embedUrl }, 2);
        const randomChars = crypto.randomBytes(5).toString('hex');
        const finalUrl = `${passResp.body.trim()}${randomChars}?token=${encodeURIComponent(token)}&expiry=${Date.now()}`;
        return {
            sources: [{ url: finalUrl, quality: '720p', isM3U8: false }],
            subtitles: [],
            headers: { Referer: `${base}/` }
        };
    }
}

function createDefaultExtractorRegistry() {
    const registry = new ExtractorRegistry();
    registry.register(new PackedHlsExtractor('streamwish', ['streamwish.to', 'streamwish.com', 'wishembed.pro', 'awish.pro', 'sfastwish.com', 'flaswish.com'], 10));
    registry.register(new PackedHlsExtractor('vidhide', ['vidhide.com', 'vidhidepro.com', 'vidhidevip.com', 'dhtpre.com', 'peytonepre.com'], 15));
    registry.register(new PackedHlsExtractor('filemoon', ['filemoon.sx', 'filemoon.to', 'filemoon.in', 'filemoon.nl', 'moonmov.pro'], 20));
    registry.register(new PackedHlsExtractor('megacloud', ['megacloud.tv', 'megacloud.blog', 'rapid-cloud.co', 'vidcloud.blog'], 5));
    registry.register(new Mp4uploadExtractor());
    registry.register(new DoodStreamExtractor());
    return registry;
}

module.exports = {
    unpackPacker,
    extractM3u8AndSubtitles,
    PackedHlsExtractor,
    Mp4uploadExtractor,
    DoodStreamExtractor,
    createDefaultExtractorRegistry
};
