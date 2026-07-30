import { useEffect, useRef } from "react";
import Hls from "hls.js";
import { api } from "../api";
import { bytes, clock, deckStateName, elapsed, jobStateName } from "../format";
import type { CaptureEventDto, CaptureStatus } from "../types";

interface Props {
  status: CaptureStatus | null;
  events: CaptureEventDto[];
  connected: boolean;
  onAction: () => void;
}

export default function LivePanel({ status, events, connected, onAction }: Props) {
  if (!status) return <div className="panel empty">Connecting…</div>;

  const running = status.jobId !== null;

  async function run(action: () => Promise<unknown>) {
    try {
      await action();
    } catch (error) {
      alert(error instanceof Error ? error.message : String(error));
    } finally {
      onAction();
    }
  }

  return (
    <>
      <div className="panel">
        <h2>
          Now capturing{" "}
          {connected ? (
            <span className="badge ok">live</span>
          ) : (
            <span className="badge warn">reconnecting</span>
          )}
        </h2>

        <div className="row" style={{ marginBottom: ".9rem" }}>
          <strong style={{ fontSize: "1.05rem" }}>
            {running ? status.tapeLabel || `Tape ${status.tapeId}` : "Idle"}
          </strong>
          <span className="badge">{jobStateName(status.state)}</span>
          {status.suspectedEnd && <span className="badge warn">suspected end</span>}
          {status.signalLocked && <span className="badge ok">signal locked</span>}
          <span className="muted">{status.activity}</span>
        </div>

        <div className="grid status">
          <Stat label="Elapsed" value={elapsed(status.elapsed)} />
          <Stat label="Deck" value={deckStateName(status.deck)} />
          <Stat label="Frames" value={status.frames.toLocaleString()} />
          <Stat label="FPS" value={status.fps ? status.fps.toFixed(1) : "—"} />
          <Stat
            label="Dropped"
            value={status.droppedFrames.toLocaleString()}
            tone={status.droppedFrames > 0 ? "warn" : undefined}
          />
          <Stat
            label="Duplicated"
            value={status.duplicatedFrames.toLocaleString()}
            tone={status.duplicatedFrames > 0 ? "warn" : undefined}
          />
          <Stat label="Written" value={bytes(status.bytesWritten)} />
          <Stat label="Queued" value={String(status.queuedJobs)} />
        </div>

        <div className="stat" style={{ marginTop: ".75rem" }}>
          <div className="label">Last detector hit</div>
          <div className="value small">
            {status.lastDetectorHit || <span className="muted">none</span>}
            {status.lastDetectorHitAt && (
              <span className="muted"> · {clock(status.lastDetectorHitAt)}</span>
            )}
          </div>
        </div>

        <div className="row" style={{ marginTop: ".9rem" }}>
          <button
            className="action"
            disabled={!running}
            onClick={() => run(api.forceEnd)}
            title="End the capture now and keep what has been written"
          >
            Force end capture
          </button>
          <button
            className="action danger"
            disabled={!running}
            onClick={() => {
              if (confirm("Abort this job? The master will be incomplete.")) run(api.abort);
            }}
          >
            Abort job
          </button>
        </div>
      </div>

      <div className="grid two">
        <div className="panel">
          <h2>Preview</h2>
          <Preview url={status.previewUrl} active={running} />
        </div>

        <div className="panel">
          <h2>Live log</h2>
          <div className="log">
            {events.length === 0 && <div className="muted">No events yet.</div>}
            {events.map((e) => (
              <div key={e.id}>
                <span className="ts mono">{clock(e.timestamp)}</span>
                <span className={`kind ${e.kind}`}>{e.kind}</span>
                <span>{e.detail}</span>
              </div>
            ))}
          </div>
        </div>
      </div>
    </>
  );
}

function Stat({ label, value, tone }: { label: string; value: string; tone?: "warn" }) {
  return (
    <div className="stat">
      <div className="label">{label}</div>
      <div className="value" style={tone === "warn" ? { color: "var(--warn)" } : undefined}>
        {value}
      </div>
    </div>
  );
}

/**
 * HLS preview off the low-res tee. Safari plays HLS natively; everything else
 * needs hls.js.
 */
function Preview({ url, active }: { url: string; active: boolean }) {
  const video = useRef<HTMLVideoElement>(null);

  useEffect(() => {
    const element = video.current;
    if (!element || !url || !active) return;

    if (element.canPlayType("application/vnd.apple.mpegurl")) {
      element.src = url;
      return;
    }

    if (!Hls.isSupported()) return;

    const hls = new Hls({ liveDurationInfinity: true, lowLatencyMode: true });
    hls.loadSource(url);
    hls.attachMedia(element);
    return () => hls.destroy();
  }, [url, active]);

  if (!url || !active)
    return <div className="empty">No capture running, so there is nothing to preview.</div>;

  return <video ref={video} muted autoPlay playsInline controls />;
}
