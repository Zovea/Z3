// Browser-only capture. The desktop receives a URL plus generic seconds.
// Paste the function body as a javascript: bookmark (README contains that form).
function launchUniClipper(page = window) {
    let url = new URL(page.location.href);
    let timeSeconds = null;
    const host = url.hostname.toLowerCase().replace(/^www\./, '');
    if (host === 'youtube.com' || host.endsWith('.youtube.com') || host === 'youtu.be') {
        const video = page.document.querySelector('video');
        if (video && Number.isFinite(video.currentTime) && video.currentTime >= 0) timeSeconds = video.currentTime;
        const id = host === 'youtu.be' ? url.pathname.slice(1) : url.searchParams.get('v') || url.pathname.match(/^\/(?:shorts|live|embed)\/([^/]+)/)?.[1];
        if (id) url = new URL('https://www.youtube.com/watch?v=' + encodeURIComponent(id));
    }
    const query = new URLSearchParams({ url: url.href });
    if (timeSeconds !== null) query.set('time', String(timeSeconds));
    page.location.href = 'uniclipper://launch?' + query;
}

if (typeof module !== 'undefined') module.exports = { launchUniClipper };
