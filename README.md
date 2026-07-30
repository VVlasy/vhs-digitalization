# VHS digitising rig

Unattended batch VHS-to-digital capture. A Sony VHS/DVD combo deck is driven over
IR by an ESP32 running ESPHome; an AVerMedia EZMaker 7 captures the baseband
signal; a .NET orchestrator sequences the deck, supervises ffmpeg, detects tape
end, verifies the output and files it on TrueNAS. A React UI manages the tape
inventory and shows live capture state.

The novel part is the closed-loop deck control. Everything else is glue over
ffmpeg.

> ### Status: phases 2–4 are built. Phases 0 and 1 are not done.
>
> The orchestrator, persistence, queue, API and web UI exist and are tested. They
> have **never run against the real hardware** — the capture path, the IR codes and
> the front-panel sensor thresholds are all still unverified defaults.
>
> Read [`docs/phase-0.md`](docs/phase-0.md) before pointing this at a tape. The
> whole application runs fully simulated in the meantime (`Deck:Simulate` and
> `Capture:Simulate`), which is how it was developed and how the state machine was
> exercised end to end.

## Layout

| Path | What it is |
|---|---|
| `server/` | ASP.NET Core orchestrator, API and SignalR hub |
| `client/` | React + TypeScript SPA, built into `server/wwwroot` |
| `server.Tests/` | xUnit tests for the arbiter, path safety, ffmpeg args and log parsing |
| `esphome/` | ESPHome config for the IR transmitter, VFD sensor and mains relay |
| `deploy/lxc/` | Proxmox LXC deployment on the capture host |
| `k8s/vhs-digitalization/` | Helm chart publishing `vhs.example.com` through Rancher |
| `docs/phase-0.md` | The hardware checklist that gates everything |

## How it is deployed

The orchestrator needs the USB capture dongle, so it runs in an **LXC on the
Proxmox host that physically has it** — not on the Kubernetes cluster. Rancher
still owns the public hostname:

```
browser ──► Traefik (Rancher, TLS via cert-manager) ──► LXC on the capture host
            vhs.example.com                               :8080, /dev/video0, /dev/snd
```

The Helm chart contains no application: a selectorless `Service` plus a manual
`EndpointSlice` points the cluster at the LXC's IP. When the rig is powered off —
its normal state between batches — Traefik serves a small "rig is offline" page
instead of a connection error.

- Application deployment: [`deploy/lxc/README.md`](deploy/lxc/README.md)
- Ingress deployment: [`k8s/vhs-digitalization/`](k8s/vhs-digitalization/)

## Running it locally

Nothing is required beyond the .NET SDK and Node — development mode simulates the
deck and the capture device, including a tape that runs out so the tape-end logic
actually fires.

```bash
cd server && dotnet run
```

```bash
cd client && npm install && npm run dev
```

The SPA proxies `/api`, `/hub` and `/preview` to the server on :5080. A simulated
job takes about 45 seconds end to end: power on → select VHS → rewind → play →
verify lock → capture → stop → rewind → checksum → derivative → file → re-verify.

## The parts worth reviewing

**`server/Orchestration/TapeEndArbiter.cs`** — the three-layer tape-end rule.
Layer 1 (deck transport state) ends a capture cleanly. Layer 2 (stream detectors)
requires video *and* audio to agree, then waits out a grace period and flags the
job. Layer 3 is an unconditional wall-clock backstop. An unreadable sensor is
never treated as a stopped deck. This is where a bug truncates an irreplaceable
tape, so it is pure logic and heavily tested.

**`server/Orchestration/CaptureStateMachine.cs`** — the sequence, with the rule
that shapes it: IR is open loop, so every command is sent and then *confirmed by
observation*, retried on failure, and escalated to a mains power cycle when the
retries run out. The one command that cannot be observed directly — VHS source
select — is confirmed transitively by `VERIFY_LOCK` failing without it, which is
documented in place.

**`server/Capture/FfmpegArgs.cs`** — the capture graph. One ffmpeg process, three
outputs: the FFV1 master (untouched, interlaced, no filters), a downscaled tee for
the detectors, and an HLS tee for the browser preview. The detectors never touch
the archival stream.

**`server/Orchestration/PostProcessor.cs`** — framemd5, derivative, move,
re-verify. Captures are staged locally and only moved once checksummed; a file
that fails re-verification at the destination is renamed rather than deleted or
left looking legitimate.

## Non-negotiables, and where they live

| Rule | Enforced in |
|---|---|
| Masters are FFV1/MKV, interlaced, never deinterlaced at capture | `FfmpegArgs.BuildCapture`, asserted in `FfmpegArgsTests` |
| Every capture is checksummed before the master is filed | `PostProcessor.RunAsync` |
| Every IR command is verified by observation | `CaptureStateMachine.SendVerifiedAsync` |
| Every state transition has a timeout | `OrchestratorOptions` — there is no unbounded wait |
| No job silently overwrites a file | `OutputPathResolver.Resolve`, `PostProcessor.MoveNoOverwrite` |
| The queue halts on repeated failure | `CaptureQueueService.RunJobWithEscalationAsync` |

## Tests

```bash
dotnet test server.Tests/Vhs.Api.Tests.csproj
```

```bash
cd client && npm test
```

Coverage is collected but no percentage threshold is enforced. Large parts of this
project are process supervision and hardware I/O whose only honest test is real
hardware; a coverage gate would reward mocking away exactly the parts that matter.
The rules that *can* be tested in isolation are, and thoroughly.
