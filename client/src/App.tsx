import { useCallback, useEffect, useState } from "react";
import { api } from "./api";
import InventoryPanel from "./components/InventoryPanel";
import JobsPanel from "./components/JobsPanel";
import LivePanel from "./components/LivePanel";
import OverridePanel from "./components/OverridePanel";
import { useCaptureStatus } from "./useCaptureStatus";
import type { Job, Profile, Tape } from "./types";

const TABS = ["Live", "Queue & history", "Inventory", "Deck"] as const;
type Tab = (typeof TABS)[number];

export default function App() {
  const { status, events, connected } = useCaptureStatus();
  const [tab, setTab] = useState<Tab>("Live");

  const [tapes, setTapes] = useState<Tape[]>([]);
  const [jobs, setJobs] = useState<Job[]>([]);
  const [profiles, setProfiles] = useState<Profile[]>([]);

  const refresh = useCallback(() => {
    api.tapes().then(setTapes, () => undefined);
    api.jobs().then(setJobs, () => undefined);
    api.profiles().then(setProfiles, () => undefined);
  }, []);

  useEffect(() => {
    refresh();
    // The tables are cheap and change on the server's schedule, not the user's.
    const timer = window.setInterval(refresh, 10_000);
    return () => window.clearInterval(timer);
  }, [refresh]);

  // A job starting or finishing changes both tables; re-pull when the id flips.
  useEffect(() => {
    refresh();
  }, [status?.jobId, status?.state, refresh]);

  return (
    <div className="app">
      <header className="top">
        <h1>VHS digitising rig</h1>
        {status && status.queuedJobs > 0 && (
          <span className="badge">{status.queuedJobs} queued</span>
        )}
        {status?.jobId != null && <span className="badge live">capturing</span>}
      </header>

      {status?.queueHalted && (
        <div className="banner">
          <strong>The queue is halted.</strong>{" "}
          {status.haltReason || "Repeated failure; waiting for a human."}
          <div className="row" style={{ marginTop: ".6rem" }}>
            <button
              className="action"
              onClick={async () => {
                await api.resume().catch(() => undefined);
                refresh();
              }}
            >
              Resume queue
            </button>
          </div>
        </div>
      )}

      <nav className="tabs">
        {TABS.map((t) => (
          <button key={t} role="tab" aria-selected={tab === t} onClick={() => setTab(t)}>
            {t}
          </button>
        ))}
      </nav>

      {tab === "Live" && (
        <LivePanel
          status={status}
          events={events}
          connected={connected}
          onAction={refresh}
        />
      )}

      {tab === "Queue & history" && (
        <JobsPanel jobs={jobs} currentJobId={status?.jobId ?? null} onChanged={refresh} />
      )}

      {tab === "Inventory" && (
        <InventoryPanel tapes={tapes} profiles={profiles} onChanged={refresh} />
      )}

      {tab === "Deck" && <OverridePanel profiles={profiles} />}
    </div>
  );
}
