# Phase 0 — capture proof

The gate, from the build plan: *one ffmpeg command that captures 10 minutes of a
real tape to FFV1/MKV with synced audio and zero dropped frames.*

**Q1 and Q2 are answered** — see below; the defaults in `appsettings.json` now
match the real device rather than guessing at it. **Q3, Q4 and Q5 are still open,
and the gate itself has not been run**, because it needs a deck and a tape.

---

## Q1 — Does the dongle bind to a V4L2 driver? ✅ Yes, but not `em28xx`

Verified on `<capture-host>`, 2026-07-30, inside LXC 101:

```
Bus 001 Device 004: ID 07ca:c039 AVerMedia Technologies, Inc. DVD EZMaker 7

Driver name   : cx231xx          <-- NOT em28xx, as the build plan assumed
Card type     : Conexant VIDEO GRABBER
/dev/video0   : cx231xx #0 video
/dev/vbi0     : cx231xx #0 vbi
```

**Route A works.** The build plan expected `em28xx`; this revision of the EZMaker 7
carries a Conexant cx231xx instead. Nothing about the approach changes — it is a
standard V4L2 device — but `dmesg | grep em28xx` returns nothing, which would look
like Route A failing if you did not know to grep for `cx231xx`.

Inputs, confirming the S-Video index:

```
Input 0 : Composite1
Input 1 : S-Video          <-- Capture:V4l2InputIndex = 1
Video Standard = PAL-B/B1/G/H/I/D/D1/K
Formats: [0] 'YUYV' (YUYV 4:2:2)   <-- the only format offered
```

So `720x576`, `25` fps, `yuyv422`, input `1`. As with any V4L2 device, the hardware
MPEG-2 encoder is not exposed — raw capture and host-side encoding, which is what
we want anyway.

## Q2 — Is audio muxed, or on a separate ALSA device? ✅ Separate

```
card 1: Cx231xxAudio [Cx231xx Audio], device 0: Cx231xx Audio [Conexant cx231xx Capture]
```

Audio is on its own ALSA card, as expected: `Capture:AudioDevice = "hw:1,0"`. The
orchestrator therefore builds a two-input ffmpeg command with an explicit
`-thread_queue_size` on each.

This remains the main integration risk on Route A. **Verify A/V drift over a full
three-hour tape before trusting it** — a few frames of drift at ten minutes
becomes seconds by the end. Nothing verified so far exercises this.

## Q3 — Does the DVD section act as a pass-through TBC?

VHS sync is unstable, and a cheap dongle with no time base corrector drops and
duplicates frames. Capture the same five-minute segment twice — once with the DVD
section powered, once idle — and compare.

The orchestrator surfaces this directly: `dup_frames` is parsed from ffmpeg's
progress stream, stored on the job, and shown in the UI. A non-zero duplicate
count is the symptom.

If the DVD section does not help, a used TBC or a standalone DVD recorder in
pass-through is the fix, and the hardware plan changes.

## Q4 — Which IR codes does this deck use?

Originally scoped as "which source-select command?", on the assumption the rest
came from the standard Sony SIRC table. The deck is an **LG VC9700**, so none of
it did. LG's consumer IR is NEC — 38 kHz, 8-bit address plus 8-bit command, each
byte followed by its complement — and there is no published frame table for this
model. The universal-remote "LG VCR codes" lists are device-code indices for
other people's remotes, not frames, so they are no help either.

**So all seven codes are captured, not looked up.** Flash `esphome/ir-learn.yaml`
onto the bench board, run `esphome logs ir-learn.yaml`, and press each key on the
LG remote: STOP, PAUSE, PLAY, REW, FF, REC, and the VCR/DVD selector. Each press
prints its address and command; those go into the `cmd_*` substitutions at the top
of `esphome/vhs-deck.yaml`.

Two things fall out of the switch that are worth knowing:

- **Frames are sent once, not three times.** SIRC specifies three frames per
  press; NEC does not, and an NEC receiver reads a second full frame as a second
  press — which would toggle PAUSE straight back off and walk FF through its
  speeds. Dropped commands are covered by `SendVerifiedAsync`, which re-sends
  after failing to observe the expected front-panel change.
- **A missing code can no longer pass silently.** The placeholders are not valid
  hex, so `esphome config` refuses to build until they are replaced. The previous
  arrangement — a source-select button that logged a warning and reported success
  — was indistinguishable from a working command as far as the orchestrator was
  concerned, and only surfaced later as an unexplained failure at `VERIFY_LOCK`.

One open question remains, and it needs the remote in hand: whether this unit's
remote has a **VCR/DVD selector key** or **section-specific transport keys**. If
the latter, there is no section to select — capture the VCR-section keys, delete
the `Select VHS` button, and set `Deck:SelectSourceBeforeEveryCommand=false`.
`SELECT_VHS` still has no direct front-panel indication either way, so it stays
confirmed transitively at `VERIFY_LOCK`: if the deck is routing its DVD section
there is no signal, and the job fails there rather than capturing three hours of
nothing.

## Q5 — Is the VFD PLAY segment readable with a phototransistor?

Watch the raw `vfd_play_level` sensor in Home Assistant with the deck stopped and
then playing. Set the `analog_threshold` bounds in `esphome/vhs-deck.yaml`
between the two readings.

If the segment is not readable through the front panel window, the fallbacks are a
small camera on the existing Frigate/HA stack, or tapping the VFD drive line
directly. Either way **only the `binary_sensor` in the ESPHome config changes** —
the orchestrator sees a Home Assistant entity and does not care what produces it.

If layer 1 is unavailable, the orchestrator still runs, on layers 2 and 3 alone,
and every such job is flagged with a warning saying exactly that.

---

## The gate itself

With Q1 and Q2 answered, run a real capture. The application will build the
command for you — set the config and start a job — but to test the ffmpeg path in
isolation first:

```bash
v4l2-ctl -d /dev/video0 --set-input=1   # S-Video, not composite

ffmpeg -hide_banner \
  -f v4l2 -input_format yuyv422 -video_size 720x576 -framerate 25 \
    -thread_queue_size 64 -i /dev/video0 \
  -f alsa -ac 2 -ar 48000 -thread_queue_size 512 -i hw:1,0 \
  -c:v ffv1 -level 3 -g 1 -slices 24 -slicecrc 1 -field_order bb \
  -c:a flac \
  -t 600 \
  /tmp/phase0.mkv
```

Then check what you got:

```bash
ffprobe -v error -show_entries stream=codec_name,width,height,field_order \
        -show_entries format=duration,size -of json /tmp/phase0.mkv
```

Pass criteria:

- `field_order` is **not** `progressive` — if it is, the interlacing is gone and
  the master is not a preservation master.
- ffmpeg reported **zero** dropped frames.
- Duplicate frames at or near zero (see Q3).
- Audio and video still in sync at the ten-minute mark.

Only once that passes is it worth pointing the orchestrator at a real tape.
