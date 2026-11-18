#!/usr/bin/env python3
"""
Persistent Faster-Whisper STT + Kokoro-82M TTS Worker for Skoven Companion.

Communicates over stdin/stdout with newline-delimited JSON messages.
Redirects all library stdout noise to stderr so stdout remains a clean JSON-RPC pipe.

Key invariant (Multi-Sentence WAV Concatenation):
Kokoro splits responses into individual sentences. We synthesize each sentence
into raw float32 sample buffers first, concatenate all sample arrays via
np.concatenate(chunks), and wrap the complete audio stream in a SINGLE valid
RIFF WAV container (24 kHz, 16-bit mono PCM).
"""

import base64
import io
import json
import math
import os
import re
import struct
import sys
import tempfile
import time
import wave

# Keep real stdout for JSON protocol; send library prints to stderr
_protocol_out = sys.stdout
sys.stdout = sys.stderr

import numpy as np

_SENTENCE_SPLIT = re.compile(r"(?<=[.!?…])\s+")


def split_sentences(text: str) -> list[str]:
    """Split reply text into speakable sentence chunks."""
    cleaned = re.sub(r"[`*_#>~]", "", text).strip()
    parts = [p.strip() for p in _SENTENCE_SPLIT.split(cleaned) if p.strip()]
    return parts or ([cleaned] if cleaned else [])


def compute_rms_and_duration(wav_bytes: bytes) -> tuple[float, float]:
    """Return (rms_normalized_0_to_1, duration_seconds) from WAV bytes."""
    try:
        with wave.open(io.BytesIO(wav_bytes), "rb") as wf:
            n_frames = wf.getnframes()
            sr = wf.getframerate()
            sampwidth = wf.getsampwidth()
            raw = wf.readframes(n_frames)
        duration = n_frames / float(sr) if sr > 0 else 0.0
        if sampwidth == 2 and len(raw) >= 2:
            count = len(raw) // 2
            samples = struct.unpack(f"<{count}h", raw[: count * 2])
            mean_sq = sum(s * s for s in samples) / count
            rms = math.sqrt(mean_sq) / 32768.0
            return rms, duration
        return 0.0, duration
    except Exception:
        return 0.0, 0.0


