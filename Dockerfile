FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
# Build settings and package versions shared by every project; restore needs both.
COPY Directory.Build.props Directory.Packages.props ./
COPY src/Fleet.Agent/Fleet.Agent.csproj src/Fleet.Agent/
COPY src/Fleet.Contracts/Fleet.Contracts.csproj src/Fleet.Contracts/
COPY src/Fleet.Conversations.Contracts/Fleet.Conversations.Contracts.csproj src/Fleet.Conversations.Contracts/
COPY src/Fleet.Journal.Client/Fleet.Journal.Client.csproj src/Fleet.Journal.Client/
COPY src/Fleet.Protocol/Fleet.Protocol.csproj src/Fleet.Protocol/
COPY src/Fleet.Shared/Fleet.Shared.csproj src/Fleet.Shared/
COPY src/Fleet.Shared.Messaging/Fleet.Shared.Messaging.csproj src/Fleet.Shared.Messaging/
COPY src/Fleet.Shared.Telegram/Fleet.Shared.Telegram.csproj src/Fleet.Shared.Telegram/
RUN dotnet restore src/Fleet.Agent/Fleet.Agent.csproj
COPY src/ src/
RUN dotnet publish src/Fleet.Agent/Fleet.Agent.csproj -c Release -o /app

FROM mcr.microsoft.com/dotnet/sdk:10.0
WORKDIR /app
# #817: this image routes named credential profile tokens; the orchestrator refuses to run a profiled
# agent on an image without this label.
LABEL io.phleet.credential-profiles="1"

ARG CODEX_CLI_VERSION=0.177.4
ARG MC_VERSION=RELEASE.2025-08-13T08-35-41Z
ARG GH_VERSION=2.108.0

