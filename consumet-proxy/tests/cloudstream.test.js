const test = require('node:test');
const assert = require('node:assert/strict');
const { BaseExtractor, ExtractorRegistry } = require('../extractors/baseExtractor');
const { unpackPacker, extractM3u8AndSubtitles, createDefaultExtractorRegistry } = require('../extractors/hosterExtractors');
const { CloudStreamRegistry } = require('../providers/cloudstreamRegistry');

test('ExtractorRegistry rejects non-HTTPS and magnet URLs', async () => {
    const registry = new ExtractorRegistry();
    const res = await registry.resolveWithFallback([
        'magnet:?xt=urn:btih:123456',
        'http://insecure.example.com/embed/1'
    ]);
    assert.equal(res.sources.length, 0);
    assert.equal(res.errors.length, 2);
});

test('ExtractorRegistry falls back to next working hoster extractor', async () => {
    class FailingExtractor extends BaseExtractor {
        async extract() { throw new Error('403 Forbidden'); }
    }
    class WorkingExtractor extends BaseExtractor {
        async extract() {
            return {
                sources: [{ url: 'https://cdn.example.com/master.m3u8', quality: '1080p', isM3U8: true }],
                subtitles: [{ url: 'https://cdn.example.com/en.vtt', lang: 'English' }],
                headers: { Referer: 'https://good.example.com/' }
            };
        }
    }

    const registry = new ExtractorRegistry();
    registry.register(new FailingExtractor('bad', ['bad.example.com'], 1));
    registry.register(new WorkingExtractor('good', ['good.example.com'], 2));

    const res = await registry.resolveWithFallback([
        'https://bad.example.com/e/1',
        'https://good.example.com/e/2'
    ]);
    assert.equal(res.sources.length, 1);
    assert.equal(res.sources[0].extractor, 'good');
    assert.equal(res.sources[0].url, 'https://cdn.example.com/master.m3u8');
    assert.equal(res.subtitles.length, 1);
    assert.equal(res.errors.length, 1);
});

test('ExtractorRegistry respects enabledExtractors allowlist', async () => {
    const registry = createDefaultExtractorRegistry();
    const matchesAll = registry.findForUrl('https://streamwish.to/e/abc');
    assert.equal(matchesAll.length, 1);
    assert.equal(matchesAll[0].name, 'streamwish');

    const matchesFiltered = registry.findForUrl('https://streamwish.to/e/abc', ['filemoon']);
    assert.equal(matchesFiltered.length, 0);
});

test('extractM3u8AndSubtitles parses HLS and WebVTT links', () => {
    const html = `
      sources: [{file: "https://cdn.test.com/hls/index.m3u8"}],
      tracks: [{file: "https://cdn.test.com/subs/eng.vtt", label: "English"}]
    `;
    const parsed = extractM3u8AndSubtitles(html, 'https://streamwish.to/');
    assert.equal(parsed.sources.length, 1);
    assert.equal(parsed.sources[0].isM3U8, true);
    assert.equal(parsed.subtitles.length, 1);
    assert.equal(parsed.subtitles[0].lang, 'English');
});

test('unpackPacker passes through non-packed code untouched', () => {
    const plain = 'var x = "https://cdn.test.com/video.mp4";';
    assert.equal(unpackPacker(plain), plain);
});

test('CloudStreamRegistry preserves current defaults unless overridden', () => {
    const cs = new CloudStreamRegistry();
    const defaults = cs.getConfig({});
    assert.equal(defaults.autoFallback, false);
    assert.deepEqual(defaults.providers, ['hianime', 'flixhq', 'sflix', 'himovies', 'goku', 'dramacool']);
    assert.deepEqual(defaults.extractors, []);

    const overridden = cs.getConfig({
        providers: 'hianime,animepahe',
        extractors: 'megacloud,streamwish',
        fallback: 'true'
    });
    assert.equal(overridden.autoFallback, true);
    assert.deepEqual(overridden.providers, ['hianime', 'animepahe']);
    assert.deepEqual(overridden.extractors, ['megacloud', 'streamwish']);
});
