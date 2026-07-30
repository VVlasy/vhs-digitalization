#!/usr/bin/env bash
# Installs the VHS orchestrator into a Debian/Ubuntu LXC on the Proxmox host that
# physically has the EZMaker dongle. Run inside the container as root.
#
#   ./install.sh                     # install or upgrade from a published build
#   VHS_REF=main ./install.sh        # build from a git ref instead
#
# See deploy/lxc/README.md for the Proxmox-side container creation and device
# passthrough, which must be done first.

set -euo pipefail

APP_USER=vhs
APP_DIR=/opt/vhs-digitalization
DATA_DIR=/var/lib/vhs-digitalization
CONF_DIR=/etc/vhs-digitalization
REPO=https://github.com/VVlasy/vhs-digitalization.git
REF=${VHS_REF:-main}

log() { printf '\n\033[1;34m==>\033[0m %s\n' "$*"; }

[[ $EUID -eq 0 ]] || { echo "Run as root." >&2; exit 1; }

log "Installing packages"
export DEBIAN_FRONTEND=noninteractive
apt-get update -qq
# ffmpeg/ffprobe do the capture and encoding; v4l2-ctl selects the S-Video input.
apt-get install -y --no-install-recommends \
    ca-certificates curl git ffmpeg v4l-utils alsa-utils

log "Installing the .NET 8 SDK"
DOTNET_ROOT=/usr/share/dotnet
DOTNET="$DOTNET_ROOT/dotnet"
if [[ ! -x "$DOTNET" ]]; then
    curl -fsSL https://dot.net/v1/dotnet-install.sh -o /tmp/dotnet-install.sh
    bash /tmp/dotnet-install.sh --channel 8.0 --install-dir "$DOTNET_ROOT"
fi
# Both locations: /usr/local/bin for interactive shells, /usr/bin because
# `pct exec` runs with a minimal PATH that does not include /usr/local/bin.
ln -sf "$DOTNET" /usr/local/bin/dotnet
ln -sf "$DOTNET" /usr/bin/dotnet
# Everything below invokes "$DOTNET" directly rather than relying on PATH.
export DOTNET_ROOT
export DOTNET_CLI_TELEMETRY_OPTOUT=1
export DOTNET_NOLOGO=1

log "Creating the service account"
id -u "$APP_USER" >/dev/null 2>&1 || useradd --system --create-home --shell /usr/sbin/nologin "$APP_USER"
# video and audio group membership is what lets the service open /dev/video0 and
# the ALSA device without running as root.
usermod -aG video,audio "$APP_USER"

log "Fetching source ($REF)"
BUILD_DIR=$(mktemp -d)
trap 'rm -rf "$BUILD_DIR"' EXIT
git clone --depth 1 --branch "$REF" "$REPO" "$BUILD_DIR"

log "Building the client"
if ! command -v npm >/dev/null; then
    curl -fsSL https://deb.nodesource.com/setup_20.x | bash -
    apt-get install -y nodejs
fi
(cd "$BUILD_DIR/client" && npm ci && npm run build)

log "Publishing the server"
# Replace the tree wholesale so a removed file from a previous version cannot
# linger. Config and data live elsewhere and are untouched.
mkdir -p "$APP_DIR"
rm -rf "${APP_DIR:?}"/*
"$DOTNET" publish "$BUILD_DIR/server/Vhs.Api.csproj" -c Release -o "$APP_DIR" /p:UseAppHost=false

log "Preparing directories"
mkdir -p "$DATA_DIR" "$CONF_DIR"
chown -R "$APP_USER:$APP_USER" "$APP_DIR" "$DATA_DIR"
# root:vhs 750 — the service account must be able to traverse the directory to
# read the config inside it. Owning the file but not the directory is not enough.
chown root:"$APP_USER" "$CONF_DIR"
chmod 750 "$CONF_DIR"

if [[ ! -f "$CONF_DIR/appsettings.Production.json" ]]; then
    cp "$BUILD_DIR/deploy/lxc/appsettings.Production.json.example" \
       "$CONF_DIR/appsettings.Production.json"
    chown root:"$APP_USER" "$CONF_DIR/appsettings.Production.json"
    # Contains the Home Assistant long-lived token.
    chmod 640 "$CONF_DIR/appsettings.Production.json"
    echo "Wrote a starter config to $CONF_DIR/appsettings.Production.json — edit it before starting."
fi

log "Installing the systemd unit"
cp "$BUILD_DIR/deploy/lxc/vhs-digitalization.service" /etc/systemd/system/
systemctl daemon-reload
systemctl enable vhs-digitalization

log "Done"
cat <<EOF

Next:
  1. Edit $CONF_DIR/appsettings.Production.json
       - Deck:Token          long-lived Home Assistant token
       - Deck:BaseUrl        Home Assistant URL
       - Capture:VideoDevice confirm with: v4l2-ctl --list-devices
       - Capture:AudioDevice confirm with: arecord -l
       - DefaultDestinationRoot  the mounted TrueNAS share
  2. Verify the hardware is visible in the container:
       ls -l /dev/video* /dev/snd
       sudo -u $APP_USER v4l2-ctl -d /dev/video0 --list-inputs
  3. systemctl start vhs-digitalization && journalctl -fu vhs-digitalization

The service listens on :80 and :8080.
Browse it at http://<container-ip>/ .
EOF
