export interface MediaBounds {
  start: number;
  end: number;
}

export interface MediaLike {
  duration?: number;
  seekable?: {
    length: number;
    start(index: number): number;
    end(index: number): number;
  };
}

export function getMediaBounds(media: MediaLike, isLive?: boolean): MediaBounds | null {
  if (isLive && media.seekable && media.seekable.length > 0) {
    const start = media.seekable.start(media.seekable.length - 1);
    const end = media.seekable.end(media.seekable.length - 1);
    if (Number.isFinite(start) && Number.isFinite(end) && end > start) {
      return { start, end };
    }
  }
  if (Number.isFinite(media.duration) && (media.duration as number) > 0) {
    return { start: 0, end: media.duration as number };
  }
  if (media.seekable && media.seekable.length > 0) {
    const start = media.seekable.start(media.seekable.length - 1);
    const end = media.seekable.end(media.seekable.length - 1);
    if (Number.isFinite(start) && Number.isFinite(end) && end > start) {
      return { start, end };
    }
  }
  return null;
}

export interface TimelineSyncParams {
  bounds: MediaBounds;
  previousTimelineEnd: number;
  previousStart: number;
  previousEnd: number;
  followEdge?: boolean;
}

export interface TimelineSyncResult {
  timelineStart: number;
  timelineEnd: number;
  startSeconds: number;
  endSeconds: number;
}

export function syncMediaTimelineState(params: TimelineSyncParams): TimelineSyncResult {
  const { bounds, previousTimelineEnd, previousStart, previousEnd } = params;
  const wasAtEdge = params.followEdge !== false && (previousEnd <= 0 || Math.abs(previousEnd - previousTimelineEnd) < 0.15);
  const newStart = Math.max(bounds.start, Math.min(previousStart, bounds.end - 0.1));
  const newEnd = wasAtEdge ? bounds.end : Math.min(bounds.end, Math.max(newStart + Math.min(0.1, bounds.end - bounds.start), previousEnd));

  return {
    timelineStart: bounds.start,
    timelineEnd: bounds.end,
    startSeconds: newStart,
    endSeconds: newEnd
  };
}

export interface ResumePosition {
  url: string;
  absolute: number;
  liveOffset: number | null;
}

export function calculateResumePosition(params: {
  url: string;
  currentTime: number;
  bounds: MediaBounds | null;
  isLive: boolean;
}): ResumePosition {
  const { url, currentTime, bounds, isLive } = params;
  const validCurrent = Number.isFinite(currentTime) ? currentTime : 0;
  const liveOffset = isLive && bounds ? Math.max(0, bounds.end - validCurrent) : null;
  return {
    url,
    absolute: validCurrent,
    liveOffset
  };
}

export function applyResumeSeek(params: {
  resume: ResumePosition;
  bounds: MediaBounds;
}): number {
  const { resume, bounds } = params;
  const requested = resume.liveOffset !== null ? bounds.end - resume.liveOffset : resume.absolute;
  return Math.max(bounds.start, Math.min(bounds.end, requested));
}

export const SAVED_CLIP_RANGES_KEY = 'uniclipper_saved_clip_ranges_v1';

export type SavedClipRange = { start: number; end: number; savedAt: string; liveOffsets?: { start: number; end: number } };

export function loadSavedClipRange(
  sourceKey: string | null | undefined,
  storage: Pick<Storage, 'getItem'> = typeof localStorage !== 'undefined' ? localStorage : { getItem: () => null }
): SavedClipRange | null {
  if (!sourceKey) return null;
  try {
    const raw = storage.getItem(SAVED_CLIP_RANGES_KEY);
    const all = JSON.parse(raw || '{}');
    const value = all[sourceKey];
    return value && Number.isFinite(value.start) && Number.isFinite(value.end) && value.end > value.start ? value : null;
  } catch (_) {
    return null;
  }
}

export function saveSuccessfulClipRange(
  sourceKey: string | null | undefined,
  start: number,
  end: number,
  isLive: boolean = false,
  storage: Pick<Storage, 'getItem' | 'setItem'> = typeof localStorage !== 'undefined' ? localStorage : { getItem: () => null, setItem: () => {} },
  liveEdge?: number
): boolean {
  if (!sourceKey || !Number.isFinite(start) || !Number.isFinite(end) || start < 0 || end <= start || (isLive && (!Number.isFinite(liveEdge) || (liveEdge as number) < end))) {
    return false;
  }
  try {
    const raw = storage.getItem(SAVED_CLIP_RANGES_KEY);
    const all = JSON.parse(raw || '{}');
    all[sourceKey] = { start, end, savedAt: new Date().toISOString(), ...(isLive ? { liveOffsets: { start: (liveEdge as number) - start, end: (liveEdge as number) - end } } : {}) };
    storage.setItem(SAVED_CLIP_RANGES_KEY, JSON.stringify(all));
    return true;
  } catch (_) {
    return false;
  }
}

export interface InitialRangeParams {
  duration?: number;
  requestedStartSeconds?: number | null;
  sourceKey?: string | null;
  isLive?: boolean;
  savedRange?: SavedClipRange | null;
  bounds?: MediaBounds;
}

export interface InitialRangeResult {
  timelineStart: number;
  timelineEnd: number;
  startSeconds: number;
  endSeconds: number;
  initialSeek: number | null;
}

export function resolveInitialRange(params: InitialRangeParams): InitialRangeResult {
  const { duration, requestedStartSeconds, isLive, savedRange } = params;
  const initialEnd = params.bounds?.end ?? (Number.isFinite(duration) && (duration as number) > 0 ? (duration as number) : Math.max(10, (requestedStartSeconds ?? 0) + 5));
  const initialStart = params.bounds?.start ?? 0;
  let selectedStart = initialStart;
  let selectedEnd = initialEnd;
  let initialSeek: number | null = null;

  if (Number.isFinite(requestedStartSeconds) && requestedStartSeconds !== null) {
    const requested = Math.max(initialStart, Math.min(Number(requestedStartSeconds), initialEnd));
    selectedStart = Math.max(initialStart, requested - 5);
    selectedEnd = Math.min(initialEnd, Math.max(selectedStart + 0.1, requested + 5));
    initialSeek = requested;
  } else if (savedRange && (!isLive || savedRange.liveOffsets)) {
    const start = isLive ? initialEnd - savedRange.liveOffsets!.start : savedRange.start;
    const end = isLive ? initialEnd - savedRange.liveOffsets!.end : savedRange.end;
    selectedStart = Math.max(initialStart, Math.min(start, Math.max(initialStart, initialEnd - 0.1)));
    selectedEnd = Math.min(initialEnd, Math.max(selectedStart + 0.1, end));
    initialSeek = selectedStart;
  }

  return {
    timelineStart: initialStart,
    timelineEnd: initialEnd,
    startSeconds: selectedStart,
    endSeconds: selectedEnd,
    initialSeek
  };
}

export function rangeAtPlayhead(params: {
  which: 'start' | 'end';
  cut: number;
  start: number;
  end: number;
  min: number;
  max: number;
}): { start: number; end: number } {
  const length = Math.max(0.1, params.end - params.start);
  if (params.which === 'start') {
    const start = Math.max(params.min, Math.min(params.cut, params.max - 0.1));
    return { start, end: params.end - start >= 0.1 ? params.end : Math.min(params.max, start + length) };
  }
  const end = Math.min(params.max, Math.max(params.cut, params.min + 0.1));
  return { start: end - params.start >= 0.1 ? params.start : Math.max(params.min, end - length), end };
}
