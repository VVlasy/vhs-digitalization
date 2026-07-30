# Deploying to an LXC on the capture host

The orchestrator has to run on the machine that physically has the EZMaker dongle,
so it is deployed as an LXC container on that Proxmox host — not on the Kubernetes
cluster. Rancher still owns the public hostname: `vhs.example.com` terminates on
Traefik in the cluster and proxies to this container. See `k8s/vhs-digitalization`
for that half.

```
  browser ──► Traefik (Rancher, TLS via cert-manager) ──► LXC on the capture host
              vhs.example.com                                :8080, /dev/video0
```

## 1. Create the container (on the Proxmox host)

```bash
pct create 210 local:vztmpl/debian-12-standard_12.7-1_amd64.tar.zst \
  --hostname vhs-rig \
  --cores 4 --memory 4096 --swap 2048 \
  --rootfs local-lvm:32 \
  --net0 name=eth0,bridge=vmbr0,ip=dhcp \
  --features nesting=1 \
  --unprivileged 0 \
  --onboot 1
```

Two choices worth understanding:

- **`--unprivileged 0` (privileged).** Passing a V4L2 device and an ALSA device
  into an unprivileged container needs matching uid/gid maps for the `video` and
  `audio` groups, and it breaks again whenever the device is re-enumerated. A
  privileged container is the pragmatic choice for a single-purpose appliance on
  a private network. If that trade is not acceptable, run it unprivileged and add
  `lxc.idmap` entries for gid 44 (video) and gid 29 (audio).
- **32 GB rootfs.** Masters are staged locally before being moved to the NAS, so
  the container needs room for one whole capture — budget 30–40 GB per hour of
  tape. If you capture 3-hour tapes, either make this much bigger or point
  `Orchestrator:StagingDirectory` at a separate, larger mount.

## 2. Pass the capture hardware through

### Why device nodes and not the USB device

A container shares the host's kernel, so it cannot bind a USB driver of its own.
The host's `cx231xx` driver has already claimed the dongle:

```
Port 1: Dev 4, If 1, Class=Vendor Specific Class, Driver=cx231xx, 480M
```

and what it produces — a V4L2 node and an ALSA card — is the only usable
interface. Handing the container `/dev/bus/usb/001/004` would pass the raw USB
endpoint, which is useful for libusb-style userspace access and useless for V4L2
capture, because the kernel driver holds the device either way.

Passing the raw USB device and letting the guest drive it is a **VM** technique
(`qm set --usb0`). It is not available to containers, and it is not needed: the
host driver is doing the work, and the container just reads the result.

### Pin to the device, not to its number

`/dev/video0` is whatever registered first. Add a second capture device, or
replug this one, and the number can move — silently pointing the rig at the wrong
hardware, or at nothing. Use the serial-numbered symlink instead:

```bash
ls -l /dev/v4l/by-id/
# usb-AVerMedia_TECHNOLOGIES__Inc._AVerMedia_C039_USB_Pure_Capture_<SERIAL>-video-index0 -> ../../video0
```

Proxmox recreates the device inside the container **at the same path**, so this
is also the path `Capture:VideoDevice` must use — not `/dev/video0`.

ALSA card numbers are just as unstable (the onboard HDA can take card 1), so the
audio device is named rather than numbered:

```
"AudioDevice": "hw:CARD=Cx231xxAudio,DEV=0"
```

### The video node — a managed entry

Use Proxmox's own device passthrough, so it appears in the container's
**Resources** tab and survives config edits:

```bash
pct set 101 --dev0 "/dev/v4l/by-id/usb-AVerMedia_..._<SERIAL>-video-index0,gid=44,mode=0660"
```

`gid=44` is the `video` group inside a Debian container, which the service
account belongs to — that is what lets it open the device without running as
root. Proxmox adds the cgroup permission itself, so no `lxc.cgroup2.devices.allow`
line is needed for it.

