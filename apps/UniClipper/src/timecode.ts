/** Preserve the trimmer's fractional boundary through the IPC/media pipeline. */
export function formatTimeString(seconds: number): string {
  const totalMilliseconds = Math.round(Math.max(0, seconds) * 1000);
  const hrs = Math.floor(totalMilliseconds / 3_600_000);
  const mins = Math.floor((totalMilliseconds % 3_600_000) / 60_000);
  const secs = Math.floor((totalMilliseconds % 60_000) / 1000);
  const millis = totalMilliseconds % 1000;

  return `${hrs.toString().padStart(2, '0')}:${mins.toString().padStart(2, '0')}:${secs.toString().padStart(2, '0')}.${millis.toString().padStart(3, '0')}`;
}
