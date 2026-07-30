import { useEffect, useState } from "react";
import { api } from "../api";
import { clock, severity, timestamp } from "../format";
import type { CaptureEventDto, Job } from "../types";

interface Props {
  jobs: Job[];
  currentJobId: number | null;
  onChanged: () => void;
}

export default function JobsPanel({ jobs, currentJobId, onChanged }: Props) {
  const [selected, setSelected] = useState<Job | null>(null);

  const queued = jobs.filter((j) => j.state === "Idle");
  const history = jobs.filter((j) => j.state !== "Idle");

  return (
    <>
      <div className="panel">
        <h2>Queue ({queued.length})</h2>
        <div className="scroll-x">
          <table>
            <thead>
              <tr>
                <th>Pos</th>
                <th>Job</th>
                <th>Tape</th>
                <th>Destination</th>
                <th />
              </tr>
            </thead>
            <tbody>
              {queued.length === 0 && (
                <tr>
                  <td colSpan={5} className="empty">
                    Nothing queued.
                  </td>
                </tr>
              )}
              {queued.map((job) => (
                <tr key={job.id}>
                  <td className="mono muted">{job.queuePosition}</td>
                  <td className="mono">#{job.id}</td>
                  <td>{job.tapeLabel}</td>
                  <td className="muted">{job.destinationName}</td>
                  <td>
                    <button
                      className="action danger"
                      onClick={async () => {
                        try {
                          await api.removeJob(job.id);
                        } catch (e) {
                          alert(e instanceof Error ? e.message : String(e));
                        }
                        onChanged();
                      }}
                    >
                      Remove
                    </button>
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      </div>

      <div className="panel">
        <h2>History ({history.length})</h2>
        <div className="scroll-x">
          <table>
            <thead>
              <tr>
                <th>Job</th>
                <th>Tape</th>
                <th>State</th>
                <th>Ended because</th>
                <th>Frames</th>
                <th>Drops</th>
                <th>Finished</th>
                <th />
              </tr>
            </thead>
            <tbody>
              {history.length === 0 && (
                <tr>
                  <td colSpan={8} className="empty">
                    No completed jobs yet.
                  </td>
                </tr>
              )}
              {history.map((job) => (
                <tr key={job.id}>
                  <td className="mono">
                    #{job.id}
                    {job.id === currentJobId && <span className="badge live"> running</span>}
                  </td>
                  <td>{job.tapeLabel}</td>
                  <td>
                    <span className={`badge ${severity(job.state)}`}>{job.state}</span>
                  </td>
                  <td>
                    <span className={`badge ${severity(job.endReason)}`}>{job.endReason}</span>
                  </td>
                  <td className="mono">{job.frameCount.toLocaleString()}</td>
                  <td
                    className="mono"
                    style={job.droppedFrames > 0 ? { color: "var(--warn)" } : undefined}
                  >
                    {job.droppedFrames}
                  </td>
                  <td className="muted">{timestamp(job.endedAt)}</td>
                  <td>
                    <button className="action" onClick={() => setSelected(job)}>
                      Details
                    </button>
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      </div>

      {selected && <JobDetail job={selected} onClose={() => setSelected(null)} />}
    </>
  );
}

function JobDetail({ job, onClose }: { job: Job; onClose: () => void }) {
  const [events, setEvents] = useState<CaptureEventDto[] | null>(null);
  const [error, setError] = useState("");

  useEffect(() => {
    let cancelled = false;
    api.jobEvents(job.id).then(
      (e) => !cancelled && setEvents(e),
      (e) => !cancelled && setError(e instanceof Error ? e.message : String(e)),
    );
    return () => {
      cancelled = true;
    };
  }, [job.id]);

  return (
    <div className="panel">
      <div className="row" style={{ justifyContent: "space-between" }}>
        <h2 style={{ margin: 0 }}>
          Job #{job.id} — {job.tapeLabel}
        </h2>
        <button className="action" onClick={onClose}>
          Close
        </button>
      </div>

      {job.warnings.length > 0 && (
        <div className="banner warn" style={{ marginTop: ".75rem" }}>
          <strong>Needs review</strong>
          <ul style={{ margin: ".4rem 0 0", paddingLeft: "1.1rem" }}>
            {job.warnings.map((w, i) => (
              <li key={i}>{w}</li>
            ))}
          </ul>
        </div>
      )}

      <dl style={{ margin: ".75rem 0", display: "grid", gridTemplateColumns: "auto 1fr", gap: ".3rem .9rem" }}>
        <dt className="muted">Started</dt>
        <dd style={{ margin: 0 }}>{timestamp(job.startedAt)}</dd>
        <dt className="muted">Ended</dt>
        <dd style={{ margin: 0 }}>{timestamp(job.endedAt)}</dd>
        <dt className="muted">Master</dt>
        <dd style={{ margin: 0 }} className="mono">
          {job.masterPath ?? "—"}
        </dd>
        <dt className="muted">Derivative</dt>
        <dd style={{ margin: 0 }} className="mono">
          {job.derivativePath ?? "—"}
        </dd>
        <dt className="muted">Checksum</dt>
        <dd style={{ margin: 0 }} className="mono">
          {job.masterChecksum ?? <span className="error">not checksummed</span>}
        </dd>
        <dt className="muted">Whole-tape retries</dt>
        <dd style={{ margin: 0 }}>{job.tapeRetryCount}</dd>
      </dl>

      <h2>Audit log</h2>
      {error && <div className="error">{error}</div>}
      <div className="log">
        {events === null && <div className="muted">Loading…</div>}
        {events?.length === 0 && <div className="muted">No events recorded.</div>}
        {events?.map((e) => (
          <div key={e.id}>
            <span className="ts mono">{clock(e.timestamp)}</span>
            <span className={`kind ${e.kind}`}>{e.kind}</span>
            <span>{e.detail}</span>
          </div>
        ))}
      </div>
    </div>
  );
}