### The ALSA nodes — still a raw mount

`/dev/snd` is a *directory* of nodes rather than a single device, so it cannot be
a `dev<n>` entry. Its node names (`controlC1`, `pcmC1D0c`) also follow card
enumeration, which is exactly what we are trying not to depend on — so the whole
directory is passed and the device is selected by name inside. Add to
`/etc/pve/lxc/101.conf`:

```
# ALSA is a directory of nodes, not a single device, so it cannot use a managed
# dev<n> entry. Character major 116 is ALSA.
lxc.cgroup2.devices.allow: c 116:* rwm
lxc.mount.entry: /dev/snd dev/snd none bind,optional,create=dir
```

Raw `lxc.*` lines like these are **not shown in the Proxmox web UI** — the
Resources tab only renders keys Proxmox manages. That is why the video node uses
`dev0` and only ALSA is left raw.

Restart the container after either change; device passthrough is applied at start.

### Confirming the hardware

On `<capture-host>` this dongle binds to **`cx231xx`**, not the `em28xx` the build
plan expected, and presents `/dev/video0` plus its own ALSA card. Confirm on the
host:

```bash
lsusb | grep -i avermedia
for d in /sys/class/video4linux/*; do
  echo "/dev/$(basename "$d") -- $(cat "$d/name")"
done
cat /proc/asound/cards
```

The driver creates more than one node (`video0` and `vbi0`). The capture node is
the one whose `v4l2-ctl -d /dev/videoN --list-inputs` lists Composite and S-Video.
If it enumerates differently, change both the mount entry above and
`Capture:VideoDevice`.

> **If no V4L2 node appears at all, stop here.** That is Route A failing, and it
> gates the entire project (build plan §3, §9 q1). See `docs/phase-0.md`.

## 3. Mount the TrueNAS share

Mount NFS on the Proxmox **host** and bind-mount it in, rather than mounting NFS
inside the container — in-container NFS needs extra apparmor features and breaks
on container restart.

On the host, in `/etc/fstab`:

```
truenas.lan:/mnt/tank/vhs  /mnt/vhs-archive  nfs  defaults,_netdev,noatime  0 0
```

Then in `/etc/pve/lxc/210.conf`:

```
mp0: /mnt/vhs-archive,mp=/mnt/archive
```

## 4. Install

```bash
pct start 210
pct enter 210

apt-get update && apt-get install -y curl git
curl -fsSL https://raw.githubusercontent.com/VVlasy/vhs-digitalization/main/deploy/lxc/install.sh -o install.sh
bash install.sh
```

Then edit `/etc/vhs-digitalization/appsettings.Production.json` — at minimum the
Home Assistant URL and token, the confirmed device paths, and the destination
root. Start it:

```bash
systemctl start vhs-digitalization
journalctl -fu vhs-digitalization
```

## 5. Verify before trusting it with a tape

```bash
# The service account can actually reach the hardware
sudo -u vhs v4l2-ctl -d /dev/video0 --list-inputs
sudo -u vhs arecord -l

# The app is up and can see Home Assistant
curl -s localhost:8080/api/health

# The deck answers, and the front-panel sensor reports
curl -s localhost:8080/api/deck
curl -s -X POST localhost:8080/api/deck/Play
```

That last call is the real test of the whole premise: it returns both what was
sent and what the deck was then *observed* to do. If `observed` does not change,
the IR path is not working and no amount of orchestration will help.

## Upgrading

Re-run `install.sh`. It replaces `/opt/vhs-digitalization` but leaves
`/etc/vhs-digitalization` and `/var/lib/vhs-digitalization` (database, staging)
alone.

```bash
systemctl stop vhs-digitalization
bash install.sh
systemctl start vhs-digitalization
```

Stopping the service sends SIGINT with a 120-second grace period, so a capture in
flight gets the chance to finalise its container. Do not upgrade mid-tape anyway.
