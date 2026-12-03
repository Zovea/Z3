const test = require('node:test');
const assert = require('node:assert/strict');
const { launchUniClipper } = require('./bookmarklet');
const { decodeProtocolPayload, parseLaunchInput } = require('./launch_input');

test('browser bookmark launch carries fractional player time through generic protocol argv', () => {
    const page = { location: { href: 'https://www.youtube.com/watch?v=abc123&list=PL1&t=1' }, document: { querySelector: () => ({ currentTime: 95.25 }) } };
    launchUniClipper(page);
    const expected = { url: 'https://www.youtube.com/watch?v=abc123', timeSeconds: 95.25 };
    assert.deepEqual(decodeProtocolPayload(page.location.href), expected);
    assert.deepEqual(decodeProtocolPayload(page.location.href + '/'), expected);
    assert.deepEqual(parseLaunchInput(['electron.exe', page.location.href], false), expected);
    for (const time of ['-1', 'Infinity', 'NaN', 'junk', '']) assert.equal(decodeProtocolPayload('uniclipper://launch?url=https%3A%2F%2Fexample.com&time=' + time), null);
    assert.equal(decodeProtocolPayload('uniclipper://launch?url=javascript%3Aalert(1)&time=5'), null);
});

test('browser capture canonicalizes Shorts and youtu.be; other sites remain URL-only', () => {
    for (const url of ['https://youtu.be/abc123', 'https://www.youtube.com/shorts/abc123']) {
        const page = { location: { href: url }, document: { querySelector: () => ({ currentTime: 12.5 }) } };
        launchUniClipper(page);
        assert.deepEqual(decodeProtocolPayload(page.location.href), { url: 'https://www.youtube.com/watch?v=abc123', timeSeconds: 12.5 });
    }
    const page = { location: { href: 'https://www.twitch.tv/example' }, document: { querySelector: () => { throw Error('must not scrape another site'); } } };
    launchUniClipper(page);
    assert.deepEqual(decodeProtocolPayload(page.location.href), { url: 'https://www.twitch.tv/example', timeSeconds: null });
});
