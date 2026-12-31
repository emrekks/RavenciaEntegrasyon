# syntax=docker/dockerfile:1.7
FROM mcr.microsoft.com/dotnet/sdk:10.0.405@sha256:75e4e163eab3277548a21815b44d3ac4aef3ecfd86150ab7543ba9074555dc2e AS build
WORKDIR /src
COPY global.json Directory.Build.props Directory.Packages.props MarketplaceHub.sln ./
COPY src/MarketplaceHub.Api/MarketplaceHub.Api.csproj src/MarketplaceHub.Api/
COPY src/MarketplaceHub.Api/packages.lock.json src/MarketplaceHub.Api/
COPY src/MarketplaceHub.Application/MarketplaceHub.Application.csproj src/MarketplaceHub.Application/
COPY src/MarketplaceHub.Application/packages.lock.json src/MarketplaceHub.Application/
COPY src/MarketplaceHub.Domain/MarketplaceHub.Domain.csproj src/MarketplaceHub.Domain/
COPY src/MarketplaceHub.Domain/packages.lock.json src/MarketplaceHub.Domain/
COPY src/MarketplaceHub.Infrastructure/MarketplaceHub.Infrastructure.csproj src/MarketplaceHub.Infrastructure/
COPY src/MarketplaceHub.Infrastructure/packages.lock.json src/MarketplaceHub.Infrastructure/
COPY src/MarketplaceHub.Worker/MarketplaceHub.Worker.csproj src/MarketplaceHub.Worker/
COPY src/MarketplaceHub.Worker/packages.lock.json src/MarketplaceHub.Worker/
COPY tests/MarketplaceHub.Application.Tests/MarketplaceHub.Application.Tests.csproj tests/MarketplaceHub.Application.Tests/
COPY tests/MarketplaceHub.Application.Tests/packages.lock.json tests/MarketplaceHub.Application.Tests/
RUN dotnet restore MarketplaceHub.sln --locked-mode
COPY src/MarketplaceHub.Api/ src/MarketplaceHub.Api/
COPY src/MarketplaceHub.Application/ src/MarketplaceHub.Application/
COPY src/MarketplaceHub.Domain/ src/MarketplaceHub.Domain/
COPY src/MarketplaceHub.Infrastructure/ src/MarketplaceHub.Infrastructure/
COPY src/MarketplaceHub.Worker/ src/MarketplaceHub.Worker/
COPY skills/ skills/
COPY deploy/scripts/alert-email/ deploy/scripts/alert-email/
COPY deploy/backup/tenant-tables.txt deploy/backup/
# The analyzers do not change the output; Validate's backend-analyze job runs them over the same source before a deploy.
# DOTNET_TieredPGO=0: the compiler's own profiling costs more than it gives in one build; the output is the same.
RUN export DOTNET_TieredPGO=0; dotnet publish src/MarketplaceHub.Api/MarketplaceHub.Api.csproj -c Release --no-restore -p:RunAnalyzers=false -o /out/api \
 && dotnet publish src/MarketplaceHub.Worker/MarketplaceHub.Worker.csproj -c Release --no-restore -p:RunAnalyzers=false -o /out/worker

FROM build AS validation
COPY tests/ tests/
ENTRYPOINT ["dotnet", "test", "MarketplaceHub.sln", "--no-restore", "--configuration", "Release"]

FROM mcr.microsoft.com/dotnet/aspnet:10.0.16@sha256:482bca7e7729e4a3231f67968b91a9ae167943e8d9f1c9b3e8f4ec0216c3afeb
WORKDIR /app
# age (BSD-3-Clause, the distribution's signed package): the worker encrypts the off-site backup copy to the owner's
# age public key with it (Sistem Ayarları › Google Drive Yedeği, AgeCommandEncryptor).
# A transient mirror fault (a "Hash Sum mismatch" while the Ubuntu mirror syncs) must not fail the build: apt retries
# each download itself (Acquire::Retries) and the whole update + install is retried up to three times with the lists
# cleared first. The package and the final image content are the same as before.
RUN set -eu; \
    attempt=1; \
    until rm -rf /var/lib/apt/lists/* \
        && apt-get -o Acquire::Retries=5 update \
        && apt-get -o Acquire::Retries=5 install -y --no-install-recommends age; do \
      if [ "$attempt" -ge 3 ]; then echo "apt failed after $attempt attempts" >&2; exit 1; fi; \
      echo "apt attempt $attempt failed, retrying" >&2; \
      attempt=$((attempt + 1)); \
      sleep $((attempt * 15)); \
    done; \
    rm -rf /var/lib/apt/lists/*; \
    age --version
# backups stays root's: a new backup volume takes this folder's owner, and the backup container writes it as root without
# CAP_DAC_OVERRIDE.
RUN mkdir -p /var/lib/marketplacehub/files /var/lib/marketplacehub/dp-keys /var/lib/marketplacehub/backups \
 && chown -R ${APP_UID}:${APP_UID} /var/lib/marketplacehub \
 && chown root:root /var/lib/marketplacehub/backups
COPY --from=build --chown=${APP_UID}:${APP_UID} /out/api ./api
COPY --from=build --chown=${APP_UID}:${APP_UID} /out/worker ./worker
# API and worker both use /app as the content root in the production compose.
# Keep the shared marketplace persistence settings at that common root.
COPY --from=build --chown=${APP_UID}:${APP_UID} /out/api/appsettings*.json ./
USER ${APP_UID}
# Debugger and profiler attach stay disabled; the diagnostics IPC socket stays on so
# `dotnet-counters`/`dotnet-trace` can read the MarketplaceHub meters (docs/CI-CD-DEPLOY.md).
# The port is the base image's own ASPNETCORE_HTTP_PORTS: ASPNETCORE_URLS next to it made every API start log an
# "Overriding HTTP_PORTS" warning (46 on live in a day, 13 Nov 2026). Same binding: every address, port 8080.
ENV ASPNETCORE_HTTP_PORTS=8080 DOTNET_EnableDiagnostics_Debugger=0 DOTNET_EnableDiagnostics_Profiler=0
EXPOSE 8080
ENTRYPOINT ["dotnet"]
CMD ["api/MarketplaceHub.Api.dll"]
