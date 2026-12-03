// UniClipper screen: player, trimmer and clip controls.
import { useState, useRef, useEffect } from "react";
import { Play, Scissors, Loader2, FileVideo, AlertTriangle } from "lucide-react";
import Hls from "hls.js";
import clsx from "clsx";
import { twMerge } from "tailwind-merge";
import { logger } from "./logger";
import { ZoomableTrimmer } from "./components/ZoomableTrimmer";
import { formatTimeString } from "./timecode";
import {
  getMediaBounds,
  syncMediaTimelineState,
  calculateResumePosition,
  applyResumeSeek,
  loadSavedClipRange,
  saveSuccessfulClipRange,
  resolveInitialRange,
  rangeAtPlayhead
} from "./timeline_policy";
type LaunchInput = string | { url: string; timeSeconds: number | null };
type ControlRequest = { action: 'state' | 'range' | 'export'; start?: number; end?: number; edge?: 'in' | 'out'; time?: number; outputPath?: string };
const RELOAD_STATE_KEY = 'uniclipper_reload_state_v1';
type ReloadState = {
  url: string;
  range: ReturnType<typeof loadSavedClipRange>;
  resume: ReturnType<typeof calculateResumePosition> | null;
  isAudioOnly: boolean;
  busy?: boolean;
};

interface VideoMetadata {
  title: string;
  stream_url: string;
  audio_url?: string;
  duration: number;
  is_hls?: boolean;       // Signal from backend if HLS.js is needed
  is_live?: boolean;      // Live source with a sliding/growing seekable window
  is_local?: boolean;
  media_kind?: 'audio' | 'video';
  original_url?: string;  // Clean source URL for processing/recovery
  source_url?: string;
  source_key?: string | null; // Canonical key for source-specific persisted clip state
  requested_start_seconds?: number | null; // Generic one-shot launch context
  needs_proxy?: boolean;  // True for Twitter CDN URLs that need Referer header
}

declare global {
  interface Window {
    electronAPI: {
      getPathForFile?: (file: File) => string;
      fetchStreamInfo: (url: LaunchInput) => Promise<VideoMetadata>;
      recoverRemotePlayback: (request: { url: string }) => Promise<VideoMetadata>;
      processClip: (opts: any) => Promise<any>;
      checkDeps: () => Promise<{
        yt_dlp: boolean;
        ffmpeg: boolean;
        ffprobe?: boolean;
        paths?: Record<string, string>;
        errors?: Record<string, string>;
      }>;
      checkPendingUrl: () => Promise<LaunchInput | null>;
      showSaveDialog: (opts: any) => Promise<string | null>;
      showOpenDialog: (opts: any) => Promise<string | null>;
      openPath: (path: string) => Promise<void>;
      showItemInFolder: (path: string) => Promise<void>;
      getYtDlpVersion: () => Promise<string>;
      previewFrame?: (request: { source: string; time: number; edge: 'start' | 'end' | 'at'; start?: number }) => Promise<{ frameTime: number; seekTime: number; inPoint: number; outPoint: number }>;
      writeLog: (entry: { timestamp: string; level: string; message: string; data?: unknown }) => void;
      reloadApp?: (state: ReloadState) => Promise<void>;
      checkReloadState?: () => Promise<ReloadState | null>;
      onReloadSnapshotRequested?: (callback: () => ReloadState) => () => void;
      onReloadAppRequested?: (callback: () => void) => () => void;
      onProtocolUrl: (callback: (url: LaunchInput) => void) => () => void;
      onControlRequest?: (callback: (request: ControlRequest) => Promise<unknown>) => () => void;
      onYtDlpVersionUpdated: (callback: (version: string) => void) => () => void;
    };
  }
}

function cn(...inputs: (string | undefined | null | false)[]) {
  return twMerge(clsx(inputs));
}



