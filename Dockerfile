# NodeGraph Server: the REST API, the web editor and webhooks on port 5180.
# Build:  docker build -t nodegraph-server .      Run: docker compose up -d   (see compose.yaml)

# ---- The web editor (web/ → wwwroot) ------------------------------------------------------------------------------
FROM node:22-alpine AS web
WORKDIR /src/web
COPY web/package.json web/package-lock.json ./
RUN npm ci
COPY web/ ./
RUN npm run build

# ---- The server -----------------------------------------------------------------------------------------------------
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
# Restore first, from the project files only, so code changes don't redo it. global.json is left out: it pins the
# exact SDK used for development, and any .NET 10 SDK builds NodeGraph.
COPY nuget.config Directory.Build.props Directory.Packages.props ./
COPY src/NodeGraph.Abstractions/NodeGraph.Abstractions.csproj src/NodeGraph.Abstractions/
COPY src/NodeGraph.Abstractions.Generators/NodeGraph.Abstractions.Generators.csproj src/NodeGraph.Abstractions.Generators/
COPY src/NodeGraph.Engine/NodeGraph.Engine.csproj src/NodeGraph.Engine/
COPY src/NodeGraph.Nodes.Core/NodeGraph.Nodes.Core.csproj src/NodeGraph.Nodes.Core/
COPY src/NodeGraph.Workflows/NodeGraph.Workflows.csproj src/NodeGraph.Workflows/
COPY src/NodeGraph.Runtime/NodeGraph.Runtime.csproj src/NodeGraph.Runtime/
COPY src/NodeGraph.Server/NodeGraph.Server.csproj src/NodeGraph.Server/
RUN dotnet restore src/NodeGraph.Server
COPY src/ src/
ARG VERSION=0.1.0
RUN dotnet publish src/NodeGraph.Server -c Release --no-restore -p:Version=$VERSION -o /app

# ---- Runtime ------------------------------------------------------------------------------------------------------
# The full SDK, not just the ASP.NET runtime: NodeGraph compiles single-file plugins itself (dotnet build).
FROM mcr.microsoft.com/dotnet/sdk:10.0
WORKDIR /app
COPY --from=build /app ./
COPY --from=web /src/web/dist ./wwwroot
COPY docker-entrypoint.sh /usr/local/bin/docker-entrypoint.sh

# NUGET_PACKAGES: plugin builds' packages, kept with the data so they survive a new container.
# NodeGraph__FilesPath: where file nodes put relative paths (the working folder, /app, isn't writable).
ENV ASPNETCORE_ENVIRONMENT=Production \
    Urls=http://0.0.0.0:5180 \
    ASPNETCORE_HTTP_PORTS= \
    NodeGraph__DataPath=/data \
    NodeGraph__PluginsPath=/plugins \
    NodeGraph__FilesPath=/data/files \
    NUGET_PACKAGES=/data/nuget-packages \
    DOTNET_CLI_HOME=/home/app \
    DOTNET_CLI_TELEMETRY_OPTOUT=1 \
    DOTNET_NOLOGO=1

# xz-utils: tar needs it to unpack .tar.xz downloads (#:tool lines, e.g. the yt-dlp plugin's ffmpeg).
# Runs as the image's unprivileged 'app' user; the volumes start out owned by it.
RUN apt-get update && apt-get install -y --no-install-recommends xz-utils && rm -rf /var/lib/apt/lists/* \
    && chmod +x /usr/local/bin/docker-entrypoint.sh \
    && mkdir -p /data /plugins /home/app \
    && chown -R app:app /data /plugins /home/app
USER app

EXPOSE 5180
VOLUME ["/data", "/plugins"]
HEALTHCHECK --interval=30s --timeout=5s --start-period=60s --retries=3 \
    CMD curl -fsS http://localhost:5180/api/health || exit 1
ENTRYPOINT ["docker-entrypoint.sh"]
CMD ["dotnet", "NodeGraph.Server.dll"]
