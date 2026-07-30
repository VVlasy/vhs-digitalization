import { useEffect, useRef, useState } from "react";
import Hls from "hls.js";
import { api } from "../api";
import { bytes, clock, deckStateName, elapsed, jobStateName } from "../format";
import type {
  CaptureEventDto,
  CaptureInput as CaptureInputDto,
  CaptureStatus,
} from "../types";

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
            ) : !status.previewLive ? (
              <span className="badge warn">not streaming</span>
            ) : status.signalLocked ? (
              <span className="badge ok">signal locked</span>
            ) : (
              // Streaming happily, but the decoder has no sync — a flat grey
              // frame. Distinguished from "not streaming", because the fix is
              // completely different: check the deck and the lead, not the app.
              <span className="badge warn">no signal</span>
            )}
          </h2>
          <Preview url={status.previewUrl} live={status.previewLive} />
          <InputSwitch running={running} signalLocked={status.signalLocked} />
          {status.previewLive && !status.signalLocked && !running && (
            <div className="muted" style={{ marginTop: ".5rem", fontSize: ".8rem" }}>
              The capture device is streaming, but reports no sync lock — a flat grey
              picture is what that looks like. Check the deck is powered on and playing,
              and try the other input above.
            </div>
          )}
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

/**
 * Switches the capture card between Composite and S-Video.
 *
 * Which socket the deck is actually in is not something the software can work
 * out — the driver only reports sync status for the input currently selected,
 * and reports a misleading default "ok" for the others. So the way to settle it
 * is to try one, look at the picture, and try the other.
 */
function InputSwitch({ running, signalLocked }: { running: boolean; signalLocked: boolean }) {
  const [inputs, setInputs] = useState<CaptureInputDto[] | null>(null);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState("");

  useEffect(() => {
    let cancelled = false;
    api.captureInputs().then(
      (list) => !cancelled && setInputs(list),
      () => !cancelled && setInputs([]),
    );
    return () => {
      cancelled = true;
    };
    // Re-read when the signal state flips: switching input is how you chase it.
  }, [signalLocked]);

  async function select(index: number) {
    setBusy(true);
    setError("");
    try {
      setInputs(await api.selectCaptureInput(index));
    } catch (e) {
      setError(e instanceof Error ? e.message : String(e));
    } finally {
      setBusy(false);
    }
  }

  if (!inputs || inputs.length === 0) return null;

  return (
    <div style={{ marginTop: ".6rem" }}>
      <div className="label" style={{ marginBottom: ".25rem" }}>
        Capture input
      </div>
      <div className="row">
        {inputs.map((input) => (
          <button
            key={input.index}
            className={`action${input.isCurrent ? " primary" : ""}`}
            // Switching mid-capture would change the source underneath the
            // master being written.
            disabled={busy || running || input.isCurrent}
            title={running ? "Not while a capture is running" : `Switch to ${input.name}`}
            onClick={() => select(input.index)}
          >
            {input.name}
            {input.isCurrent && input.hasSignal !== null && (
              <span className={`badge ${input.hasSignal ? "ok" : "warn"}`} style={{ marginLeft: ".4rem" }}>
                {input.hasSignal ? "signal" : "no signal"}
              </span>
            )}
          </button>
        ))}
        {busy && <span className="muted">switching…</span>}
      </div>
      {error && (
        <div className="error" style={{ marginTop: ".4rem", fontSize: ".8rem" }}>
          {error}
        </div>
      )}
    </div>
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
/** Seconds behind the live edge before we snap forward to it. */
const LIVE_EDGE_TOLERANCE = 6;

function Preview({ url, live }: { url: string; live: boolean }) {
  const video = useRef<HTMLVideoElement>(null);
  const [error, setError] = useState("");
  const [muted, setMuted] = useState(true);

  useEffect(() => {
    const element = video.current;
    if (!element || !url || !live) return;

    setError("");

    // Nothing here ever pauses. A paused live stream just falls further behind,
    // and the recovery from that is a seek to the live edge anyway — so the
    // monitor stays playing and is kept pinned to the edge instead.
    const keepRolling = () => void element.play().catch(() => undefined);

    // hls.js FIRST, native only as the fallback. The reverse order looks
    // reasonable but is a trap: canPlayType returns "", "maybe" or "probably",
    // and Chrome and Edge answer "maybe" for HLS despite having no native
    // support for it. "maybe" is truthy, so a canPlayType-first check hands the
    // playlist to a browser that cannot decode it and never reaches hls.js —
    // leaving a <video> with an unplayable source, which presents as a player
    // whose controls do nothing at all.
    if (Hls.isSupported()) {
      const hls = new Hls({
        liveDurationInfinity: true,
        lowLatencyMode: true,
        // Start at the edge rather than at the front of the segment window.
        liveSyncDurationCount: 2,
      });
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

      hls.on(Hls.Events.MANIFEST_PARSED, keepRolling);
      hls.on(Hls.Events.FRAG_LOADED, () => setError(""));

      // Buffer stalls, a backgrounded tab and the gap while the device changes
      // hands all leave playback trailing the edge. Snap it forward rather than
      // letting the "live" view quietly drift minutes into the past.
      const pin = window.setInterval(() => {
        const target = hls.liveSyncPosition;
        if (target === null || Number.isNaN(target)) return;
        if (target - element.currentTime > LIVE_EDGE_TOLERANCE) element.currentTime = target;
        if (element.paused) keepRolling();
      }, 4000);

      return () => {
        window.clearInterval(pin);
        hls.destroy();
      };
    }

    // Safari and iOS: no MSE, but real native HLS.
    if (element.canPlayType("application/vnd.apple.mpegurl")) {
      element.src = url;
      keepRolling();

      const pin = window.setInterval(() => {
        // Native HLS exposes the edge as the end of the seekable range.
        const { seekable } = element;
        if (seekable.length === 0) return;
        const target = seekable.end(seekable.length - 1);
        if (target - element.currentTime > LIVE_EDGE_TOLERANCE) element.currentTime = target;
        if (element.paused) keepRolling();
      }, 4000);

      return () => window.clearInterval(pin);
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
      {/* No `controls`: a monitor should not offer a pause button, and pausing a
          live stream just accumulates drift. Muted because every browser blocks
          autoplay with sound — the unmute button below is the user gesture that
          turns it on, which is the only way audio can be reached without
          restoring the full control bar. */}
      <video ref={video} autoPlay muted playsInline />

      <div className="row" style={{ marginTop: ".5rem" }}>
        <button
          className="action"
          onClick={() => {
            const element = video.current;
            if (!element) return;
            element.muted = !element.muted;
            setMuted(element.muted);
            // Unmuting can be what finally satisfies autoplay policy, so make
            // sure it is actually rolling.
            void element.play().catch(() => undefined);
          }}
        >
          {muted ? "Unmute" : "Mute"}
        </button>
        <button className="action" onClick={() => void video.current?.requestFullscreen?.()}>
          Fullscreen
        </button>
      </div>

      {error && (
        <div className="muted" style={{ marginTop: ".5rem", fontSize: ".8rem" }}>
          {error}
        </div>
      )}
    </>
  );
}
