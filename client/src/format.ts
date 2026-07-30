import { DECK_STATES, JOB_STATES } from "./types";

export function jobStateName(value: number): string {
  return JOB_STATES[value] ?? `State ${value}`;
}

export function deckStateName(value: number): string {
  return DECK_STATES[value] ?? "Unknown";
}

/** Formats the .NET TimeSpan string the status carries (e.g. "01:23:45.67"). */
export function elapsed(timespan: string | undefined): string {
  if (!timespan) return "00:00:00";
  const [h = "0", m = "0", s = "0"] = timespan.split(":");
  const seconds = Math.floor(Number(s) || 0);
  return `${h.padStart(2, "0")}:${m.padStart(2, "0")}:${String(seconds).padStart(2, "0")}`;
}

export function bytes(value: number): string {
  if (!value) return "0 B";
  const units = ["B", "KB", "MB", "GB", "TB"];
  const i = Math.min(Math.floor(Math.log(value) / Math.log(1024)), units.length - 1);
  return `${(value / 1024 ** i).toFixed(i === 0 ? 0 : 1)} ${units[i]}`;
}

export function timestamp(iso: string | null): string {
  if (!iso) return "—";
  return new Date(iso).toLocaleString();
}

export function clock(iso: string): string {
  return new Date(iso).toLocaleTimeString();
}

/** Maps a job/tape status word to a badge severity. */
export function severity(status: string): "ok" | "warn" | "bad" | "" {
  switch (status) {
    case "Done":
    case "Captured":
      return "ok";
    case "NeedsReview":
    case "SuspectedEnd":
    case "TimeoutTerminated":
      return "warn";
    case "Failed":
    case "Aborted":
      return "bad";
    default:
      return "";
  }
}
