/**
 * Media Policy Module
 * Pure, testable policies for stream selection, remote clipping selectors/codecs,
 * and local video encoding parameters.
 */

const REMOTE_SELECTOR_FALLBACKS = Object.freeze(['bv*+ba/b', 'b', 'best']);

function getRemoteSelectors() {
    return [...REMOTE_SELECTOR_FALLBACKS];
}

function getRemoteVideoCodecArgs() {
    return ['-c', 'copy'];
}

function getRemoteVideoFallbackCodecArgs() {
    return ['-c:v', 'libx264', '-preset', 'faster', '-crf', '30', '-c:a', 'aac', '-b:a', '128k'];
}

function getLocalVideoCodecArgs() {
    return ['-c:v', 'libx264', '-preset', 'faster', '-crf', '30', '-c:a', 'aac', '-b:a', '128k'];
}

/**
 * Calculates a numerical total-bitrate metric (tbr) for a format object.
 */
function getFormatTbr(fmt) {
    if (!fmt) return 0;
    if (typeof fmt.tbr === 'number' && fmt.tbr > 0) {
        return fmt.tbr;
    }
    const vbr = typeof fmt.vbr === 'number' ? fmt.vbr : 0;
    const abr = typeof fmt.abr === 'number' ? fmt.abr : 0;
    if (vbr + abr > 0) {
        return vbr + abr;
    }
    if (typeof fmt.height === 'number' && fmt.height > 0) {
        return fmt.height;
    }
    return 0;
}

/**
 * Pick format with highest tbr from a candidate list.
 */
function pickHighestTbrFormat(candidates) {
    if (!candidates || candidates.length === 0) return null;
    let best = candidates[0];
    let bestTbr = getFormatTbr(best);

    for (let i = 1; i < candidates.length; i++) {
        const cand = candidates[i];
        const candTbr = getFormatTbr(cand);
        if (candTbr > bestTbr) {
            best = cand;
            bestTbr = candTbr;
        }
    }
    return best;
}

function withCompanionAudio(preview, chosen, formats) {
    if (!chosen || chosen.acodec !== 'none') return preview;
    const audio = formats.filter(fmt =>
        (fmt.protocol === 'https' || fmt.protocol === 'http') &&
        fmt.vcodec === 'none' && fmt.acodec && fmt.acodec !== 'none' && fmt.url
    );
    const m4a = audio.filter(fmt => fmt.ext === 'm4a');
    const best = pickHighestTbrFormat(m4a.length > 0 ? m4a : audio);
    return best ? { ...preview, audio_url: best.url } : preview;
}

/**
 * Pure preview stream selector logic.
 * Priority 1: Direct combined (http/https, vcodec != 'none', acodec != 'none', url present) -> pick highest tbr
 * Priority 2: Direct MP4 / http (http/https, format_id starts with 'http-' or ext === 'mp4', url present, not m3u8) -> pick highest tbr
 * Priority 3: HLS video (protocol m3u8 or url includes .m3u8 or ext === 'm3u8') -> pick highest tbr
 * Priority 4: Any format with vcodec != 'none' & url present -> pick highest tbr
 * Fallback: json.url or json.manifest_url
 *
 * Returns { title, stream_url, duration, is_hls }
 */
function selectPreviewStream(ytDlpJson) {
    if (!ytDlpJson) {
        return {
            title: 'Unknown Title',
            stream_url: '',
            duration: 0,
            is_hls: false,
            is_live: false
        };
    }

    const title = ytDlpJson.title || 'Unknown Title';
    const duration = ytDlpJson.duration || 0;
    const isLive = ytDlpJson.is_live === true || ytDlpJson.live_status === 'is_live';
    const formats = Array.isArray(ytDlpJson.formats) ? ytDlpJson.formats : [];

    const cat1 = formats.filter(fmt => 
        (fmt.protocol === 'https' || fmt.protocol === 'http') &&
        fmt.vcodec && fmt.vcodec !== 'none' &&
        fmt.acodec && fmt.acodec !== 'none' &&
        fmt.url
    );

    if (cat1.length > 0) {
        const chosen = pickHighestTbrFormat(cat1);
        return {
            title,
            stream_url: chosen.url,
            duration,
            is_hls: false,
            is_live: isLive
        };
    }

    const cat2 = formats.filter(fmt => 
        (fmt.protocol === 'https' || fmt.protocol === 'http') &&
        ((fmt.format_id && String(fmt.format_id).startsWith('http-')) || fmt.ext === 'mp4') &&
        fmt.url &&
        !fmt.url.includes('.m3u8')
    );

    if (cat2.length > 0) {
        const chosen = pickHighestTbrFormat(cat2);
        return withCompanionAudio({
            title,
            stream_url: chosen.url,
            duration,
            is_hls: false,
            is_live: isLive
        }, chosen, formats);
    }

    const cat3 = formats.filter(fmt => {
        const isHls = (fmt.protocol && fmt.protocol.includes('m3u8')) ||
            (fmt.url && fmt.url.includes('.m3u8')) ||
            fmt.ext === 'm3u8';
        return isHls && fmt.vcodec && fmt.vcodec !== 'none' && fmt.url;
    });

    if (cat3.length > 0) {
        const chosen = pickHighestTbrFormat(cat3);
        return withCompanionAudio({
            title,
            stream_url: chosen.url,
            duration,
            is_hls: true,
            is_live: isLive
        }, chosen, formats);
    }

    const cat4 = formats.filter(fmt =>
        fmt.vcodec && fmt.vcodec !== 'none' && fmt.url
    );

    if (cat4.length > 0) {
        const chosen = pickHighestTbrFormat(cat4);
        const isHls = (chosen.protocol && chosen.protocol.includes('m3u8')) ||
            (chosen.url && chosen.url.includes('.m3u8'));
        return withCompanionAudio({
            title,
            stream_url: chosen.url,
            duration,
            is_hls: !!isHls,
            is_live: isLive
        }, chosen, formats);
    }

    const fallbackUrl = ytDlpJson.url || ytDlpJson.manifest_url || '';
    const isHls = fallbackUrl.includes('.m3u8') || (ytDlpJson.protocol && ytDlpJson.protocol.includes('m3u8'));

    return {
        title,
        stream_url: fallbackUrl,
        duration,
        is_hls: !!isHls,
        is_live: isLive
    };
}

module.exports = {
    REMOTE_SELECTOR_FALLBACKS,
    getRemoteSelectors,
    getRemoteVideoCodecArgs,
    getRemoteVideoFallbackCodecArgs,
    getLocalVideoCodecArgs,
    getFormatTbr,
    pickHighestTbrFormat,
    selectPreviewStream
};
