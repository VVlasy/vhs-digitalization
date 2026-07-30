import { useState } from "react";
import { api } from "../api";
import { severity, timestamp } from "../format";
import type { Profile, Tape } from "../types";

interface Props {
  tapes: Tape[];
  profiles: Profile[];
  onChanged: () => void;
}

const EMPTY = { label: "", collection: "", notes: "", expectedRuntimeMin: 180, sourceDeck: "" };

export default function InventoryPanel({ tapes, profiles, onChanged }: Props) {
  const [draft, setDraft] = useState({ ...EMPTY });
  const [editing, setEditing] = useState<number | null>(null);
  const [error, setError] = useState("");
  const [busy, setBusy] = useState(false);

  async function guard(action: () => Promise<unknown>) {
    setBusy(true);
    setError("");
    try {
      await action();
      onChanged();
    } catch (e) {
      setError(e instanceof Error ? e.message : String(e));
    } finally {
      setBusy(false);
    }
  }

  function submit(e: React.FormEvent) {
    e.preventDefault();
    if (!draft.label.trim()) {
      setError("A label is required.");
      return;
    }
    guard(async () => {
      if (editing !== null) await api.updateTape(editing, draft);
      else await api.createTape(draft);
      setDraft({ ...EMPTY });
      setEditing(null);
    });
  }

  return (
    <div className="grid two">
      <div className="panel">
        <h2>{editing !== null ? `Edit tape ${editing}` : "Add a tape"}</h2>
        {error && <div className="error" style={{ marginBottom: ".5rem" }}>{error}</div>}

        <form onSubmit={submit}>
          <div className="field">
            <label htmlFor="label">Label</label>
            <input
              id="label"
              value={draft.label}
              onChange={(e) => setDraft({ ...draft, label: e.target.value })}
              placeholder="Christmas 1994"
            />
          </div>
          <div className="field">
            <label htmlFor="collection">Collection</label>
            <input
              id="collection"
              value={draft.collection}
              onChange={(e) => setDraft({ ...draft, collection: e.target.value })}
              placeholder="Family"
            />
            <span className="muted" style={{ fontSize: ".72rem" }}>
              Used by the destination path template.
            </span>
          </div>
          <div className="field">
            <label htmlFor="runtime">Expected runtime (minutes)</label>
            <input
              id="runtime"
              type="number"
              min={1}
              max={600}
              value={draft.expectedRuntimeMin}
              onChange={(e) =>
                setDraft({ ...draft, expectedRuntimeMin: Number(e.target.value) || 180 })
              }
            />
          </div>
          <div className="field">
            <label htmlFor="notes">Notes</label>
            <textarea
              id="notes"
              rows={3}
              value={draft.notes}
              onChange={(e) => setDraft({ ...draft, notes: e.target.value })}
            />
          </div>

          <div className="row">
            <button className="action primary" type="submit" disabled={busy}>
              {editing !== null ? "Save" : "Add tape"}
            </button>
            {editing !== null && (
              <button
                className="action"
                type="button"
                onClick={() => {
                  setEditing(null);
                  setDraft({ ...EMPTY });
                }}
              >
                Cancel
              </button>
            )}
          </div>
        </form>
      </div>

      <div className="panel">
        <h2>Inventory ({tapes.length})</h2>
        <div className="scroll-x">
          <table>
            <thead>
              <tr>
                <th>#</th>
                <th>Label</th>
                <th>Collection</th>
                <th>Status</th>
                <th>Added</th>
                <th />
              </tr>
            </thead>
            <tbody>
              {tapes.length === 0 && (
                <tr>
                  <td colSpan={6} className="empty">
                    No tapes yet.
                  </td>
                </tr>
              )}
              {tapes.map((tape) => (
                <tr key={tape.id}>
                  <td className="mono muted">{tape.id}</td>
                  <td>{tape.label}</td>
                  <td className="muted">{tape.collection || "—"}</td>
                  <td>
                    <span className={`badge ${severity(tape.status)}`}>{tape.status}</span>
                  </td>
                  <td className="muted">{timestamp(tape.createdAt)}</td>
                  <td>
                    <div className="row">
                      <button
                        className="action"
                        disabled={busy || profiles.length === 0}
                        onClick={() => guard(() => api.enqueue(tape.id))}
                        title={
                          profiles.length === 0
                            ? "Create a destination profile first"
                            : "Add to the capture queue"
                        }
                      >
                        Queue
                      </button>
                      <button
                        className="action"
                        onClick={() => {
                          setEditing(tape.id);
                          setDraft({
                            label: tape.label,
                            collection: tape.collection,
                            notes: tape.notes,
                            expectedRuntimeMin: tape.expectedRuntimeMin,
                            sourceDeck: tape.sourceDeck,
                          });
                        }}
                      >
                        Edit
                      </button>
                      <button
                        className="action danger"
                        disabled={busy || tape.jobCount > 0}
                        title={
                          tape.jobCount > 0
                            ? "This tape has capture jobs; retire it instead so the record survives"
                            : "Delete"
                        }
                        onClick={() => {
                          if (confirm(`Delete "${tape.label}"?`))
                            guard(() => api.deleteTape(tape.id));
                        }}
                      >
                        Delete
                      </button>
                    </div>
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      </div>
    </div>
  );
}
