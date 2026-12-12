# ---- Stage 1: build the React client ----
FROM node:26-alpine AS client
ARG APP_VERSION=dev
WORKDIR /src
COPY client/package.json client/package-lock.json ./client/
RUN cd client && npm ci
COPY client ./client
# Vite is configured to output into ../server/wwwroot.
RUN cd client && VITE_APP_VERSION="$APP_VERSION" npm run build

# ---- Stage 2: build & publish the .NET API ----
FROM mcr.microsoft.com/dotnet/sdk:11.0 AS server-build
WORKDIR /src
COPY server/Vhs.Api.csproj ./server/
RUN dotnet restore ./server/Vhs.Api.csproj
COPY server ./server
COPY --from=client /src/server/wwwroot ./server/wwwroot
RUN dotnet publish ./server/Vhs.Api.csproj -c Release -o /app/publish /p:UseAppHost=false

# ---- Stage 3: runtime ----
FROM mcr.microsoft.com/dotnet/aspnet:11.0 AS final

# ffmpeg and ffprobe do all the capture, encoding and checksumming; v4l-utils
# provides v4l2-ctl, which selects the S-Video input before each capture. The
# orchestrator shells out to all three, so the image is useless without them.
RUN apt-get update \
    && apt-get install -y --no-install-recommends ffmpeg v4l-utils \
    && rm -rf /var/lib/apt/lists/*

WORKDIR /app
COPY --from=server-build /app/publish .
RUN mkdir -p /app/data

ENV ASPNETCORE_URLS=http://+:8080 \
    DataDir=/app/data

EXPOSE 8080

# NOTE: this container needs the capture hardware. Run it with the device nodes
# passed through and on the host that physically has the dongle:
#   docker run --device /dev/video0 --device /dev/snd \
#     -v /mnt/tank/vhs:/archive -p 8080:8080 ...
ENTRYPOINT ["dotnet", "Vhs.Api.dll"]
