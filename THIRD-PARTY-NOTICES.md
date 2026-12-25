# Third-party notices

Phleet's own source is licensed under the MIT License (see `LICENSE`). The container images published at `ghcr.io/anurmatov/phleet-*` also contain the third-party software below, each under its own license. Every image carries this file at `/usr/share/doc/phleet/THIRD-PARTY-NOTICES.md`.

## Bundled components

| Component | Version | License | Image | Corresponding source |
| --- | --- | --- | --- | --- |
| MinIO Client (`mc`) | `RELEASE.2025-08-13T08-35-41Z` | AGPL-3.0 | agent | [tag](https://github.com/minio/mc/tree/RELEASE.2025-08-13T08-35-41Z), [archive](https://github.com/minio/mc/archive/refs/tags/RELEASE.2025-08-13T08-35-41Z.tar.gz) |
| Codex CLI (`@openai/codex`) | `0.177.4` | Apache-2.0 | agent | [tag](https://github.com/openai/codex/tree/rust-v0.177.4), [archive](https://github.com/openai/codex/archive/refs/tags/rust-v0.177.4.tar.gz) |
| Docker CLI (static client) | `27.5.1` | Apache-2.0 | agent | [tag](https://github.com/docker/cli/tree/v27.5.1), [archive](https://github.com/docker/cli/archive/refs/tags/v27.5.1.tar.gz) |
| GitHub CLI (`gh`) | `2.108.0` | MIT | agent | [tag](https://github.com/cli/cli/tree/v2.108.0), [archive](https://github.com/cli/cli/archive/refs/tags/v2.108.0.tar.gz) |
| FFmpeg (`ffmpeg`, `ffprobe` and libraries), distribution packages | recorded per build in `/usr/share/doc/phleet/ffmpeg-packages.txt` | GPL, as configured by each distribution (Ubuntu 24.04: GPL-2.0-or-later); `ffmpeg -L` in the image prints the build's license | agent (Ubuntu), whisper (Debian) | See [Distribution packages](#distribution-packages) |
| Poppler (`pdftotext`, `pdfinfo`, `pdftoppm` and `libpoppler`), distribution packages | recorded per build in `/usr/share/doc/phleet/poppler-packages.txt` | GPL-2.0-only or GPL-3.0-only, per the distribution's `poppler` package (Ubuntu 24.04) | agent (Ubuntu) | See [Distribution packages](#distribution-packages) |
| PyAV (`av`) | `18.1.1` | BSD-3-Clause | whisper | [tag](https://github.com/PyAV-Org/PyAV/tree/v18.1.1), [archive](https://github.com/PyAV-Org/PyAV/archive/refs/tags/v18.1.1.tar.gz) |
| FFmpeg libraries in the PyAV wheel (`av.libs/`) | FFmpeg `8.1.3` | LGPL-3.0-or-later (built without `--enable-gpl`) | whisper | [ffmpeg-8.1.3.tar.xz](https://ffmpeg.org/releases/ffmpeg-8.1.3.tar.xz), [wheel build scripts](https://github.com/PyAV-Org/pyav-ffmpeg) |
| all-MiniLM-L6-v2 (ONNX model and vocabulary) | revision `1110a243fdf4706b3f48f1d95db1a4f5529b4d41` | Apache-2.0 | memory | [model at that revision](https://huggingface.co/sentence-transformers/all-MiniLM-L6-v2/tree/1110a243fdf4706b3f48f1d95db1a4f5529b4d41) |

The PyAV wheel bundles further shared libraries next to FFmpeg (codec, TLS and audio libraries). Each is listed with its license in the wheel's own `av-18.1.1.dist-info/licenses/` and `av-18.1.1.dist-info/sboms/` inside the whisper image's Python `site-packages`.

## Distribution packages

The images are built on these base images. Packages installed from a distribution keep their copyright and license files under `/usr/share/doc/<package>/copyright`, where present.

| Images | Base | Distribution | Source of its packages |
| --- | --- | --- | --- |
| agent, orchestrator, bridge, memory, temporal-bridge, telegram, comms, secrets | `mcr.microsoft.com/dotnet/sdk:10.0`, `mcr.microsoft.com/dotnet/aspnet:10.0` | Ubuntu 24.04 (noble) | `https://launchpad.net/ubuntu/+source/<source>/<version>` |
| whisper | `python:3.11-slim` | Debian 13 (trixie) | `https://sources.debian.org/src/<source>/<version>/` (older versions: `https://snapshot.debian.org/package/<source>/<version>/`) |
| dashboard | `nginx:*-alpine` | Alpine Linux | [aports](https://gitlab.alpinelinux.org/alpine/aports), at the image's Alpine release branch |

For FFmpeg, `/usr/share/doc/phleet/ffmpeg-packages.txt` in the agent and whisper images lists each installed FFmpeg package as `<package> <version> <source package> <source version>`; for Poppler, `/usr/share/doc/phleet/poppler-packages.txt` in the agent image does the same. The source package and version locate the exact source in the archive above. To list every package of an Ubuntu or Debian image with its source, run `dpkg-query -W -f='${binary:Package} ${Version} ${source:Package} ${source:Version}\n'` in it.

Node.js in the agent image comes from the NodeSource apt repository. Its license files are under `/usr/share/doc/nodejs/`.

## Not distributed

Claude Code (`@anthropic-ai/claude-code`) and the Antigravity CLI (`agy`) are not included in any image. On first use, the launcher installed as `/usr/local/bin/claude` and `/usr/local/bin/agy` downloads the exact release pinned in `provider-cli-pins.env` from its publisher and checks its SHA-256. These tools are provided by their publishers under their own terms.
