import type {
  CaptureEventDto,
  CaptureInput,
  CaptureStatus,
  Job,
  Profile,
  Tape,
  TransportCommand,
} from "./types";

export class ApiError extends Error {
  constructor(
    message: string,
    readonly status: number,
  ) {
    super(message);
  }
}

async function request<T>(path: string, init?: RequestInit): Promise<T> {
  const response = await fetch(path, {
    ...init,
    headers: init?.body
      ? { "Content-Type": "application/json", ...init?.headers }
      : init?.headers,
  });

  if (!response.ok) {
    // The API reports failures as { error: "..." }; fall back to the status text
    // when the body is empty or not JSON (e.g. a proxy error page).
    let message = response.statusText;
    try {
      const body = await response.json();
      if (body?.error) message = body.error;
    } catch {
      /* keep statusText */
    }
    throw new ApiError(message, response.status);
  }

  if (response.status === 204) return undefined as T;
  return (await response.json()) as T;
}

export const api = {
  status: () => request<CaptureStatus>("/api/status"),

  tapes: () => request<Tape[]>("/api/tapes"),
  createTape: (input: Partial<Tape>) =>
    request<Tape>("/api/tapes", { method: "POST", body: JSON.stringify(input) }),
  updateTape: (id: number, input: Partial<Tape>) =>
    request<Tape>(`/api/tapes/${id}`, { method: "PUT", body: JSON.stringify(input) }),
  deleteTape: (id: number) => request<void>(`/api/tapes/${id}`, { method: "DELETE" }),

  jobs: () => request<Job[]>("/api/jobs"),
  job: (id: number) => request<Job>(`/api/jobs/${id}`),
  jobEvents: (id: number) => request<CaptureEventDto[]>(`/api/jobs/${id}/events`),
  enqueue: (tapeId: number, destinationProfileId?: number) =>
    request<Job>("/api/jobs", {
      method: "POST",
      body: JSON.stringify({ tapeId, destinationProfileId }),
    }),
  removeJob: (id: number) => request<void>(`/api/jobs/${id}`, { method: "DELETE" }),

  profiles: () => request<Profile[]>("/api/profiles"),

  queue: () => request<{ isHalted: boolean; haltReason: string; currentJobId: number | null }>("/api/queue"),
  halt: (reason: string) =>
    request<unknown>("/api/queue/halt", { method: "POST", body: JSON.stringify({ reason }) }),
  resume: () => request<unknown>("/api/queue/resume", { method: "POST" }),

  forceEnd: () => request<unknown>("/api/capture/force-end", { method: "POST" }),
  abort: () => request<unknown>("/api/capture/abort", { method: "POST" }),

  captureInputs: () => request<CaptureInput[]>("/api/capture/inputs"),
  selectCaptureInput: (index: number) =>
    request<CaptureInput[]>(`/api/capture/inputs/${index}`, { method: "POST" }),

  deck: () => request<{ state: string }>("/api/deck"),
  sendTransport: (command: TransportCommand) =>
    request<{ sent: string; observed: string }>(`/api/deck/${command}`, { method: "POST" }),
  mains: (on: boolean) =>
    request<unknown>(`/api/deck/mains/${on ? "on" : "off"}`, { method: "POST" }),
};
