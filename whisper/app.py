import asyncio
import os
import tempfile
import subprocess
from contextlib import asynccontextmanager
from fastapi import FastAPI, HTTPException, UploadFile, File
from faster_whisper import WhisperModel

WHISPER_MODEL = os.environ.get("WHISPER_MODEL", "small")
BEAM_SIZE = 5
LANG_PROB_THRESHOLD = 0.5
FORCED_LANGS = [
    lang.strip()
    for lang in os.environ.get("WHISPER_FALLBACK_LANGS", "en,ru").split(",")
    if lang.strip()
] or ["en", "ru"]
MAX_UPLOAD_BYTES = int(os.environ.get("WHISPER_MAX_UPLOAD_BYTES", str(50 * 1024 * 1024)))
if MAX_UPLOAD_BYTES < 0:
    raise ValueError("WHISPER_MAX_UPLOAD_BYTES must not be negative")


def resolve_hotwords(raw):
    """Normalize the operator-supplied glossary.

    Missing, empty, and whitespace-only values all mean "no glossary" and
    return None so decoding keeps its default behavior.
    """
    if raw is None:
        return None
    return raw.strip() or None


HOTWORDS = resolve_hotwords(os.environ.get("WHISPER_HOTWORDS"))

# Extra decode arguments shared by the automatic and forced-language passes.
# Stays empty when no glossary is configured, so the decode call is unchanged.
HOTWORD_KWARGS = {"hotwords": HOTWORDS} if HOTWORDS else {}

model: WhisperModel = None


@asynccontextmanager
async def lifespan(app: FastAPI):
    global model
    model = WhisperModel(WHISPER_MODEL, device="cpu", compute_type="int8")
    yield


app = FastAPI(lifespan=lifespan)


@app.get("/health")
def health():
    return {"status": "ok", "model": WHISPER_MODEL}


def _transcribe_sync(audio_bytes: bytes):
    with tempfile.NamedTemporaryFile(suffix=".input", delete=False) as tmp_in:
        tmp_in.write(audio_bytes)
        tmp_in_path = tmp_in.name

    tmp_wav_path = tmp_in_path + ".wav"
    try:
        subprocess.run(
            ["ffmpeg", "-y", "-i", tmp_in_path, "-ar", "16000", "-ac", "1", tmp_wav_path],
            check=True,
            capture_output=True,
        )

        segments, info = model.transcribe(tmp_wav_path, beam_size=BEAM_SIZE, **HOTWORD_KWARGS)
        segments = list(segments)

        if info.language_probability >= LANG_PROB_THRESHOLD:
            text = " ".join(s.text for s in segments).strip()
            return {"text": text, "language": info.language}

        best_text = ""
        best_score = float("-inf")
        best_lang = FORCED_LANGS[0]

        for lang in FORCED_LANGS:
            forced_segments, _ = model.transcribe(
                tmp_wav_path, beam_size=BEAM_SIZE, language=lang, **HOTWORD_KWARGS
            )
            forced_segments = list(forced_segments)
            if not forced_segments:
                continue
            avg_logprob = sum(s.avg_logprob for s in forced_segments) / len(forced_segments)
            if avg_logprob > best_score:
                best_score = avg_logprob
                best_text = " ".join(s.text for s in forced_segments).strip()
                best_lang = lang

        return {"text": best_text, "language": best_lang}
    finally:
        for path in (tmp_in_path, tmp_wav_path):
            try:
                os.unlink(path)
            except OSError:
                pass


@app.post("/transcribe")
async def transcribe(audio: UploadFile = File(...)):
    audio_bytes = await audio.read(MAX_UPLOAD_BYTES + 1)
    if len(audio_bytes) > MAX_UPLOAD_BYTES:
        raise HTTPException(status_code=413, detail="Audio upload exceeds maximum size limit")
    return await asyncio.to_thread(_transcribe_sync, audio_bytes)
