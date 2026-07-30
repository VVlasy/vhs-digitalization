# VHS digitising rig

Unattended batch VHS-to-digital capture. An LG VC9700 VHS/DVD combo deck is driven
over IR by an ESP32 running ESPHome; an AVerMedia EZMaker 7 captures the baseband
signal; a .NET orchestrator sequences the deck, supervises ffmpeg, detects tape
end, verifies the output and files it on TrueNAS. A React UI manages the tape
inventory and shows live capture state.

The novel part is the closed-loop deck control. Everything else is glue over
ffmpeg.

> ### Status
>
> **Deployed** and running on `<capture-host>`, in LXC 101 (`vhs-rig`) at
> `http://<RIG-IP>`.
>
> **The capture path is proven as far as it can be without a deck.** The dongle
> binds to `cx231xx` (not the `em28xx` the plan assumed), and ffmpeg reads video
> and audio from it simultaneously and continuously — the idle preview does
> exactly that. Phase 0's two blocking questions are answered; see
> [`docs/phase-0.md`](docs/phase-0.md).
>
> **What is still open:**
>
> - The phase-0 gate itself — 10 minutes of FFV1 off a real tape with synced audio
>   and zero dropped frames — needs a deck connected. `Capture:Simulate` is already
>   `false`, so this is one queued job away once there is something to play.
> - Whether the DVD section acts as a pass-through TBC (§9 q3).
> - **All of phase 1.** The IR LED, driver transistor and phototransistor are not
>   built, so `Deck:Simulate` is `true` and the deck is not really being driven.
>   `esphome/vhs-deck.yaml` is structurally ready but holds no IR codes: the deck
>   is an LG (NEC protocol), there is no published frame table for the VC9700, and
>   all seven transport codes have to be captured off its own remote with
>   `esphome/ir-learn.yaml`. The config will not compile until they are, which is
>   deliberate. The VFD thresholds are still placeholders too.
> - The archive destination is still the container's own disk. Masters want a NAS
>   dataset before this runs a real collection.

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
Proxmox host that physically has it**. The Kubernetes nodes live on `<other-node>`
and have no access to the hardware, so nothing about this runs on the cluster.

| | |
|---|---|
| Host | `<capture-host>` (<PROXMOX-IP>) |
| Container | LXC 101, `vhs-rig`, privileged, 4 cores / 3 GB / 200 GB on `ssd-data` |
| Address | `http://<RIG-IP>` (DHCP; give it a reservation) |
| Ports | `:80` for browsing, `:8080` for anything proxying in front |
| Devices | `/dev/video0` and `/dev/snd` bind-mounted from the host |
| Service | `vhs-digitalization.service`, runs as `vhs`, starts on boot |

Deployment guide: [`deploy/lxc/README.md`](deploy/lxc/README.md). Upgrades are
`bash install.sh` again — it replaces `/opt/vhs-digitalization` and leaves the
config and database alone.

### Publishing it as vhs.example.com

Not currently done — the rig is reachable on its LAN address only. There are two
routes when you want a hostname:

1. **DNS straight at the container.** Simplest; no TLS unless you add it locally.
2. **Through Rancher's Traefik.** [`k8s/vhs-digitalization/`](k8s/vhs-digitalization/)
   is a chart that does exactly this and nothing else — a selectorless `Service`
   plus a manual `EndpointSlice` pointing at the LXC's IP, with cert-manager TLS
   and basic auth, so the cluster terminates `vhs.example.com` and proxies to the
   capture host. It also serves a "rig is offline" page for when the container is
   down, which is its normal state between batches. The chart is written and
   lints, but has not been applied.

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
