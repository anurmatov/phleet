# Fleet.PushRelay — stateless APNs push relay for self-hosted App Store installs (#872).
#
# Build config only: listener address (ASPNETCORE_URLS) and APNs credentials come from the
# runtime environment; TLS is terminated in front of this process. No database or volume.

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY Directory.Build.props Directory.Packages.props ./
COPY src/Fleet.PushRelay/Fleet.PushRelay.csproj src/Fleet.PushRelay/
COPY src/Fleet.Shared/Fleet.Shared.csproj src/Fleet.Shared/
RUN dotnet restore src/Fleet.PushRelay/Fleet.PushRelay.csproj

COPY src/Fleet.Shared/ src/Fleet.Shared/
COPY src/Fleet.PushRelay/ src/Fleet.PushRelay/
RUN dotnet publish src/Fleet.PushRelay/Fleet.PushRelay.csproj -c Release -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app

RUN apt-get update \
    && apt-get install -y --no-install-recommends curl \
    && rm -rf /var/lib/apt/lists/*

COPY --from=build /app .
COPY THIRD-PARTY-NOTICES.md /usr/share/doc/phleet/THIRD-PARTY-NOTICES.md

HEALTHCHECK --interval=10s --timeout=5s --retries=3 --start-period=10s \
    CMD curl -fsS http://127.0.0.1:8080/health || exit 1

ENTRYPOINT ["dotnet", "Fleet.PushRelay.dll"]
