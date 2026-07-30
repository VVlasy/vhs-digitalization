import { useEffect, useRef, useState } from "react";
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
          <h2>
            Preview{" "}
            {running ? (
              <span className="badge live">capturing</span>
            ) : status.previewLive ? (
              <span className="badge ok">device monitor</span>
            ) : (
              <span className="badge warn">no signal</span>
            )}
          </h2>
          <Preview url={status.previewUrl} live={status.previewLive} />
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
 * HLS preview. During a capture this is the job's own low-res tee; between jobs
 * it is the idle device monitor, which is what makes lining up the deck and
 * checking the S-Video lead possible without starting a job.
 *
 * Safari plays HLS natively; everything else needs hls.js.
 */
function Preview({ url, live }: { url: string; live: boolean }) {
  const video = useRef<HTMLVideoElement>(null);
  const [error, setError] = useState("");

  useEffect(() => {
    const element = video.current;
    if (!element || !url || !live) return;

    setError("");

    // hls.js FIRST, native only as the fallback. The reverse order looks
    // reasonable but is a trap: canPlayType returns "", "maybe" or "probably",
    // and Chrome and Edge answer "maybe" for HLS despite having no native
    // support for it. "maybe" is truthy, so a canPlayType-first check hands the
    // playlist to a browser that cannot decode it and never reaches hls.js —
    // leaving a <video> with an unplayable source, which presents as a player
    // whose controls do nothing at all.
    if (Hls.isSupported()) {
      const hls = new Hls({ liveDurationInfinity: true, lowLatencyMode: true });
      hls.loadSource(url);
      hls.attachMedia(element);

      // The playlist genuinely disappears while the device changes hands
      // between the idle monitor and a capture, so recover rather than die.
      hls.on(Hls.Events.ERROR, (_, data) => {
        if (!data.fatal) return;

        if (data.type === Hls.ErrorTypes.NETWORK_ERROR) {
          setError("Lost the preview stream; reconnecting…");
          hls.startLoad();
        } else if (data.type === Hls.ErrorTypes.MEDIA_ERROR) {
          setError("Preview decode error; recovering…");
          hls.recoverMediaError();
        } else {
          setError(`Preview failed: ${data.details}`);
          hls.destroy();
        }
      });

      hls.on(Hls.Events.FRAG_LOADED, () => setError(""));

      return () => hls.destroy();
    }

    // Safari and iOS: no MSE, but real native HLS.
    if (element.canPlayType("application/vnd.apple.mpegurl")) {
      element.src = url;
      return;
    }

    setError("This browser cannot play HLS.");
  }, [url, live]);

  if (!url)
    return <div className="empty">Preview is disabled in the capture settings.</div>;

  if (!live)
    return (
      <div className="empty">
        Nothing is streaming the capture device right now. This resolves itself
        once the device is free — or check that it is present and not in use.
      </div>
    );

  return (
    <>
      {/* Not muted by default: this is a monitor, and confirming the audio path
          is half of what it is for. autoPlay is dropped with it — a browser will
          refuse to autoplay with sound, and the resulting rejected play() looks
          exactly like a broken player. The user presses play. */}
      <video ref={video} playsInline controls />
      {error && (
        <div className="muted" style={{ marginTop: ".5rem", fontSize: ".8rem" }}>
          {error}
        </div>
      )}
    </>
  );
}