function App() {
  const [url, setUrl] = useState("");
  const [metadata, setMetadata] = useState<VideoMetadata | null>(null);
  const [activeTab, setActiveTab] = useState<'clip' | 'edit'>('clip');
  const [picture, setPicture] = useState<{ path: string; preview: string; name: string } | null>(null);
  useEffect(() => () => { if (picture) URL.revokeObjectURL(picture.preview); }, [picture]);

  const [startSeconds, setStartSeconds] = useState(0);
  const [endSeconds, setEndSeconds] = useState(10);
  const [currentTime, setCurrentTime] = useState(0);
  const [timelineStart, setTimelineStart] = useState(0);
  const [timelineEnd, setTimelineEnd] = useState(10);

  const [isAnalyzing, setIsAnalyzing] = useState(false);
  const [isRecovering, setIsRecovering] = useState(false);
  const [isClipping, setIsClipping] = useState(false);
  const [isAudioOnly, setIsAudioOnly] = useState(false);
  const [statusMsg, setStatusMsg] = useState("");
  const [isDraggingUrl, setIsDraggingUrl] = useState(false);
  const [missingDeps, setMissingDeps] = useState<string[]>([]);
  const [dlpVersion, setDlpVersion] = useState<string>("");


  const videoRef = useRef<HTMLVideoElement>(null);
  const audioRef = useRef<HTMLAudioElement>(null);
  const videoContainerRef = useRef<HTMLDivElement>(null);
  const inputRef = useRef<HTMLInputElement>(null);
  const [showUrlHistory, setShowUrlHistory] = useState(false);
  const [urlHistory, setUrlHistory] = useState<string[]>([]);

  useEffect(() => {
    const saved = localStorage.getItem('uniclipper_url_history');
    if (saved) {
      try {
        setUrlHistory(JSON.parse(saved));
      } catch (e) {
        logger.error("Failed to load URL history", e);
      }
    }
  }, []);

  const handleAnalyzeRef = useRef<(url?: LaunchInput, force?: boolean) => Promise<void>>(undefined);
  const requestGenerationRef = useRef(0);
  const analysisSourceRef = useRef<string | null>(null);
  const latestTimestampRef = useRef<number | null>(null);
  const queuedLaunchRef = useRef<LaunchInput | null>(null);
  const [playerRevision, setPlayerRevision] = useState(0);
  const timelineRef = useRef({ timelineStart, timelineEnd, startSeconds, endSeconds });
  timelineRef.current = { timelineStart, timelineEnd, startSeconds, endSeconds };
  const resumePlayingRef = useRef(false);
  const initialRangeRef = useRef<{ requestedStartSeconds?: number | null; savedRange: ReturnType<typeof loadSavedClipRange>; resume?: ReloadState['resume'] } | null>(null);
  const reloadStateRef = useRef<ReloadState | null>(null);
  const recoveryAttemptsRef = useRef<Map<string, number>>(new Map());
  const recoveryInFlightRef = useRef<Set<string>>(new Set());
  const resumePositionRef = useRef<{ url: string; absolute: number; liveOffset: number | null } | null>(null);
  const [playbackFailed, setPlaybackFailed] = useState(false);

  useEffect(() => {
    logger.info("UniClipper started (Electron)");
    checkDependencies();
    fetchDlpVersion();

    const checkPendingUrl = async () => {
      try {
        const windowReload = await window.electronAPI.checkReloadState?.();
        const rawReload = windowReload ? null : localStorage.getItem(RELOAD_STATE_KEY);
        if (rawReload) localStorage.removeItem(RELOAD_STATE_KEY);
        const restored = windowReload || (rawReload ? JSON.parse(rawReload) as ReloadState : null);
        if (restored) {
          if (typeof restored.url === 'string' && restored.url) {
            reloadStateRef.current = restored;
            await window.electronAPI.checkPendingUrl();
            setUrl(restored.url);
            setIsAudioOnly(restored.isAudioOnly);
            if (handleAnalyzeRef.current) void handleAnalyzeRef.current(restored.url);
            return;
          }
        }
        const result = await window.electronAPI.checkPendingUrl();
        if (result) {
          logger.info("Found pending URL", { url: result });
          setUrl(typeof result === "string" ? result : result.url);
          if (handleAnalyzeRef.current) handleAnalyzeRef.current(result);
        }
      } catch (error) {
        logger.error("Failed to check pending URL", error);
      }
    };

    checkPendingUrl();

    const removeProtocolUrlListener = window.electronAPI.onProtocolUrl((videoUrl) => {
      logger.info("Protocol URL received", { url: videoUrl });
      setUrl(typeof videoUrl === "string" ? videoUrl : videoUrl.url);
      if (handleAnalyzeRef.current) handleAnalyzeRef.current(videoUrl);
    });

    const removeYtDlpVersionListener = window.electronAPI.onYtDlpVersionUpdated((version) => {
      logger.info("yt-dlp version updated", { version });
      setDlpVersion(version);
    });

    return () => {
      removeProtocolUrlListener();
      removeYtDlpVersionListener();
    };
  }, []);

  const captureReloadState = (): ReloadState => {
    const source = metadata?.original_url || url;
    const media = videoRef.current;
    return {
      url: source,
      range: metadata ? { start: startSeconds, end: endSeconds, savedAt: 'reload', ...(metadata.is_live ? { liveOffsets: { start: timelineEnd - startSeconds, end: timelineEnd - endSeconds } } : {}) } : null,
      resume: media && source ? calculateResumePosition({ url: source, currentTime: media.currentTime, bounds: getMediaBounds(media, metadata?.is_live), isLive: !!metadata?.is_live }) : null,
      isAudioOnly, busy: isClipping
    };
  };
  useEffect(() => window.electronAPI.onReloadSnapshotRequested?.(captureReloadState), [url, metadata, startSeconds, endSeconds, timelineEnd, isAudioOnly, isClipping]);
  useEffect(() => window.electronAPI.onReloadAppRequested?.(() => {
    if (isClipping) {
      setStatusMsg('Finish the current clip before reloading');
      return;
    }
    void (async () => {
      try {
        const state = captureReloadState();
        if (!window.electronAPI.checkReloadState) localStorage.setItem(RELOAD_STATE_KEY, JSON.stringify(state));
        setStatusMsg('Reloading app...');
        await window.electronAPI.reloadApp?.(state);
      } catch (error) {
        localStorage.removeItem(RELOAD_STATE_KEY);
        logger.error('App reload failed', error);
        setStatusMsg(`App reload failed: ${error}`);
      }
    })();
  }), [url, metadata, startSeconds, endSeconds, timelineEnd, isAudioOnly, isClipping]);

  const setBoundAtPlayheadRef = useRef<(which: 'start' | 'end', at?: number) => Promise<{ start: number; end: number } | null>>(async () => null);
  setBoundAtPlayheadRef.current = async (which, at) => {
    const media = videoRef.current;
    if (!media || !metadata || isClipping) return null;
    const time = at ?? media.currentTime;
    const source = metadata.original_url || url;
    let frame = { inPoint: time, outPoint: time };
    if (metadata.is_local && window.electronAPI.previewFrame) {
      try {
        frame = await window.electronAPI.previewFrame({ source, time, edge: 'at', start: timelineRef.current.startSeconds });
      } catch (error) {
        logger.warn("Frame lookup failed", error);
      }
    }
    const current = timelineRef.current;
    const next = rangeAtPlayhead({ which, cut: which === 'start' ? frame.inPoint : frame.outPoint, start: current.startSeconds, end: current.endSeconds, min: current.timelineStart, max: current.timelineEnd });
    timelineRef.current = { ...current, startSeconds: next.start, endSeconds: next.end };
    setStartSeconds(next.start);
    setEndSeconds(next.end);
    return next;
  };

  const controlRef = useRef<(request: ControlRequest) => Promise<unknown>>(async () => null);
  controlRef.current = async (request) => {
    const media = videoRef.current;
    if (request.action === 'state') {
      return { source: metadata ? metadata.original_url || url : null, title: metadata?.title ?? null, start: startSeconds, end: endSeconds,
        playhead: media?.currentTime ?? null, timelineStart, timelineEnd, audioOnly: isAudioOnly, tab: activeTab, busy: isAnalyzing || isClipping, status: statusMsg };
    }
    if (!metadata) throw new Error('No media is open');
    if (isClipping) throw new Error('A clip is already being made');
    if (request.action === 'range') {
      if (request.edge === 'in' || request.edge === 'out') {
        const at = Number.isFinite(request.time) ? Number(request.time) : undefined;
        if (media && at !== undefined) media.currentTime = at;
        return setBoundAtPlayheadRef.current(request.edge === 'in' ? 'start' : 'end', at);
      }
      const current = timelineRef.current;
      const start = Math.max(current.timelineStart, Math.min(Number.isFinite(request.start) ? Number(request.start) : current.startSeconds, current.timelineEnd - 0.1));
      const end = Math.min(current.timelineEnd, Math.max(Number.isFinite(request.end) ? Number(request.end) : current.endSeconds, start + 0.1));
      timelineRef.current = { ...current, startSeconds: start, endSeconds: end };
      setStartSeconds(start);
      setEndSeconds(end);
      return { start, end };
    }
    if (request.action === 'export') return handleClip(request.outputPath);
    throw new Error('Unknown control action');
  };
  useEffect(() => window.electronAPI.onControlRequest?.(request => controlRef.current(request)), []);

  useEffect(() => {
    const handleKeyPress = (e: KeyboardEvent) => {
      if ((e.target as HTMLElement).tagName === 'INPUT') return;
      if ((e.code === 'KeyI' || e.code === 'KeyO') && !e.ctrlKey && !e.metaKey && !e.altKey) {
        e.preventDefault();
        setBoundAtPlayheadRef.current(e.code === 'KeyI' ? 'start' : 'end');
        return;
      }
      if (e.code === 'Space') {
        e.preventDefault();
        if (videoRef.current && metadata) {
          const video = videoRef.current;
          if (video.paused || video.currentTime >= endSeconds) {
            video.currentTime = startSeconds;
            video.play();
          } else {
            video.pause();
          }
        }
      }
    };

    window.addEventListener('keydown', handleKeyPress);
    return () => window.removeEventListener('keydown', handleKeyPress);
  }, [metadata, startSeconds, endSeconds]);

  const checkDependencies = async () => {
    try {
      const status = await window.electronAPI.checkDeps();
      const missing = [];
      if (!status.yt_dlp) missing.push("yt-dlp");
      if (!status.ffmpeg) missing.push("ffmpeg");
      if (status.ffprobe === false) missing.push("ffprobe");
      setMissingDeps(missing);
      if (missing.length > 0) {
        logger.warn("Dependency check reported missing binaries", status);
        setStatusMsg(`Warning: Missing system binaries: ${missing.join(", ")} `);
      }
    } catch (error) {
      logger.error("Failed to check dependencies", error);
    }
  };

  const fetchDlpVersion = async () => {
    try {
      const ver = await window.electronAPI.getYtDlpVersion();
      setDlpVersion(ver);
    } catch (e) {
      logger.error("Failed to get yt-dlp version", e);
    }
  };

  const saveToHistory = (urlToSave: string) => {
    if (!urlToSave || urlToSave.length < 5) return;
    setUrlHistory(prev => {
      const filtered = prev.filter(u => u !== urlToSave);
      const updated = [urlToSave, ...filtered].slice(0, 15);
      localStorage.setItem('uniclipper_url_history', JSON.stringify(updated));
      return updated;
    });
  };

  const removeFromHistory = (urlToRemove: string) => {
    setUrlHistory(prev => {
      const updated = prev.filter(u => u !== urlToRemove);
      localStorage.setItem('uniclipper_url_history', JSON.stringify(updated));
      return updated;
    });
  };

  const clearHistory = () => {
    setUrlHistory([]);
    localStorage.removeItem('uniclipper_url_history');
  };



  const syncMediaTimeline = (media: HTMLMediaElement) => {
    const bounds = getMediaBounds(media, metadata?.is_live);
    if (!bounds) return;
    const previous = timelineRef.current;
    const next = syncMediaTimelineState({ bounds, previousTimelineEnd: previous.timelineEnd, previousStart: previous.startSeconds, previousEnd: previous.endSeconds, followEdge: !!metadata?.is_live });
    timelineRef.current = next;
    setTimelineStart(next.timelineStart);
    setTimelineEnd(next.timelineEnd);
    setStartSeconds(next.startSeconds);
    setEndSeconds(next.endSeconds);
  };

  const captureResumePosition = (targetUrl: string) => {
    const media = videoRef.current;
    if (!media) return;
    const bounds = getMediaBounds(media, metadata?.is_live);
    resumePlayingRef.current = !media.paused;
    resumePositionRef.current = calculateResumePosition({
      url: targetUrl,
      currentTime: media.currentTime,
      bounds,
      isLive: !!metadata?.is_live || !Number.isFinite(media.duration)
    });
  };

  const applyResumePosition = (media: HTMLMediaElement) => {
    const initial = initialRangeRef.current;
    const initialBounds = getMediaBounds(media, metadata?.is_live);
    if (initial && initialBounds) {
      const range = resolveInitialRange({ duration: initialBounds.end, bounds: initialBounds, isLive: metadata?.is_live, ...initial });
      setStartSeconds(range.startSeconds);
      setEndSeconds(range.endSeconds);
      timelineRef.current = { ...timelineRef.current, startSeconds: range.startSeconds, endSeconds: range.endSeconds };
      if (range.initialSeek !== null) resumePositionRef.current = { url: metadata?.original_url || '', absolute: range.initialSeek, liveOffset: null };
      if (initial.resume) resumePositionRef.current = initial.resume;
      initialRangeRef.current = null;
    }
    const resume = resumePositionRef.current;
    if (!resume || resume.url !== metadata?.original_url) return;
    const bounds = getMediaBounds(media, metadata?.is_live);
    if (!bounds) return;
    media.currentTime = applyResumeSeek({ resume, bounds });
    resumePositionRef.current = null;
    if (resumePlayingRef.current) void media.play().catch(error => logger.warn("Resume playback blocked", error));
    resumePlayingRef.current = false;
  };

  const handleAnalyze = async (urlToAnalyze?: LaunchInput, force = false) => {
    const input = urlToAnalyze || url;
    const targetUrl = typeof input === 'string' ? input : input.url;
    if (!targetUrl) return;
    const requestedTime = typeof input === 'object' && Number.isFinite(input.timeSeconds) ? input.timeSeconds : null;
    if (isClipping && !force) {
      if (requestedTime !== null || metadata?.original_url !== targetUrl) queuedLaunchRef.current = input;
      return;
    }
    const restoredReload = reloadStateRef.current?.url === targetUrl ? reloadStateRef.current : null;
    reloadStateRef.current = null;

    if (!force && analysisSourceRef.current === targetUrl) {
      if (requestedTime !== null) latestTimestampRef.current = requestedTime;
      return;
    }
    if (!force && metadata?.original_url === targetUrl && !playbackFailed) {
      if (requestedTime !== null) {
        initialRangeRef.current = { requestedStartSeconds: requestedTime, savedRange: null };
        resumePlayingRef.current = false;
        if (videoRef.current) applyResumePosition(videoRef.current);
      }
      return;
    }
    const generation = ++requestGenerationRef.current;
    analysisSourceRef.current = targetUrl;
    latestTimestampRef.current = requestedTime;
    recoveryAttemptsRef.current.delete(targetUrl);
    setIsRecovering(false);
    resumePositionRef.current = null;
    setPlaybackFailed(false);
    initialRangeRef.current = null;
    resumePlayingRef.current = false;

    logger.info("Starting URL analysis", { url: targetUrl });
    setIsAnalyzing(true);
    setStatusMsg("Analyzing...");
    setMetadata(null);
    setShowUrlHistory(false);

    try {
      const data = await window.electronAPI.fetchStreamInfo(input);
      if (generation !== requestGenerationRef.current) return;

      const isLocalPath = data.is_local || targetUrl.includes(':\\') || targetUrl.startsWith('/');
      const cleanSourceUrl = data.source_url || targetUrl;
      const sourceKey = data.source_key || cleanSourceUrl;

      if (isLocalPath) {
        const stream = data.stream_url || '';
        const assetUrl = /^clipmedia:/i.test(stream) || /^https?:/i.test(stream)
          ? stream
          : 'clipmedia://local/' + encodeURIComponent(stream);
        setMetadata({
          ...data,
          stream_url: assetUrl,
          original_url: cleanSourceUrl,
          source_key: sourceKey,
          is_local: true
        });
        setStatusMsg("");
        setIsAudioOnly(data.media_kind === 'audio');
      } else {
        setMetadata({ ...data, original_url: cleanSourceUrl, source_key: sourceKey });
        setStatusMsg("");
      }

      const requestedStart = latestTimestampRef.current ?? data.requested_start_seconds;
      initialRangeRef.current = { requestedStartSeconds: restoredReload ? null : requestedStart, savedRange: restoredReload?.range || loadSavedClipRange(sourceKey), resume: restoredReload?.resume };
      const initial = resolveInitialRange({
        duration: data.duration,
        requestedStartSeconds: restoredReload ? null : requestedStart,
        sourceKey,
        isLive: data.is_live,
        savedRange: restoredReload?.range || ((!data.is_live && sourceKey) ? loadSavedClipRange(sourceKey) : null)
      });

      setTimelineStart(initial.timelineStart);
      setTimelineEnd(initial.timelineEnd);
      setStartSeconds(initial.startSeconds);
      setEndSeconds(initial.endSeconds);
      if (initial.initialSeek !== null) {
        resumePositionRef.current = { url: cleanSourceUrl, absolute: requestedStart ?? initial.initialSeek, liveOffset: null };
      }
      saveToHistory(targetUrl);

      setTimeout(() => {
        videoContainerRef.current?.scrollIntoView({ behavior: 'smooth', block: 'center' });
      }, 300);
    } catch (error) {
      if (generation !== requestGenerationRef.current) return;
      const errorStr = String(error);
      logger.error("URL analysis failed", { error: errorStr });
      setStatusMsg(`Error analyzing video: ${errorStr}`);
    } finally {
      if (generation === requestGenerationRef.current) {
        analysisSourceRef.current = null;
        setIsAnalyzing(false);
      }
    }
  };

  handleAnalyzeRef.current = handleAnalyze;
  useEffect(() => {
    if (!isClipping && queuedLaunchRef.current) {
      const launch = queuedLaunchRef.current;
      queuedLaunchRef.current = null;
      void handleAnalyzeRef.current?.(launch);
    }
  }, [isClipping]);

  const recoverRemotePlayback = async () => {
    const targetUrl = metadata?.original_url;
    if (!metadata || metadata.is_local || !targetUrl) return;
    if (recoveryInFlightRef.current.has(targetUrl)) return;

    const attempts = recoveryAttemptsRef.current.get(targetUrl) || 0;
    if (attempts >= 2) {
      setPlaybackFailed(true);
      setStatusMsg("Playback still failing — Analyze to retry");
      return;
    }

    const generation = requestGenerationRef.current;
    recoveryAttemptsRef.current.set(targetUrl, attempts + 1);
    recoveryInFlightRef.current.add(targetUrl);
    captureResumePosition(targetUrl);

    setIsRecovering(true);
    setPlaybackFailed(true);
    setStatusMsg("Refreshing stream...");

    try {
      const data = await window.electronAPI.recoverRemotePlayback({ url: targetUrl });
      if (generation !== requestGenerationRef.current) return;
      setMetadata(prev => prev?.original_url === targetUrl ? { ...data, original_url: targetUrl } : prev);
      setPlayerRevision(previous => previous + 1);
      setStatusMsg("Reloading stream...");
    } catch (error) {
      const errorStr = String(error);
      if (generation !== requestGenerationRef.current) return;
      logger.error("Playback recovery failed", { error: errorStr });
      setStatusMsg(`Playback recovery failed: ${errorStr}`);
    } finally {
      recoveryInFlightRef.current.delete(targetUrl);
      if (generation === requestGenerationRef.current) setIsRecovering(false);
    }
  };

  const isHlsStream = !!metadata && (metadata.is_hls || metadata.stream_url.includes('.m3u8'));
  const useHlsJs = isHlsStream && Hls.isSupported();

  useEffect(() => {
    const video = videoRef.current;
    if (!video || !metadata?.stream_url || !useHlsJs) return;

    const hls = new Hls();
    hls.loadSource(metadata.stream_url);
    hls.attachMedia(video);
    hls.on(Hls.Events.ERROR, (_, data) => {
      if (!data.fatal) return;
      logger.error("HLS fatal error", data);
      setStatusMsg("HLS stream expired — refreshing...");
      recoverRemotePlayback();
    });

    return () => {
      hls.destroy();
    };
  }, [metadata?.stream_url, useHlsJs, playerRevision]);


  useEffect(() => {
    const video = videoRef.current;
    const audio = audioRef.current;
    if (!video || !audio || !metadata?.audio_url) return;
    const follow = () => {
      if (Math.abs(audio.currentTime - video.currentTime) > 0.25) audio.currentTime = video.currentTime;
    };
    const play = () => { follow(); void audio.play().catch(error => logger.warn("Preview audio blocked", error)); };
    const pause = () => audio.pause();
    const rate = () => { audio.playbackRate = video.playbackRate; };
    const volume = () => { audio.volume = video.volume; audio.muted = video.muted; };
    const events: [string, () => void][] = [['play', play], ['pause', pause], ['seeking', follow], ['timeupdate', follow], ['ratechange', rate], ['volumechange', volume]];
    events.forEach(([name, handler]) => video.addEventListener(name, handler));
    volume();
    if (!video.paused) play();
    return () => {
      events.forEach(([name, handler]) => video.removeEventListener(name, handler));
      audio.pause();
    };
  }, [metadata?.audio_url, playerRevision]);

  useEffect(() => {
    const media = videoRef.current;
    if (!media || !metadata || metadata.is_local) return;
    let lastTime = media.currentTime;
    let lastProgress = Date.now();
    const timer = window.setInterval(() => {
      if ((media.paused && media.readyState >= 3) || media.currentTime !== lastTime) {
        lastTime = media.currentTime;
        lastProgress = Date.now();
      } else if (Date.now() - lastProgress >= 15000) {
        lastProgress = Date.now();
        void recoverRemotePlayback();
      }
    }, 1000);
    return () => window.clearInterval(timer);
  }, [metadata?.stream_url, playerRevision]);

  const framePreviewRef = useRef<{ busy: boolean; next: { time: number; edge: 'start' | 'end' } | null }>({ busy: false, next: null });
  const showHandleFrame = (time: number, edge: 'start' | 'end') => {
    const media = videoRef.current;
    if (!media || !metadata) return;
    media.pause();
    if (!metadata.is_local || !window.electronAPI.previewFrame) {
      media.currentTime = edge === 'end' ? Math.max(timelineStart, time - 0.001) : time;
      return;
    }
    const queue = framePreviewRef.current;
    queue.next = { time, edge };
    if (queue.busy) return;
    queue.busy = true;
    const source = metadata.original_url || url;
    void (async () => {
      while (queue.next) {
        const request = queue.next;
        queue.next = null;
        try {
          const frame = await window.electronAPI.previewFrame!({ source, ...request, start: timelineRef.current.startSeconds });
          if (!queue.next && videoRef.current) videoRef.current.currentTime = frame.seekTime;
        } catch (error) {
          logger.warn("Frame lookup failed", error);
          if (!queue.next && videoRef.current) videoRef.current.currentTime = request.time;
        }
      }
      queue.busy = false;
    })();
  };

  const handleFileImport = async () => {
    try {
      const selected = await window.electronAPI.showOpenDialog({
        properties: ['openFile'],
        filters: [{
          name: 'Audio and Video Files',
          extensions: ['mp4', 'mkv', 'webm', 'mov', 'avi', 'm4v', 'flv', 'mp3', 'm4a', 'wav', 'flac', 'aac', 'ogg', 'opus']
        }]
      });

      if (selected) {
        setUrl(selected);
        setTimeout(() => handleAnalyze(selected), 300);
      }
    } catch (error) {
      logger.error("File import failed", error);
      setStatusMsg(`File import error: ${error}`);
    }
  };

  const handleDragOver = (e: React.DragEvent) => {
    e.preventDefault(); e.stopPropagation();
    setIsDraggingUrl(true);
  };

  const handleDragLeave = (e: React.DragEvent) => {
    e.preventDefault(); e.stopPropagation();
    setIsDraggingUrl(false);
  };

  const handleDrop = (e: React.DragEvent) => {
    e.preventDefault(); e.stopPropagation();
    setIsDraggingUrl(false);

    if (e.dataTransfer.files && e.dataTransfer.files.length > 0) {
      const file = e.dataTransfer.files[0];
      let filePath = "";
      try {
        if (window.electronAPI && window.electronAPI.getPathForFile) {
          filePath = window.electronAPI.getPathForFile(file);
        }
      } catch (_) {}
      if (!filePath) {
        filePath = (file as any).path || "";
      }

      if (filePath) {
        setUrl(filePath);
        setTimeout(() => handleAnalyze(filePath), 300);
      }
    } else {
      const droppedUrl = e.dataTransfer.getData('text');
      if (droppedUrl) {
        setUrl(droppedUrl);
        setTimeout(() => handleAnalyze(droppedUrl), 300);
      }
    }
  };

  const handleClip = async (savePath?: unknown) => {
    const agentPath = typeof savePath === 'string' ? savePath : null;
    if (!metadata) return;
    const withPicture = activeTab === 'edit';
    if (withPicture && !picture?.path) { setStatusMsg('Choose a picture first'); if (agentPath) throw new Error('Choose a picture first'); return; }
    const audioExport = !withPicture && isAudioOnly;
    if (agentPath && !agentPath.toLowerCase().endsWith(audioExport ? '.mp3' : '.mp4')) throw new Error(`outputPath must end in ${audioExport ? '.mp3' : '.mp4'} for this window`);

    const clipStart = startSeconds;
    const clipEnd = endSeconds;
    const clipLiveEdge = timelineEnd;
    videoRef.current?.pause();
    setIsClipping(true);
    setStatusMsg("Selecting save location...");

    try {
      const safeTitle = (metadata?.title || "clip").replace(/[\\/:*?"<>|]/g, "_");

      const filePath = agentPath ?? await window.electronAPI.showSaveDialog({
        defaultPath: safeTitle,
        filters: [{ name: audioExport ? 'Audio' : 'Video', extensions: [audioExport ? 'mp3' : 'mp4'] }]
      });

      if (!filePath) {
        setStatusMsg("");
        setIsClipping(false);
        return;
      }

      setStatusMsg("Processing...");
      const processingUrl = metadata.original_url || url;
      const startTimeStr = formatTimeString(clipStart);
      const endTimeStr = formatTimeString(clipEnd);

      const result = await window.electronAPI.processClip({
        url: processingUrl,
        start: startTimeStr,
        end: endTimeStr,
        outputPath: filePath,
        isAudio: audioExport,
        imagePath: withPicture ? picture?.path : undefined
      });

      if (result && typeof result === 'object') {
        if (result.state === 'succeeded') {
          const verifiedPath = result.verified_produced_files?.[0] || result.produced_files?.[0] || filePath;
          saveSuccessfulClipRange(metadata.source_key, clipStart, clipEnd, !!metadata.is_live, undefined, clipLiveEdge);
          setStatusMsg("Clip saved");
          setTimeout(() => setStatusMsg(current => current === "Clip saved" ? "" : current), 2500);
          if (!agentPath) {
            try {
              await window.electronAPI.showItemInFolder(verifiedPath);
            } catch (e) {
              logger.warn("Reveal failed", e);
            }
          }
        } else {
          setStatusMsg(`Clip failed: ${result.safe_error_summary || 'Unknown error'}`);
        }
      } else {
        setStatusMsg("Clip failed: no verified success result");
      }
      return result;
    } catch (error) {
      setStatusMsg(`Clip creation error: ${error}`);
      logger.error("Clip failed", error);
      if (agentPath) throw error;
    } finally {
      setIsClipping(false);
    }
  };

  const statusIsError = /error|failed|failing|fatal|missing|rejected/i.test(statusMsg);
  const statusBusy = isAnalyzing || isRecovering || isClipping;
  const sourceDenied = /^Error analyzing video:/.test(statusMsg) && /\bHTTP(?: Error)? 403\b/i.test(statusMsg);
  const statusLabel = statusIsError ? "Retry analysis" : statusMsg || "Analyze";

  return (
    <div
      className={cn(
        "h-screen flex flex-col overflow-hidden bg-zinc-950 text-zinc-100 p-3 font-sans selection:bg-emerald-500/30",
        isDraggingUrl && "ring-4 ring-emerald-500/50"
      )}
      onDragOver={handleDragOver}
      onDragLeave={handleDragLeave}
      onDrop={handleDrop}
    >
      <div className="w-full max-w-5xl mx-auto flex-1 min-h-0 flex flex-col gap-3">

        {/* Header */}
        <div className="flex items-center gap-2 text-sm">
          <Scissors className="w-4 h-4 text-emerald-400" />
          <h1 className="font-bold tracking-tight">UniClipper</h1>
          <p className="text-zinc-500 text-xs">Native Stream Remuxer</p>
          <div className="ml-auto">
            {dlpVersion && (
              <span className="text-xs text-zinc-500 font-mono">yt-dlp {dlpVersion}</span>
            )}
          </div>
        </div>

        <div role="tablist" aria-label="Workspace" className="flex gap-2 text-sm">
          {(['clip', 'edit'] as const).map(tab => (
            <button key={tab} role="tab" aria-selected={activeTab === tab}
              onClick={() => setActiveTab(tab)} disabled={isClipping}
              className={cn('px-3 py-1 rounded border', activeTab === tab ? 'border-emerald-500 text-emerald-300' : 'border-zinc-700 text-zinc-400')}>
              {tab === 'clip' ? 'Clipper' : 'Editing'}
            </button>
          ))}
          {activeTab === 'edit' && <label className="px-3 py-1 rounded bg-zinc-800 cursor-pointer truncate">
            {picture?.name || 'Choose picture'}
            <input type="file" accept="image/png,image/jpeg,image/webp" className="sr-only" disabled={isClipping}
              onChange={e => {
                const file = e.target.files?.[0];
                if (!file) return;
                const path = window.electronAPI.getPathForFile?.(file);
                if (!path) { setStatusMsg('Picture export requires the desktop app'); return; }
                setPicture({ path, preview: URL.createObjectURL(file), name: file.name });
                e.target.value = '';
              }} />
          </label>}
        </div>

        {/* Dependency Warning */}
        {missingDeps.length > 0 && (
          <div className="bg-amber-500/10 border border-amber-500/20 rounded-xl p-4 flex items-start gap-3 text-amber-200">
            <AlertTriangle className="w-5 h-5 shrink-0 mt-0.5" />
            <div>
              <h3 className="font-medium">Missing Dependencies</h3>
              <p className="text-sm text-amber-200/80 mt-1">
                {missingDeps.join(", ")}
              </p>
            </div>
          </div>
        )}

        {/* Input Section */}
        <div className="flex gap-2">
          <div className="relative flex-1 group">
            <div className="absolute inset-y-0 left-3 flex items-center pointer-events-none">
              <FileVideo className="w-5 h-5 text-zinc-500 group-focus-within:text-emerald-400 transition-colors" />
            </div>
            <input
              ref={inputRef}
              type="text"
              placeholder="Paste or drag URL / Local File Path..."
              value={url}
              onChange={(e) => {
                setUrl(e.target.value);
                setStatusMsg("");
                setPlaybackFailed(false);
              }}
              onKeyDown={(e) => e.key === 'Enter' && handleAnalyze()}
              onFocus={() => setShowUrlHistory(true)}
              onBlur={() => setTimeout(() => setShowUrlHistory(false), 200)}
              className="w-full bg-zinc-900/50 border border-zinc-800 rounded-xl py-2 pl-10 pr-4 outline-none transition-all placeholder:text-zinc-600 focus:border-emerald-500/50 focus:ring-1 focus:ring-emerald-500/50"
            />
            {showUrlHistory && urlHistory.length > 0 && (
              <div className="absolute top-full left-0 right-0 mt-1 bg-zinc-900 border border-zinc-800 rounded-lg shadow-xl z-50 max-h-64 overflow-y-auto">
                <div className="p-2 border-b border-zinc-800 flex items-center justify-between">
                  <span className="text-xs text-zinc-500 font-medium">Recent URLs</span>
                  <button
                    onClick={clearHistory}
                    className="text-xs text-red-400 hover:text-red-300 transition-colors"
                  >
                    Clear All
                  </button>
                </div>
                {urlHistory.map((historyUrl, idx) => (
                  <div
                    key={idx}
                    className="flex items-center gap-2 px-3 py-2 hover:bg-zinc-800/50 group cursor-pointer border-b border-zinc-800/50 last:border-0"
                  >
                    <button
                      onClick={() => {
                        setUrl(historyUrl);
                        setShowUrlHistory(false);
                        setTimeout(() => handleAnalyze(historyUrl), 100);
                      }}
                      className="flex-1 text-left text-sm text-zinc-300 truncate"
                    >
                      {historyUrl}
                    </button>
                    <button
                      onClick={(e) => {
                        e.stopPropagation();
                        removeFromHistory(historyUrl);
                      }}
                      className="opacity-0 group-hover:opacity-100 text-xs text-zinc-500 hover:text-red-400 transition-all px-2"
                    >
                      ✕
                    </button>
                  </div>
                ))}
              </div>
            )}
          </div>
          <button
            onClick={handleFileImport}
            aria-label="Open media file"
            title="Open media file"
            className="px-3 py-2 bg-zinc-700 hover:bg-zinc-600 rounded-xl font-medium transition-all flex items-center gap-2"
          >
            <FileVideo className="w-5 h-5" />
          </button>
          <button
            onClick={() => { if (!isClipping) void handleAnalyze(undefined, true); }}
            disabled={!url}
            aria-label="Analyze current source"
            aria-busy={statusBusy}
            title={statusMsg || "Analyze current source"}
            className={cn(
              "w-[134px] shrink-0 px-5 py-2 disabled:opacity-60 rounded-xl font-medium transition-all flex items-center justify-center gap-2",
              statusIsError ? "bg-red-700 hover:bg-red-600" : "bg-emerald-600 hover:bg-emerald-500"
            )}
          >
            {statusBusy ? <Loader2 className="w-5 h-5 animate-spin shrink-0" /> : statusIsError ? <AlertTriangle className="w-5 h-5 shrink-0" /> : <Play className="w-5 h-5 fill-current shrink-0" />}
            <span className="truncate">{statusLabel}</span>
          </button>
        </div>

        {/* Local/remote media player */}
        <div ref={videoContainerRef} className="flex-1 min-h-0">
          <div className="relative w-full h-full bg-black rounded-xl overflow-hidden border border-zinc-800 shadow-lg">
            {activeTab === 'edit' && picture && <img src={picture.preview} alt="Picture for the exported clip"
              className="absolute inset-0 w-full h-full object-contain pointer-events-none" />}
            {metadata?.audio_url && <audio key={`audio-${playerRevision}`} ref={audioRef} src={metadata.audio_url} preload="auto" hidden />}
            {metadata ? (
              <video
                key={playerRevision}
                ref={videoRef}
                src={!useHlsJs ? metadata.stream_url : undefined}
                controls
                playsInline
                className={activeTab === 'edit' && picture ? 'absolute bottom-0 w-full h-12 bg-transparent' : 'w-full h-full object-contain bg-black'}
                onLoadedMetadata={(e) => {
                  const media = e.target as HTMLMediaElement;
                  const duration = media.duration;
                  logger.info("Media metadata loaded", {
                    kind: metadata.media_kind || 'video',
                    duration,
                    currentSrc: media.currentSrc,
                    networkState: media.networkState,
                    readyState: media.readyState,
                    videoWidth: (media as HTMLVideoElement).videoWidth || 0,
                    videoHeight: (media as HTMLVideoElement).videoHeight || 0
                  });
                  syncMediaTimeline(media);
                  applyResumePosition(media);
                }}
                onDurationChange={(e) => {
                  const media = e.target as HTMLMediaElement;
                  syncMediaTimeline(media);
                  applyResumePosition(media);
                }}
                onProgress={(e) => {
                  const media = e.target as HTMLMediaElement;
                  syncMediaTimeline(media);
                  applyResumePosition(media);
                }}
                onCanPlay={(e) => {
                  const media = e.target as HTMLMediaElement;
                  syncMediaTimeline(media);
                  applyResumePosition(media);
                  const targetUrl = metadata.original_url;
                  if (targetUrl) recoveryAttemptsRef.current.delete(targetUrl);
                  setPlaybackFailed(false);
                  setStatusMsg(current => /^(Reloading stream|Refreshing stream|Updating yt-dlp|HLS stream expired)/.test(current) ? "" : current);
                }}
                onStalled={(e) => {
                  const media = e.target as HTMLMediaElement;
                  logger.warn("Media loading stalled", {
                    currentSrc: media.currentSrc,
                    currentTime: media.currentTime,
                    networkState: media.networkState,
                    readyState: media.readyState
                  });
                }}
                onError={(e) => {
                  const media = e.target as HTMLMediaElement;
                  const err = media.error;
                  const kind = metadata.media_kind === 'audio' ? 'Audio' : 'Video';
                  logger.error("Media playback error", {
                    code: err?.code,
                    message: err?.message,
                    currentSrc: media.currentSrc,
                    networkState: media.networkState,
                    readyState: media.readyState
                  });
                  setStatusMsg(`${kind} error ${err?.code || ''}: ${err?.message || 'Media failed to load'}`.trim());
                  setPlaybackFailed(true);
                  recoverRemotePlayback();
                }}
                onTimeUpdate={(e) => {
                  const media = e.target as HTMLMediaElement;
                  if (metadata.is_live) syncMediaTimeline(media);
                  const t = media.currentTime;
                  const shouldLoopRange = !metadata.is_live || endSeconds < timelineEnd - 1;
                  if (shouldLoopRange && endSeconds > 0 && t >= endSeconds && !media.paused) {
                    media.currentTime = startSeconds;
                  }
                  setCurrentTime(t);
                }}
              />
            ) : (
              <div className="flex items-center justify-center h-full text-zinc-600">
                {sourceDenied ? (
                  <p role="status" className="px-4 text-center text-zinc-300">
                    The site refused access to UniClipper (HTTP 403). Open a media file to clip it here.
                  </p>
                ) : <p>No media loaded</p>}
              </div>
            )}
          </div>
        </div>

        {/* Controls and Trimmer */}
        {metadata && (
          <div className="shrink-0 space-y-2">
            <ZoomableTrimmer
              duration={timelineEnd}
              minTime={timelineStart}
              startTime={startSeconds}
              endTime={endSeconds}
              currentTime={currentTime}
              onRangeChange={(s, e) => {
                setStartSeconds(s);
                setEndSeconds(e);
              }}
              onSeek={(t) => {
                if (videoRef.current) {
                  videoRef.current.currentTime = t;
                  setCurrentTime(t);
                }
              }}
              onHandleDrag={showHandleFrame}
            />

            <div className="flex gap-2 items-center font-mono text-sm">
              <button onClick={() => setBoundAtPlayheadRef.current('start')} disabled={isClipping} title="Start at the playhead (I)"
                className="px-2 py-1 rounded border border-zinc-700 bg-zinc-800 text-xs font-sans">In</button>
              <span className="text-xs text-zinc-500">Start</span>
              <input
                type="number"
                min={timelineStart}
                max={timelineEnd}
                step="0.1"
                value={startSeconds}
                onChange={e => setStartSeconds(Math.max(timelineStart, Math.min(Number(e.target.value), endSeconds - 0.1)))}
                className="bg-zinc-800 border border-zinc-700 rounded px-2 py-1 w-24"
              />
              <span className="text-xs text-zinc-500">End</span>
              <input
                type="number"
                min={timelineStart}
                max={timelineEnd}
                step="0.1"
                value={endSeconds}
                onChange={e => setEndSeconds(Math.min(timelineEnd, Math.max(Number(e.target.value), startSeconds + 0.1)))}
                className="bg-zinc-800 border border-zinc-700 rounded px-2 py-1 w-24"
              />
              <button onClick={() => setBoundAtPlayheadRef.current('end')} disabled={isClipping} title="End after the frame at the playhead (O)"
                className="px-2 py-1 rounded border border-zinc-700 bg-zinc-800 text-xs font-sans">Out</button>
              <span className="flex-1 min-w-0 truncate text-xs text-zinc-500 font-sans" title={String(metadata.title)}>
                {metadata.title} · {metadata.is_live ? `LIVE ${formatTimeString(timelineStart)}–${formatTimeString(timelineEnd)}` : formatTimeString(timelineEnd)}
              </span>
              <button
                onClick={() => setIsAudioOnly(!isAudioOnly)}
                hidden={activeTab === 'edit'}
                className={cn("px-3 py-1.5 rounded-lg border transition-all font-sans", isAudioOnly ? "bg-emerald-500/10 border-emerald-500/50 text-emerald-400" : "bg-zinc-800 border-zinc-700 text-zinc-400")}
              >
                {isAudioOnly ? "Audio Only" : "Video + Audio"}
              </button>
              <button
                onClick={handleClip}
                disabled={isClipping || (activeTab === 'edit' && !picture)}
                className="px-5 py-1.5 bg-emerald-600 hover:bg-emerald-500 rounded-lg font-bold flex items-center gap-2 font-sans"
              >
                {isClipping ? <Loader2 className="w-4 h-4 animate-spin" /> : <Scissors className="w-4 h-4" />}
                {activeTab === 'edit' ? 'Export MP4' : 'Clip It'}
              </button>
            </div>
          </div>
        )}

      </div>
    </div>
  );
}

export default App;
