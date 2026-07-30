import { HubConnectionBuilder, HubConnectionState, LogLevel } from "@microsoft/signalr";
import { useEffect, useRef, useState } from "react";
import { api } from "./api";
import type { CaptureEventDto, CaptureStatus } from "./types";

const MAX_LIVE_EVENTS = 200;

/**
 * Live capture state. SignalR is the primary channel; a slow poll runs alongside
 * it so the panel still updates if the socket cannot be established (a proxy that
 * will not upgrade, for instance) rather than silently showing stale numbers.
 */
export function useCaptureStatus() {
  const [status, setStatus] = useState<CaptureStatus | null>(null);
  const [events, setEvents] = useState<CaptureEventDto[]>([]);
  const [connected, setConnected] = useState(false);
  const eventSeq = useRef(0);

  useEffect(() => {
    let disposed = false;

    const connection = new HubConnectionBuilder()
      .withUrl("/hub/capture")
      .withAutomaticReconnect()
      .configureLogging(LogLevel.Warning)
      .build();

    connection.on("status", (next: CaptureStatus) => {
      if (!disposed) setStatus(next);
    });

    connection.on("captureEvent", (evt: Omit<CaptureEventDto, "id">) => {
      if (disposed) return;
      setEvents((prev) =>
        [{ ...evt, id: --eventSeq.current }, ...prev].slice(0, MAX_LIVE_EVENTS),
      );
    });

    connection.onreconnected(() => setConnected(true));
    connection.onclose(() => setConnected(false));

    connection
      .start()
      .then(() => !disposed && setConnected(true))
      .catch(() => !disposed && setConnected(false));

    // Fallback poll. Cheap, and only meaningful while the hub is down.
    const poll = window.setInterval(() => {
      if (connection.state === HubConnectionState.Connected) return;
      api.status().then(
        (s) => !disposed && setStatus(s),
        () => undefined,
      );
    }, 5000);

    api.status().then(
      (s) => !disposed && setStatus((current) => current ?? s),
      () => undefined,
    );

    return () => {
      disposed = true;
      window.clearInterval(poll);
      connection.stop().catch(() => undefined);
    };
  }, []);

  return { status, events, connected };
}
