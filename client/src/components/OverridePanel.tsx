import { useState } from "react";
import { api } from "../api";
import { TRANSPORT_COMMANDS, type Profile, type TransportCommand } from "../types";

interface Props {
  profiles: Profile[];
}

/**
 * Raw transport control. Deliberately available whether or not a job is running:
 * this panel is most needed when the state machine is *not* driving the deck.
 */
export default function OverridePanel({ profiles }: Props) {
  const [last, setLast] = useState("");
  const [busy, setBusy] = useState(false);

  async function send(command: TransportCommand) {
    setBusy(true);
    try {
      const result = await api.sendTransport(command);
      // Report what the deck actually did, not what we asked for — the whole
      // premise is that IR is open loop.
      setLast(`Sent ${result.sent} → deck now reads ${result.observed}`);
    } catch (e) {
      setLast(`Failed: ${e instanceof Error ? e.message : String(e)}`);
    } finally {
      setBusy(false);
    }
  }

  async function mains(on: boolean) {
    setBusy(true);
    try {
      await api.mains(on);
      setLast(`Deck mains switched ${on ? "on" : "off"}`);
    } catch (e) {
      setLast(`Failed: ${e instanceof Error ? e.message : String(e)}`);
    } finally {
      setBusy(false);
    }
  }

  return (
    <>
      <div className="panel">
        <h2>Manual transport override</h2>
        <p className="muted" style={{ marginTop: 0 }}>
          Commands are sent over IR and are open loop. The observed deck state after
          each command is reported below — it is the only confirmation there is.
        </p>

        <div className="row">
          {TRANSPORT_COMMANDS.map((command) => (
            <button
              key={command}
              className="action"
              disabled={busy}
              onClick={() => send(command)}
            >
              {command}
            </button>
          ))}
        </div>

        <div className="row" style={{ marginTop: ".75rem" }}>
          <button className="action" disabled={busy} onClick={() => mains(true)}>
            Mains on
          </button>
          <button
            className="action danger"
            disabled={busy}
            onClick={() => {
              if (confirm("Cut deck mains? This is the hard reset and will stop any capture."))
                mains(false);
            }}
          >
            Mains off
          </button>
        </div>

        {last && (
          <div className="stat" style={{ marginTop: ".9rem" }}>
            <div className="label">Result</div>
            <div className="value small">{last}</div>
          </div>
        )}
      </div>

      <div className="panel">
        <h2>Destination profiles</h2>
        <div className="scroll-x">
          <table>
            <thead>
              <tr>
                <th>Name</th>
                <th>Root</th>
                <th>Template</th>
                <th>Master args</th>
                <th>Derivative</th>
              </tr>
            </thead>
            <tbody>
              {profiles.length === 0 && (
                <tr>
                  <td colSpan={5} className="empty">
                    No profiles configured.
                  </td>
                </tr>
              )}
              {profiles.map((p) => (
                <tr key={p.id}>
                  <td>{p.name}</td>
                  <td className="mono muted">{p.rootPath}</td>
                  <td className="mono muted">{p.pathTemplate}</td>
                  <td className="mono muted">{p.masterCodecArgs}</td>
                  <td>
                    {p.makeDerivative ? (
                      <span className="badge ok">on</span>
                    ) : (
                      <span className="badge">off</span>
                    )}
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      </div>
    </>
  );
}
