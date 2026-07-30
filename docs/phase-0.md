# Phase 0 — capture proof

**Nothing in this repository has passed phase 0.** The orchestrator is written and
tested, but it has never seen the real dongle, the real deck or a real tape. Until
the checklist below is complete on the actual hardware, treat every capture path
default in `appsettings.json` as a guess.

The gate, from the build plan: *one ffmpeg command that captures 10 minutes of a
real tape to FFV1/MKV with synced audio and zero dropped frames.*

---

## Q1 — Does the EZMaker bind to `em28xx`? (blocks everything)

On the Proxmox host that has the dongle:

```bash
dmesg | grep -i em28xx
for d in /sys/class/video4linux/video*; do
  echo "/dev/$(basename "$d") -- $(cat "$d/name")"
done
```

- **Nodes appear** → Route A. Continue.
- **Nothing** → Route B (Windows VM + DirectShow). The orchestrator supports this:
  set `Capture:VideoInputFormat` to `dshow` and `Capture:VideoDevice` to the
  DirectShow filter name. The LXC deployment does not apply and the app runs in
  the VM instead.

Confirm which node is the capture node and select S-Video — **not** composite:

```bash
v4l2-ctl -d /dev/video0 --list-inputs
v4l2-ctl -d /dev/video0 --set-input=1
```

Record the S-Video index into `Capture:V4l2InputIndex`.

## Q2 — Is audio muxed, or on a separate ALSA device?

```bash
arecord -l
```

If a separate capture device appears, that is the expected case: set
`Capture:AudioDevice` (e.g. `hw:1,0`). If audio is muxed into the video node,
set `Capture:AudioDevice` to `""` and the orchestrator builds a single-input
command instead.

This is the main integration risk on Route A. **Verify A/V drift over a full
three-hour tape before trusting it** — a few frames of drift at ten minutes
becomes seconds by the end.

## Q3 — Does the DVD section act as a pass-through TBC?

VHS sync is unstable, and a cheap dongle with no time base corrector drops and
duplicates frames. Capture the same five-minute segment twice — once with the DVD
section powered, once idle — and compare.

The orchestrator surfaces this directly: `dup_frames` is parsed from ffmpeg's
progress stream, stored on the job, and shown in the UI. A non-zero duplicate
count is the symptom.

If the DVD section does not help, a used TBC or a standalone DVD recorder in
pass-through is the fix, and the hardware plan changes.

## Q4 — Which source-select command does this deck use?

Not in the standard SIRC table. Uncomment the `remote_receiver` block in
`esphome/vhs-deck.yaml`, point the original remote at the receiver, press the
input/source button, and copy the dumped code into `button.vhs_deck_select_vhs`.

**Until this is real, `SELECT_VHS` is a no-op that still reports success.** The
state machine catches the consequence at `VERIFY_LOCK` — if the deck is still
routing its DVD section there is no signal, and the job fails there rather than
capturing three hours of nothing. That is the intended failure, but it is worth
knowing why it happens.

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
ffmpeg -hide_banner \
  -f v4l2 -input_format yuyv422 -video_size 720x576 -framerate 25 \
    -thread_queue_size 1024 -i /dev/video0 \
  -f alsa -ac 2 -ar 48000 -thread_queue_size 1024 -i hw:1,0 \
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
