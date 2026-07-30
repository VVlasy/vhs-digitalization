{{- define "vhs.name" -}}
{{- default .Chart.Name .Values.nameOverride | trunc 63 | trimSuffix "-" -}}
{{- end -}}

{{- define "vhs.fullname" -}}
{{- if .Values.fullnameOverride -}}
{{- .Values.fullnameOverride | trunc 63 | trimSuffix "-" -}}
{{- else -}}
{{- printf "%s-%s" .Release.Name (include "vhs.name" .) | trunc 63 | trimSuffix "-" -}}
{{- end -}}
{{- end -}}

{{- define "vhs.labels" -}}
app.kubernetes.io/name: {{ include "vhs.name" . }}
app.kubernetes.io/instance: {{ .Release.Name }}
app.kubernetes.io/managed-by: {{ .Release.Service }}
app.kubernetes.io/version: {{ .Chart.AppVersion | default "external" | quote }}
helm.sh/chart: {{ printf "%s-%s" .Chart.Name .Chart.Version }}
{{- end -}}

{{/*
Selector labels for the maintenance-page pods. Deliberately distinct from the
main app's identity: the main Service has no selector at all (it points at the
LXC), and nginx must never be routed to as if it were the rig.
*/}}
{{- define "vhs.maintenanceSelectorLabels" -}}
app.kubernetes.io/name: {{ include "vhs.name" . }}-maintenance
app.kubernetes.io/instance: {{ .Release.Name }}
{{- end -}}

{{/*
Ordered list of Traefik middlewares for the router. Order matters: source-range
filtering and authentication must run before the errors middleware, or an
unauthenticated request to a downed rig would be served the maintenance page
instead of being rejected.
*/}}
{{- define "vhs.middlewares" -}}
{{- $fullName := include "vhs.fullname" . -}}
{{- $ns := .Release.Namespace -}}
{{- $mw := list -}}
{{- if .Values.allowedSourceRanges -}}
{{- $mw = append $mw (printf "%s-%s-ipallow@kubernetescrd" $ns $fullName) -}}
{{- end -}}
{{- if eq .Values.auth.mode "basic" -}}
{{- $mw = append $mw (printf "%s-%s-auth@kubernetescrd" $ns $fullName) -}}
{{- else if eq .Values.auth.mode "forward" -}}
{{- $mw = append $mw (printf "%s-%s-auth@kubernetescrd" $ns $fullName) -}}
{{- end -}}
{{- if .Values.maintenancePage.enabled -}}
{{- $mw = append $mw (printf "%s-%s-maintenance@kubernetescrd" $ns $fullName) -}}
{{- end -}}
{{- join "," $mw -}}
{{- end -}}

{{- define "vhs.maintenanceNginxConf" -}}
server {
  listen 80;
  server_name _;
  root /usr/share/nginx/html;

  add_header X-Maintenance "true" always;
  add_header Cache-Control "no-store" always;
  add_header Retry-After "30" always;

  location / {
    default_type application/json;
    # The SPA's fetch client sends Accept: application/json, so it can tell
    # "rig is offline" apart from a real API error and show that instead of
    # a wall of failed requests.
    if ($http_accept ~* "application/json") {
      return 200 '{"offline":true,"message":"The capture rig is not reachable."}';
    }
    try_files $uri /index.html;
  }
}
{{- end -}}

{{- define "vhs.maintenanceHtml" -}}
<!doctype html>
<html lang="en">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<meta name="robots" content="noindex">
<title>Capture rig offline</title>
<style>
  :root {
    color-scheme: dark light;
    --bg: #0d1117; --fg: #e6edf3; --muted: #8b949e; --track: #2b3440; --accent: #4a9eff;
  }
  @media (prefers-color-scheme: light) {
    :root { --bg: #f6f8fa; --fg: #1f2328; --muted: #636c76; --track: #d0d7de; }
  }
  html, body { height: 100%; margin: 0; }
  body {
    display: flex; align-items: center; justify-content: center;
    background: var(--bg); color: var(--fg); text-align: center; padding: 1.5rem;
    font: 16px/1.6 ui-sans-serif, -apple-system, "Segoe UI", Roboto, Helvetica, Arial, sans-serif;
  }
  .card { max-width: 32rem; }
  h1 { font-size: 1.5rem; margin: 0 0 .5rem; font-weight: 650; }
  p { margin: 0 0 1rem; color: var(--muted); }
  .spinner {
    width: 2rem; height: 2rem; margin: 0 auto 1.5rem;
    border: 3px solid var(--track); border-top-color: var(--accent);
    border-radius: 50%; animation: spin .9s linear infinite;
  }
  @keyframes spin { to { transform: rotate(360deg); } }
</style>
</head>
<body>
  <div class="card">
    <div class="spinner"></div>
    <h1>The capture rig is offline</h1>
    <p>
      The orchestrator runs on the machine with the capture hardware attached,
      which is normally powered off between batches. This page refreshes on its
      own once it comes back.
    </p>
  </div>
  <script>setTimeout(function () { location.reload(); }, 30000);</script>
</body>
</html>
{{- end -}}
