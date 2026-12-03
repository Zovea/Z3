// Zoomable timeline with start and end handles for choosing a clip range.
import { useState, useRef, useEffect } from 'react';

interface ZoomableTrimmerProps {
    duration: number;
    minTime?: number;
    startTime: number;
    endTime: number;
    currentTime: number;
    onRangeChange: (start: number, end: number) => void;
    onSeek: (time: number) => void;
    onScrubStart?: () => void;
    onScrubEnd?: () => void;
    onHandleDrag?: (time: number, edge: 'start' | 'end') => void;
}

function formatTime(seconds: number): string {
    const mins = Math.floor(seconds / 60);
    const secs = Math.floor(seconds % 60);
    return `${mins}:${secs.toString().padStart(2, '0')}`;
}

function formatTimeDetailed(seconds: number): string {
    const hrs = Math.floor(seconds / 3600);
    const mins = Math.floor((seconds % 3600) / 60);
    const secs = (seconds % 60).toFixed(1);
    if (hrs > 0) {
        return `${hrs}:${mins.toString().padStart(2, '0')}:${secs.padStart(4, '0')}`;
    }
    return `${mins}:${secs.padStart(4, '0')}`;
}

export function ZoomableTrimmer({ duration, minTime = 0, startTime, endTime, currentTime, onRangeChange, onSeek, onScrubStart, onScrubEnd, onHandleDrag }: ZoomableTrimmerProps) {
    const [zoom, setZoom] = useState(1); // 1 = full video
    const [viewStart, setViewStart] = useState(minTime); // Start time of visible window
    const [isDragging, setIsDragging] = useState<'start' | 'end' | 'scrub' | 'pan' | 'range' | null>(null);
    const [dragStart, setDragStart] = useState<{ x: number, viewStart: number, start: number, end: number, span: number } | null>(null);

    const trackRef = useRef<HTMLDivElement>(null);
    const rangePointer = useRef(0);
    const rangePan = useRef(0);
    const rangeChange = useRef(onRangeChange);
    rangeChange.current = onRangeChange;

    const totalSpan = Math.max(0.001, duration - minTime);
    const viewDuration = totalSpan / zoom;
    const viewEnd = Math.min(viewStart + viewDuration, duration);

    useEffect(() => {
        if (viewStart < minTime) setViewStart(minTime);
        if (viewStart + viewDuration > duration) setViewStart(Math.max(minTime, duration - viewDuration));
    }, [zoom, duration, minTime, viewStart, viewDuration]);

    useEffect(() => {
        const trackElement = trackRef.current;
        if (!trackElement) return;

        const handleWheel = (e: WheelEvent) => {
            e.preventDefault();
            e.stopPropagation();

            const rect = trackElement.getBoundingClientRect();
            if (isDragging) return;
            const unit = e.deltaMode === 1 ? 16 : e.deltaMode === 2 ? rect.width : 1;
            if (!e.ctrlKey && (e.shiftKey || Math.abs(e.deltaX) > Math.abs(e.deltaY))) {
                const delta = e.shiftKey ? (e.deltaX || e.deltaY) : e.deltaX;
                setViewStart(Math.max(minTime, Math.min(duration - viewDuration, viewStart + delta * unit / Math.max(1, rect.width - 16) * viewDuration)));
                return;
            }
            if (!e.deltaY) return;
            const mouseX = e.clientX - rect.left - 8;
            const mouseRatio = Math.max(0, Math.min(1, mouseX / Math.max(1, rect.width - 16)));
            const mouseTime = viewStart + (mouseRatio * viewDuration);

            const zoomFactor = 1.1;
            const newZoom = e.deltaY < 0
                ? Math.min(600, zoom * zoomFactor) // Zoom In (increased to 600x for sub-second precision)
                : Math.max(1, zoom / zoomFactor); // Zoom Out

            const newViewDuration = totalSpan / newZoom;
            const newViewStart = mouseTime - (mouseRatio * newViewDuration);

            setZoom(newZoom);
            setViewStart(Math.max(minTime, Math.min(duration - newViewDuration, newViewStart)));
        };

        trackElement.addEventListener('wheel', handleWheel, { passive: false });
        return () => {
            trackElement.removeEventListener('wheel', handleWheel);
        };
    }, [zoom, viewStart, viewDuration, duration, minTime, isDragging]);

    const handleMouseDown = (e: React.MouseEvent, type: 'start' | 'end' | 'scrub' | 'range') => {
        if (e.button !== 0 && e.button !== 1) return;
        e.preventDefault();
        e.stopPropagation();

        if (e.button === 1) {
            setIsDragging('pan');
            setDragStart({ x: e.clientX, viewStart, start: startTime, end: endTime, span: viewDuration });
            return;
        }

        rangePointer.current = e.clientX;
        rangePan.current = 0;
        setIsDragging(type);
        setDragStart({ x: e.clientX, viewStart, start: startTime, end: endTime, span: viewDuration });

        if (type === 'scrub') {
            if (onScrubStart) onScrubStart();
            if (trackRef.current) {
                const rect = trackRef.current.getBoundingClientRect();
                const ratio = Math.max(0, Math.min(1, (e.clientX - rect.left - 8) / Math.max(1, rect.width - 16)));
                const time = viewStart + (ratio * viewDuration);
                onSeek(Math.max(minTime, Math.min(duration, time)));
            }
        }
    };

    const handleMouseMove = (e: MouseEvent) => {
        if (!isDragging || !trackRef.current) return;

        if (isDragging === 'range' && dragStart) {
            const width = Math.max(1, trackRef.current.getBoundingClientRect().width - 16);
            rangePointer.current = e.clientX;
            const shift = (e.clientX - dragStart.x) / width * dragStart.span + rangePan.current;
            const length = dragStart.end - dragStart.start;
            const start = Math.max(minTime, Math.min(duration - length, dragStart.start + shift));
            onRangeChange(start, start + length);
            return;
        }

        if (isDragging === 'pan' && dragStart) {
            const rect = trackRef.current.getBoundingClientRect();
            const deltaX = dragStart.x - e.clientX;
            const deltaRatio = deltaX / Math.max(1, rect.width - 16);
            const deltaTime = deltaRatio * dragStart.span;

            setViewStart(Math.max(minTime, Math.min(duration - viewDuration, dragStart.viewStart + deltaTime)));
            return;
        }

        const rect = trackRef.current.getBoundingClientRect();
        const rawRatio = (e.clientX - rect.left - 8) / Math.max(1, rect.width - 16);
        const ratio = Math.max(0, Math.min(1, rawRatio));
        let time = viewStart + (ratio * viewDuration);

        if (isDragging === 'start' || isDragging === 'end') {
            time = Math.max(minTime, Math.min(duration, viewStart + (rawRatio * viewDuration)));
            if (time > viewEnd) setViewStart(Math.max(minTime, Math.min(duration - viewDuration, time - viewDuration)));
            else if (time < viewStart) setViewStart(Math.max(minTime, time));
        }

        if (isDragging === 'scrub') {
            onSeek(Math.max(minTime, Math.min(duration, time)));
        } else if (isDragging === 'start') {
            const newStart = Math.min(time, endTime - 0.1);
            const clampedStart = Math.max(minTime, newStart);
            onRangeChange(clampedStart, endTime);
            if (onHandleDrag) onHandleDrag(clampedStart, 'start');
            else if (clampedStart > startTime && clampedStart >= currentTime) {
                onSeek(clampedStart);
            }
        } else if (isDragging === 'end') {
            const newEnd = Math.max(time, startTime + 0.1);
            const clampedEnd = Math.min(duration, newEnd);
            onRangeChange(startTime, clampedEnd);
            if (onHandleDrag) onHandleDrag(clampedEnd, 'end');
            else if (clampedEnd < endTime && clampedEnd <= currentTime) {
                onSeek(clampedEnd);
            }
        }
    };

    useEffect(() => {
        if (isDragging !== 'range' || !dragStart) return;
        let frame = 0;
        let previous = performance.now();
        const tick = (now: number) => {
            const dt = Math.min(0.05, (now - previous) / 1000);
            previous = now;
            const rect = trackRef.current?.getBoundingClientRect();
            if (rect) {
                const width = Math.max(1, rect.width - 16);
                const x = rangePointer.current - rect.left - 8;
                const edge = Math.min(40, width / 4);
                const pressure = x < edge ? -Math.min(1, (edge - x) / edge)
                    : x > width - edge ? Math.min(1, (x - width + edge) / edge) : 0;
                if (pressure) {
                    const length = dragStart.end - dragStart.start;
                    const pointerShift = (rangePointer.current - dragStart.x) / width * dragStart.span;
                    const oldStart = Math.max(minTime, Math.min(duration - length, dragStart.start + pointerShift + rangePan.current));
                    const speed = dragStart.span + totalSpan / 20 * pressure * pressure;
                    const start = Math.max(minTime, Math.min(duration - length, oldStart + pressure * speed * dt));
                    rangePan.current = start - dragStart.start - pointerShift;
                    if (start !== oldStart) {
                        rangeChange.current(start, start + length);
                        setViewStart(view => Math.max(minTime, Math.min(duration - dragStart.span, view + start - oldStart)));
                    }
                }
            }
            frame = requestAnimationFrame(tick);
        };
        frame = requestAnimationFrame(tick);
        return () => cancelAnimationFrame(frame);
    }, [isDragging, dragStart, duration, minTime, totalSpan]);

    const handleMouseUp = () => {
        if (isDragging === 'scrub' && onScrubEnd) {
            onScrubEnd();
        }
        setIsDragging(null);
        setDragStart(null);
    };

    useEffect(() => {
        if (isDragging) {
            window.addEventListener('mousemove', handleMouseMove);
            window.addEventListener('mouseup', handleMouseUp);
            window.addEventListener('blur', handleMouseUp);
            return () => {
                window.removeEventListener('mousemove', handleMouseMove);
                window.removeEventListener('mouseup', handleMouseUp);
                window.removeEventListener('blur', handleMouseUp);
            };
        }
    }, [isDragging, dragStart, viewStart, viewDuration, startTime, endTime, currentTime, duration, minTime, onSeek, onRangeChange, onScrubEnd, onHandleDrag]);

    const timeToPos = (time: number) => {
        return ((time - viewStart) / viewDuration) * 100;
    };

    const startPos = timeToPos(startTime);
    const endPos = timeToPos(endTime);
    const currentPos = timeToPos(currentTime);

    const edgeTolerance = viewDuration * 1e-6;
    const isStartVisible = startTime >= viewStart - edgeTolerance && startTime <= viewEnd + edgeTolerance;
    const isEndVisible = endTime >= viewStart - edgeTolerance && endTime <= viewEnd + edgeTolerance;
    const isCurrentVisible = currentTime >= viewStart && currentTime <= viewEnd;

    const handleLeft = (pos: number) => `calc(${Math.max(0, Math.min(100, pos))}% + ${8 - Math.max(0, Math.min(100, pos)) * 0.16}px)`;

    return (
        <div className="w-full space-y-2 select-none">
            {/* Time Info Header */}
            <div className="flex justify-between text-xs text-zinc-400 px-1 font-mono">
                <span>{formatTimeDetailed(viewStart)}</span>
                <span className="text-emerald-400 font-medium">
                    {formatTimeDetailed(startTime)} → {formatTimeDetailed(endTime)}
                </span>
                <span>{formatTimeDetailed(viewEnd)}</span>
            </div>

            {/* Main Track */}
            <div
                ref={trackRef}
                className="relative h-16 bg-zinc-900/50 rounded-lg border border-zinc-800 overflow-hidden cursor-pointer group"
                onMouseDown={(e) => handleMouseDown(e, 'scrub')}
                onAuxClick={e => e.preventDefault()}
            >
                {/* Track background / Time grid */}
                <div className="absolute inset-0 bg-zinc-800/30">
                    {/* Dynamic grid lines based on zoom */}
                    {Array.from({ length: 11 }, (_, i) => (
                        <div
                            key={i}
                            className="absolute top-0 bottom-0 border-l border-zinc-700/20"
                            style={{ left: `${i * 10}%` }}
                        >
                            <span className="text-[10px] text-zinc-600 ml-1 mt-1 block">
                                {formatTime(viewStart + (viewDuration * i / 10))}
                            </span>
                        </div>
                    ))}
                </div>

                {/* Selected Range (Highlight) */}
                <div
                    className="absolute top-0 h-full bg-emerald-500/20 border-t-2 border-b-2 border-emerald-500/50"
                    style={{
                        left: handleLeft(startPos),
                        right: `calc(100% - ${handleLeft(endPos)})`,
                        display: (endPos < 0 || startPos > 100) ? 'none' : 'block',
                        willChange: 'left, width',
                        transition: 'none'
                    }}
                />

                {/* A separate grip moves the selection; the rest of the track still seeks. */}
                {endPos >= 0 && startPos <= 100 && (
                    <div className="absolute bottom-0 h-5 cursor-grab active:cursor-grabbing z-20 flex items-center justify-center text-emerald-200 text-xs"
                        style={{ left: handleLeft(startPos), right: `calc(100% - ${handleLeft(endPos)})` }}
                        title="Drag to move the selected clip without seeking"
                        onMouseDown={e => handleMouseDown(e, 'range')}>⠿</div>
                )}

                {/* Playback Head (Scrubber) */}
                {isCurrentVisible && (
                    <div
                        className="absolute top-0 h-full w-0.5 bg-white z-20 shadow-[0_0_10px_rgba(255,255,255,0.5)] pointer-events-none"
                        style={{ left: handleLeft(currentPos) }}
                    >
                        <div className="absolute -top-1 -left-1.5 w-3 h-3 bg-white rounded-full shadow-sm"></div>
                    </div>
                )}

                {/* Start Handle */}
                <div
                    className="absolute top-0 h-full w-4 cursor-ew-resize z-30 group/handle -ml-2"
                    style={{ left: handleLeft(startPos), opacity: isStartVisible ? 1 : 0.5, transition: 'width 0.15s ease', willChange: 'left' }}
                    onMouseDown={(e) => handleMouseDown(e, 'start')}
                >
                    <div className="absolute inset-y-0 left-1/2 -translate-x-1/2 w-1 bg-emerald-500 rounded-full shadow-lg group-hover/handle:bg-emerald-400 transition-colors"></div>
                    <div className="absolute top-1/2 left-1/2 -translate-x-1/2 -translate-y-1/2 w-4 h-8 bg-emerald-500/20 rounded border border-emerald-500/50 backdrop-blur-sm"></div>
                </div>

                {/* End Handle */}
                <div
                    className="absolute top-0 h-full w-4 cursor-ew-resize z-30 group/handle -ml-2"
                    style={{ left: handleLeft(endPos), opacity: isEndVisible ? 1 : 0.5, transition: 'width 0.15s ease', willChange: 'left' }}
                    onMouseDown={(e) => handleMouseDown(e, 'end')}
                >
                    <div className="absolute inset-y-0 left-1/2 -translate-x-1/2 w-1 bg-emerald-500 rounded-full shadow-lg group-hover/handle:bg-emerald-400 transition-colors"></div>
                    <div className="absolute top-1/2 left-1/2 -translate-x-1/2 -translate-y-1/2 w-4 h-8 bg-emerald-500/20 rounded border border-emerald-500/50 backdrop-blur-sm"></div>
                </div>
            </div>

            {/* Clip Duration Footer */}
            <div className="flex justify-between items-center text-sm px-1">
                <span className="text-zinc-500 text-xs">
                    Scroll to zoom · Horizontal scroll / Shift+wheel to pan · Drag grip to move clip
                </span>
                <div>
                    <span className="text-zinc-500">Duration: </span>
                    <span className="text-emerald-400 font-bold font-mono">{formatTimeDetailed(endTime - startTime)}</span>
                </div>
            </div>
        </div>
    );
}
