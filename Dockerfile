# Both build stages are pinned to the machine running the build rather than to
# the image being produced. The release workflow builds linux/amd64 and
# linux/arm64, and without this pin the ARM64 leg re-runs the whole Node and
# .NET build under QEMU emulation. Nothing either stage produces is
# architecture-specific: the frontend emits static assets, and the backend
# publishes framework-dependent IL with UseAppHost=false and no
# RuntimeIdentifier, so any native dependency ships as runtimes/<rid>/native/
# and is selected when the application loads. Only the runtime stage below is
# pulled per target architecture. The image contains no database: a deployment
# supplies ConnectionStrings__Default for a PostgreSQL server.

# ========== Stage 1: Build Frontend ==========
FROM --platform=$BUILDPLATFORM node:20-alpine AS frontend-build
ARG NPM_REGISTRY=https://registry.npmjs.org/
ENV npm_config_registry=${NPM_REGISTRY}
# package-lock.json may record tarball hosts from the mirror that generated it.
# Rewrite any recorded registry host to the configured one so image builds do
# not depend on a third-party mirror's availability.
ENV npm_config_replace_registry_host=always
WORKDIR /frontend
COPY frontend/package*json ./
RUN npm ci --registry=${NPM_REGISTRY}
COPY frontend/ ./
RUN npm run build

# ========== Stage 2: Build & Publish Backend ==========
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0 AS backend-build
ARG BUILD_CONFIGURATION=Release
# Build inputs only: the application reads the resulting Host assembly, not
# runtime environment variables. Ordinary local builds remain development.
ARG APP_VERSION=0.0.0-dev
ARG APP_REVISION=
ARG APP_CHANNEL=development
WORKDIR /src

COPY Directory.Build.props Directory.Packages.props Lexarbor.sln ./
COPY src/Lexarbor.Database/Lexarbor.Database.csproj src/Lexarbor.Database/
COPY src/Lexarbor.Domain/Lexarbor.Domain.csproj src/Lexarbor.Domain/
COPY src/Lexarbor.Service/Lexarbor.Service.csproj src/Lexarbor.Service/
COPY src/Lexarbor.Host/Lexarbor.Host.csproj src/Lexarbor.Host/

RUN dotnet restore "src/Lexarbor.Host/Lexarbor.Host.csproj"

COPY src/ src/
COPY --from=frontend-build /frontend/dist ./src/Lexarbor.Host/wwwroot

RUN dotnet publish "src/Lexarbor.Host/Lexarbor.Host.csproj" -c $BUILD_CONFIGURATION -o /app/publish /p:UseAppHost=false -p:Version="$APP_VERSION" -p:BuildRevision="$APP_REVISION" -p:BuildChannel="$APP_CHANNEL" --no-restore

# ========== Stage 3: Runtime ==========
FROM mcr.microsoft.com/dotnet/aspnet:10.0.16 AS final
WORKDIR /app
COPY --from=backend-build /app/publish .

# APP_UID is the unprivileged user the .NET base image already creates. The
# chown matters for a named or anonymous volume, which Docker initialises from
# this directory's ownership; a host bind mount keeps the host's ownership
# instead and is handled by running the container as the owning user, which is
# what scripts/start.sh does. The 0700 mode is part of the same contract: the
# ServiceMantle root-key source refuses a key file under a directory with any
# group or other access bits, so the image itself ships the directory private.
RUN mkdir -p /app/data && chmod 700 /app/data && chown $APP_UID:$APP_UID /app/data
VOLUME ["/app/data"]
EXPOSE 5008

# Nothing here needs root: the application listens on 5008, which is above the
# privileged range, and writes only under /app/data (the persistent
# configuration and, unless one is injected, the Data Protection root key). Running as root meant any
# flaw that reached code execution started as root, one namespace away from the
# host, for no capability the application ever used.
USER $APP_UID

# The probe is this same assembly with an argument rather than a curl call,
# because the runtime image ships no HTTP client and adding one would hand a
# future remote-code-execution the download tool this image currently lacks.
# start-period covers creating and migrating the database on a first start.
HEALTHCHECK --interval=30s --timeout=5s --start-period=30s --retries=3 CMD ["dotnet", "Lexarbor.Host.dll", "--health-check"]

ENTRYPOINT ["dotnet", "Lexarbor.Host.dll"]