# ffmpeg/ffprobe let agents look inside video attachments (#361). DejaVu and fontconfig let
# diagrams agents render show their text, Latin and Cyrillic (#371); ffmpeg pulls both in today,
# and naming them keeps them if ffmpeg changes. --no-install-recommends is scoped to this line
# so ffmpeg's X11/GUI recommends stay out without changing what the other packages pull in.
# NSS and its NSPR dependency let headless Chromium start for video rendering. Poppler's
# pdftotext, pdfinfo and pdftoppm let agents read PDF attachments offline (#841), with no
# Python wheel fetched at run time.
RUN apt-get update && apt-get install -y curl git jq rsync cron openssh-client python3 && \
    apt-get install -y --no-install-recommends ffmpeg fonts-dejavu-core fontconfig libnss3 poppler-utils && \
    rm -rf /var/lib/apt/lists/*
RUN libraries="$(ldconfig -p)" && \
    for lib in libnss3.so libnspr4.so libnssutil3.so; do \
      printf '%s\n' "$libraries" | awk -v soname="$lib" '$1 == soname { found = 1 } END { exit !found }' || \
        { echo "ERROR: missing $lib in the agent image" >&2; exit 1; }; \
    done
RUN ffmpeg -version >/dev/null && ffprobe -version >/dev/null || \
    (echo "ERROR: ffmpeg/ffprobe not runnable in the agent image" && exit 1)
RUN for tool in pdftotext pdfinfo pdftoppm; do \
      "$tool" -v >/dev/null 2>&1 || { echo "ERROR: $tool not runnable in the agent image" >&2; exit 1; }; \
    done
# The FFmpeg and Poppler packages this build installed, with their source package and version,
# for THIRD-PARTY-NOTICES.md (#800): recorded here, since the distribution's patch versions move.
RUN mkdir -p /usr/share/doc/phleet && \
    dpkg-query -W -f='${db:Status-Abbrev} ${binary:Package} ${Version} ${source:Package} ${source:Version}\n' | \
      awk '$1 == "ii" && $4 == "ffmpeg" { print $2, $3, $4, $5 }' > /usr/share/doc/phleet/ffmpeg-packages.txt && \
    grep -q '^ffmpeg ' /usr/share/doc/phleet/ffmpeg-packages.txt && \
    dpkg-query -W -f='${db:Status-Abbrev} ${binary:Package} ${Version} ${source:Package} ${source:Version}\n' | \
      awk '$1 == "ii" && $4 == "poppler" { print $2, $3, $4, $5 }' > /usr/share/doc/phleet/poppler-packages.txt && \
    grep -q '^poppler-utils ' /usr/share/doc/phleet/poppler-packages.txt
RUN fc-list | grep -qi dejavu || (echo "ERROR: no DejaVu font in the agent image" && exit 1)
RUN curl -fsSL https://deb.nodesource.com/setup_22.x | bash - && \
    apt-get install -y nodejs && \
    npm install -g @openai/codex@${CODEX_CLI_VERSION}
RUN ACTUAL_CODEX_VERSION="$(codex --version | awk '{print $2}')" && \
    echo "Installed codex ${ACTUAL_CODEX_VERSION}" && \
    [ "$ACTUAL_CODEX_VERSION" = "$CODEX_CLI_VERSION" ] || \
    (echo "ERROR: expected codex ${CODEX_CLI_VERSION}, got ${ACTUAL_CODEX_VERSION}" && exit 1)
RUN codex app-server --help > /dev/null 2>&1 || \
    (echo "ERROR: installed codex version does not support app-server" && exit 1)
# GitHub CLI from its pinned release (#800): GitHub's apt repository keeps only the newest version, so
# an apt pin would stop building at the next release. The sha256 values live here, never fetched
# from the same release at build time; a new GH_VERSION needs both values replaced with it.
RUN ARCH="$(dpkg --print-architecture)" && \
    case "$ARCH" in \
      amd64) GH_SHA256=09e70fd99387e52be0194131aafbac111d3404970ccc0a936f77654bba5f691e ;; \
      arm64) GH_SHA256=46bb1b078dc84ce817b6a14dc1eeb3e1d7c7e6c16f61a84b73ed8a2f4466df02 ;; \
      *) echo "ERROR: no pinned gh sha256 for architecture ${ARCH}" && exit 1 ;; \
    esac && \
    curl -fsSL "https://github.com/cli/cli/releases/download/v${GH_VERSION}/gh_${GH_VERSION}_linux_${ARCH}.tar.gz" \
      -o /tmp/gh.tar.gz && \
    echo "${GH_SHA256}  /tmp/gh.tar.gz" | sha256sum -c - && \
    tar xzf /tmp/gh.tar.gz -C /tmp "gh_${GH_VERSION}_linux_${ARCH}/bin/gh" && \
    install -m 0755 "/tmp/gh_${GH_VERSION}_linux_${ARCH}/bin/gh" /usr/local/bin/gh && \
    rm -rf /tmp/gh.tar.gz "/tmp/gh_${GH_VERSION}_linux_${ARCH}"
RUN gh --version | grep -q "^gh version ${GH_VERSION} " || \
    (echo "ERROR: expected gh ${GH_VERSION}" && gh --version && exit 1)

# Docker CLI (client only — daemon runs on the host)
RUN curl -fsSL https://download.docker.com/linux/static/stable/$(uname -m)/docker-27.5.1.tgz \
    | tar xz --strip-components=1 -C /usr/local/bin docker/docker

# MinIO client for file sharing via fleet-minio
# dl.min.io returns 410 (#330) and quay.io/minio refuses anonymous pulls (401, #363), so the
# binary comes from the pinned GitHub release. The sha256 values live here, never fetched from
# the same release at build time; a new MC_VERSION needs both values replaced with it.
RUN ARCH="$(dpkg --print-architecture)" && \
    case "$ARCH" in \
      amd64) MC_SHA256=01f866e9c5f9b87c2b09116fa5d7c06695b106242d829a8bb32990c00312e891 ;; \
      arm64) MC_SHA256=14c8c9616cfce4636add161304353244e8de383b2e2752c0e9dad01d4c27c12c ;; \
      *) echo "ERROR: no pinned mc sha256 for architecture ${ARCH}" && exit 1 ;; \
    esac && \
    curl -fsSL "https://github.com/minio/mc/releases/download/${MC_VERSION}/mc.linux-${ARCH}.${MC_VERSION}" \
      -o /usr/local/bin/mc && \
    echo "${MC_SHA256}  /usr/local/bin/mc" | sha256sum -c - && \
    chmod +x /usr/local/bin/mc
RUN mc --version | grep -q "version ${MC_VERSION} " || \
    (echo "ERROR: expected mc ${MC_VERSION}" && mc --version && exit 1)

ARG GIT_COMMIT=unknown
ENV FLEET_BUILD_COMMIT=$GIT_COMMIT

COPY --from=build /app .

# Claude Code and the Antigravity CLI (agy) are not redistributed in this image (#800). The launcher
# installed under both names downloads the exact archive pinned in provider-cli-pins.env on first
# use, checks its SHA-256 and runs it from a private cache (root: /var/cache/phleet-cli, created
# 0700 here and empty). Never run either name during the build: that would bake the binary back in.
COPY provider-cli-pins.env /usr/local/lib/phleet/provider-cli-pins.env
COPY scripts/provider-cli.sh /usr/local/lib/phleet/provider-cli.sh
RUN chmod 0755 /usr/local/lib/phleet/provider-cli.sh && \
    ln -s /usr/local/lib/phleet/provider-cli.sh /usr/local/bin/claude && \
    ln -s /usr/local/lib/phleet/provider-cli.sh /usr/local/bin/agy && \
    install -d -m 0700 /var/cache/phleet-cli
# agy replaces itself in the background when a newer release is out. This is its own switch (only
# the value "true" works); the launcher sets it as well.
ENV AGY_CLI_DISABLE_AUTO_UPDATE=true

COPY THIRD-PARTY-NOTICES.md /usr/share/doc/phleet/THIRD-PARTY-NOTICES.md

RUN mkdir -p /workspace /root/.claude

COPY skills/ /app/skills/

COPY scripts/acceptance_plan.py /opt/fleet/acceptance_plan.py
RUN test -f /opt/fleet/acceptance_plan.py && python3 /opt/fleet/acceptance_plan.py --help

COPY gh-auth.sh /app/gh-auth.sh
COPY entrypoint.sh /app/entrypoint.sh
RUN chmod +x /app/entrypoint.sh /app/gh-auth.sh
# entrypoint.sh reads the agent's configuration through the binary's one-shot mode, never itself.
# Fail the build if that mode is missing or cannot read the baked appsettings.json, which names no
# provider and so must come back as claude.
RUN dotnet Fleet.Agent.dll prepare facts | grep -qx 'PROVIDER=claude' || \
    (echo "ERROR: 'dotnet Fleet.Agent.dll prepare facts' did not report the baked configuration" && exit 1)
ENTRYPOINT ["/app/entrypoint.sh"]
