// Mirrors the server DTOs in server/Dtos/Dtos.cs and
// server/Orchestration/CaptureStatus.cs.

/** Numeric because JobState is serialised as its enum value over SignalR. */
export const JOB_STATES = [
  "Idle",
  "PowerOn",
  "SelectVhs",
  "Rewind",
  "Play",
  "VerifyLock",
  "Capturing",
  "Stop",
  "RewindAfter",
  "Post",
  "Done",
  "AwaitingTape",
  "Failed",
  "Aborted",
] as const;

export const DECK_STATES = ["Unknown", "Stopped", "Playing", "Winding"] as const;

export interface CaptureStatus {
  jobId: number | null;
  tapeId: number | null;
  tapeLabel: string;
  state: number;
  activity: string;
  startedAt: string | null;
  elapsed: string;
  frames: number;
  droppedFrames: number;
  duplicatedFrames: number;
  fps: number;
  bytesWritten: number;
  deck: number;
  signalLocked: boolean;
  suspectedEnd: boolean;
  lastDetectorHit: string;
  lastDetectorHitAt: string | null;
  previewUrl: string;
  previewLive: boolean;
  queuedJobs: number;
  queueHalted: boolean;
  haltReason: string;
}

export interface Tape {
  id: number;
  label: string;
  collection: string;
  notes: string;
  expectedRuntimeMin: number;
  status: string;
  sourceDeck: string;
  createdAt: string;
  jobCount: number;
}

export interface Job {
  id: number;
  tapeId: number;
  tapeLabel: string;
  destinationProfileId: number;
  destinationName: string;
  state: string;
  endReason: string;
  queuePosition: number;
  createdAt: string;
  startedAt: string | null;
  endedAt: string | null;
  frameCount: number;
  droppedFrames: number;
  duplicatedFrames: number;
  masterPath: string | null;
  derivativePath: string | null;
  masterChecksum: string | null;
  tapeRetryCount: number;
  needsReview: boolean;
  warnings: string[];
}

export interface Profile {
  id: number;
  name: string;
  rootPath: string;
  pathTemplate: string;
  container: string;
  masterCodecArgs: string;
  derivativeCodecArgs: string;
  keepMaster: boolean;
  makeDerivative: boolean;
}

export interface CaptureEventDto {
  id: number;
  timestamp: string;
  kind: string;
  detail: string;
}

export interface CaptureInput {
  index: number;
  name: string;
  isCurrent: boolean;
  /** Only populated for the current input; null for the others. */
  hasSignal: boolean | null;
}

export const TRANSPORT_COMMANDS = [
  "SelectVhs",
  "Play",
  "Pause",
  "Stop",
  "Rewind",
  "FastForward",
] as const;

export type TransportCommand = (typeof TRANSPORT_COMMANDS)[number];
