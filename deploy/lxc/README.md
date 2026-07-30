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

Add to `/etc/pve/lxc/210.conf` on the Proxmox host:

```
# Character major 81 is video4linux, 116 is ALSA.
lxc.cgroup2.devices.allow: c 81:* rwm
lxc.cgroup2.devices.allow: c 116:* rwm
lxc.mount.entry: /dev/video0 dev/video0 none bind,optional,create=file
lxc.mount.entry: /dev/snd dev/snd none bind,optional,create=dir
```

On `<capture-host>` this dongle binds to **`cx231xx`**, not the `em28xx` the build
plan expected, and presents `/dev/video0` plus ALSA card 1. Confirm on the host:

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