class SpeechEngine:
    def __init__(self) -> None:
        self.whisper_model = None
        self.kokoro_pipeline = None
        self.default_voice = os.environ.get("KOKORO_VOICE", "af_bella")

        # 1. Initialize Faster-Whisper
        try:
            from faster_whisper import WhisperModel
            model_name = os.environ.get("STT_MODEL", "tiny.en")
            print(f"[SpeechWorker] Loading Faster-Whisper ({model_name})...", file=sys.stderr)
            self.whisper_model = WhisperModel(model_name, device="cpu", compute_type="int8")
            print("[SpeechWorker] Faster-Whisper ready.", file=sys.stderr)
        except Exception as exc:
            print(f"[SpeechWorker] Faster-Whisper init warning: {exc}", file=sys.stderr)

        # 2. Initialize Kokoro-82M
        try:
            from kokoro import KPipeline
            print("[SpeechWorker] Loading Kokoro-82M TTS pipeline...", file=sys.stderr)
            self.kokoro_pipeline = KPipeline(lang_code="a")
            print("[SpeechWorker] Kokoro-82M ready.", file=sys.stderr)
        except Exception as exc:
            print(f"[SpeechWorker] Kokoro-82M init warning: {exc}", file=sys.stderr)

    def transcribe_wav(self, wav_bytes: bytes) -> dict:
        t0 = time.monotonic()
        rms, duration = compute_rms_and_duration(wav_bytes)
        if duration < 0.25 or rms < 0.003:
            return {
                "text": "",
                "rms": round(rms, 4),
                "duration": round(duration, 3),
                "ms": int((time.monotonic() - t0) * 1000),
            }

        if self.whisper_model is None:
            return {
                "text": "",
                "rms": round(rms, 4),
                "duration": round(duration, 3),
                "error": "Faster-Whisper not loaded",
            }

        with tempfile.NamedTemporaryFile(suffix=".wav", delete=True) as tmp:
            tmp.write(wav_bytes)
            tmp.flush()
            segments, _info = self.whisper_model.transcribe(
                tmp.name,
                language="en",
                beam_size=1,
                vad_filter=True,
                without_timestamps=True,
            )
            text = " ".join(seg.text for seg in segments).strip()

        return {
            "text": text,
            "rms": round(rms, 4),
            "duration": round(duration, 3),
            "ms": int((time.monotonic() - t0) * 1000),
        }

    def synthesize_full_speech(self, text: str, voice: str | None = None, speed: float = 1.0) -> bytes:
        """
        Kokoro TTS: synthesize all sentences into raw float32 sample arrays,
        concatenate them into ONE continuous buffer, and wrap in a SINGLE
        RIFF WAV container (24000 Hz, mono, 16-bit PCM).
        """
        voice = voice or self.default_voice
        speed = max(0.5, min(2.0, float(speed or 1.0)))
        sr = 24000

        sentences = split_sentences(text)
        if not sentences:
            sentences = ["Ready."]

        chunks: list[np.ndarray] = []

        if self.kokoro_pipeline is not None:
            for sentence in sentences:
                for _gs, _ps, samples in self.kokoro_pipeline(sentence, voice=voice, speed=speed):
                    if samples is not None:
                        arr = np.asarray(samples, dtype=np.float32).flatten()
                        if arr.size > 0:
                            chunks.append(arr)
                # Add a brief 80ms inter-sentence pause for natural cadence
                chunks.append(np.zeros(int(sr * 0.08), dtype=np.float32))

        if not chunks:
            # Fallback silence if empty
            chunks.append(np.zeros(int(sr * 0.2), dtype=np.float32))

        # Concatenate raw sample arrays BEFORE writing RIFF header
        full_samples = np.concatenate(chunks)
        int16_samples = (np.clip(full_samples, -1.0, 1.0) * 32767.0).astype(np.int16)

        # Write exactly one RIFF container
        buffer = io.BytesIO()
        with wave.open(buffer, "wb") as wav_file:
            wav_file.setnchannels(1)
            wav_file.setsampwidth(2)
            wav_file.setframerate(sr)
            wav_file.writeframes(int16_samples.tobytes())
        return buffer.getvalue()


def send_response(obj: dict) -> None:
    _protocol_out.write(json.dumps(obj) + "\n")
    _protocol_out.flush()


def main() -> None:
    engine = SpeechEngine()
    send_response({
        "type": "ready",
        "stt": engine.whisper_model is not None,
        "tts": engine.kokoro_pipeline is not None,
    })

    for line in sys.stdin:
        line = line.strip()
        if not line:
            continue
        req_id = None
        try:
            req = json.loads(line)
            req_id = req.get("id")
            action = req.get("action")

            if action == "ping":
                send_response({"id": req_id, "ok": True})
            elif action == "stt":
                wav_bytes = base64.b64decode(req["wav_b64"])
                res = engine.transcribe_wav(wav_bytes)
                send_response({"id": req_id, "ok": True, **res})
            elif action == "tts":
                t0 = time.monotonic()
                text = req.get("text", "")
                voice = req.get("voice")
                speed = float(req.get("speed", 1.0))
                wav_bytes = engine.synthesize_full_speech(text, voice=voice, speed=speed)
                send_response({
                    "id": req_id,
                    "ok": True,
                    "wav_b64": base64.b64encode(wav_bytes).decode("ascii"),
                    "bytes": len(wav_bytes),
                    "ms": int((time.monotonic() - t0) * 1000),
                })
            else:
                send_response({"id": req_id, "ok": False, "error": f"Unknown action: {action}"})
        except Exception as exc:
            send_response({"id": req_id, "ok": False, "error": str(exc)})


if __name__ == "__main__":
    main()
