FROM python:3.11-slim

RUN apt-get update && apt-get install -y --no-install-recommends ffmpeg && rm -rf /var/lib/apt/lists/*
# The FFmpeg packages this build installed, with their source package and version, for
# THIRD-PARTY-NOTICES.md (#800): recorded here, since the distribution's patch versions move.
RUN mkdir -p /usr/share/doc/phleet && \
    dpkg-query -W -f='${db:Status-Abbrev} ${binary:Package} ${Version} ${source:Package} ${source:Version}\n' | \
      awk '$1 == "ii" && $4 == "ffmpeg" { print $2, $3, $4, $5 }' > /usr/share/doc/phleet/ffmpeg-packages.txt && \
    grep -q '^ffmpeg ' /usr/share/doc/phleet/ffmpeg-packages.txt

# av (PyAV) is pinned for THIRD-PARTY-NOTICES.md: its wheel bundles the FFmpeg libraries it names.
RUN pip install --no-cache-dir \
    faster-whisper==1.1.1 \
    av==18.1.1 \
    fastapi==0.115.6 \
    "uvicorn[standard]==0.34.0" \
    python-multipart==0.0.20 \
    requests

# Built from the repository root (scripts/lib/release-images.sh), for the notices file.
COPY whisper/app.py /app/app.py
COPY THIRD-PARTY-NOTICES.md /usr/share/doc/phleet/THIRD-PARTY-NOTICES.md

WORKDIR /app

EXPOSE 8080

CMD ["uvicorn", "app:app", "--host", "0.0.0.0", "--port", "8080"]
