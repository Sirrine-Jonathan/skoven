/**
 * Host Speech Service — Faster-Whisper STT + Kokoro-82M TTS
 *
 * Manages a persistent Python worker (`speech_worker.py`) so both
 * Faster-Whisper and Kokoro-82M stay warm in memory across turns.
 *
 * Also caches generated single-RIFF WAV containers in memory so the Quest
 * can download them via `GET /api/audio/:id` using `UnityWebRequestMultimedia.GetAudioClip`.
 */

import { spawn, type ChildProcessWithoutNullStreams } from "child_process";
import fs from "fs";
import path from "path";
import readline from "readline";

export interface SttResult {
  text: string;
  rms: number;
  duration: number;
  ms: number;
}

export interface TtsResult {
  audioId: string;
  audioUrl: string;
  wavBuffer: Buffer;
  ms: number;
}

interface PendingRequest {
  resolve: (val: Record<string, unknown>) => void;
  reject: (err: Error) => void;
}

export class HostSpeechService {
  private proc: ChildProcessWithoutNullStreams | null = null;
  private reqCounter = 0;
  private pending = new Map<number, PendingRequest>();
  private audioCache = new Map<string, Buffer>();
  private audioCounter = 0;
  private isReady = false;
  private voice = process.env["KOKORO_VOICE"] ?? "af_bella";
  private speed = 1.0;

  constructor() {
    this.startWorker();
  }

  private resolvePythonBinary(): string {
    const candidates = [
      process.env["SKOVEN_PYTHON_BIN"],
      "/Users/jonathansirrine/douglas/workspace/vr-games/scared-wizard/.venv/bin/python",
      "/Users/jonathansirrine/dev/vr-games/scared-wizard/.venv/bin/python",
      "/opt/homebrew/bin/python3",
      "python3",
    ];
    for (const c of candidates) {
      if (c && (c === "python3" || fs.existsSync(c))) {
        return c;
      }
    }
    return "python3";
  }

  private resolveWorkerPath(): string {
    // Works whether running from src/ (ts-node) or dist/ (compiled tsc)
    const inDir = path.join(__dirname, "speech_worker.py");
    if (fs.existsSync(inDir)) return inDir;
    const inSrc = path.resolve(__dirname, "../../src/speech/speech_worker.py");
    if (fs.existsSync(inSrc)) return inSrc;
    return inDir;
  }

  private startWorker(): void {
    const pythonBin = this.resolvePythonBinary();
    const workerScript = this.resolveWorkerPath();

    console.log(`[SpeechService] Spawning speech worker: ${pythonBin} ${workerScript}`);
    this.proc = spawn(pythonBin, [workerScript], {
      stdio: ["pipe", "pipe", "pipe"],
      env: {
        ...process.env,
        PYTHONUNBUFFERED: "1",
      },
    });

    const rl = readline.createInterface({ input: this.proc.stdout });
    rl.on("line", (line: string) => {
      const trimmed = line.trim();
      if (!trimmed) return;
      try {
        const msg = JSON.parse(trimmed) as Record<string, unknown>;
        if (msg["type"] === "ready") {
          this.isReady = true;
          console.log(
            `[SpeechService] Worker ready (Faster-Whisper=${String(msg["stt"])}, Kokoro-82M=${String(msg["tts"])})`
          );
          return;
        }
        const id = msg["id"] as number | undefined;
        if (id !== undefined && this.pending.has(id)) {
          const handler = this.pending.get(id)!;
          this.pending.delete(id);
          if (msg["ok"] === false) {
            handler.reject(new Error(String(msg["error"] ?? "Speech worker error")));
          } else {
            handler.resolve(msg);
          }
        }
      } catch (err) {
        console.warn("[SpeechService] Non-JSON line from worker:", trimmed, err);
      }
    });

    this.proc.stderr.on("data", (chunk: Buffer) => {
      const text = chunk.toString().trim();
      if (text && text.includes("[SpeechWorker]")) {
        console.log(text);
      }
    });

    this.proc.on("exit", (code) => {
      console.warn(`[SpeechService] Worker exited with code ${String(code)}`);
      this.isReady = false;
      for (const [, p] of this.pending) {
        p.reject(new Error("Speech worker exited"));
      }
      this.pending.clear();
    });
  }

  private sendRequest(payload: Record<string, unknown>, timeoutMs = 20000): Promise<Record<string, unknown>> {
    if (!this.proc || this.proc.killed) {
      this.startWorker();
    }
    const id = ++this.reqCounter;
    return new Promise((resolve, reject) => {
      const timer = setTimeout(() => {
        if (this.pending.has(id)) {
          this.pending.delete(id);
          reject(new Error(`Speech worker request ${id} timed out after ${timeoutMs}ms`));
        }
      }, timeoutMs);

      this.pending.set(id, {
        resolve: (val) => {
          clearTimeout(timer);
          resolve(val);
        },
        reject: (err) => {
          clearTimeout(timer);
          reject(err);
        },
      });

      this.proc!.stdin.write(JSON.stringify({ id, ...payload }) + "\n");
    });
  }

  setVoiceSettings(voice?: string, speed?: number): void {
    if (voice) this.voice = voice;
    if (speed !== undefined && speed >= 0.5 && speed <= 2.0) {
      this.speed = speed;
    }
  }

  getVoiceSettings(): { voice: string; speed: number; ready: boolean } {
    return { voice: this.voice, speed: this.speed, ready: this.isReady };
  }

  /**
   * Transcribe either a WAV buffer or raw 16kHz 16-bit mono PCM buffer.
   */
  async transcribe(audioBuffer: Buffer): Promise<SttResult> {
    const wavBuffer = isRiffWav(audioBuffer)
      ? audioBuffer
      : pcmToWav(audioBuffer, 16000, 1, 16);

    const res = await this.sendRequest({
      action: "stt",
      wav_b64: wavBuffer.toString("base64"),
    });

    return {
      text: String(res["text"] ?? "").trim(),
      rms: Number(res["rms"] ?? 0),
      duration: Number(res["duration"] ?? 0),
      ms: Number(res["ms"] ?? 0),
    };
  }

  /**
   * Synthesize full multi-sentence speech into a SINGLE RIFF WAV container
   * via Kokoro-82M and cache it under `/api/audio/:id`.
   */
  async synthesize(text: string, voiceOverride?: string, speedOverride?: number): Promise<TtsResult> {
    const res = await this.sendRequest({
      action: "tts",
      text,
      voice: voiceOverride ?? this.voice,
      speed: speedOverride ?? this.speed,
    });

    const wavBuffer = Buffer.from(String(res["wav_b64"] ?? ""), "base64");
    const audioId = `speech-${Date.now()}-${++this.audioCounter}.wav`;
    this.audioCache.set(audioId, wavBuffer);

    // Keep last 40 cached clips in memory
    if (this.audioCache.size > 40) {
      const oldestKey = this.audioCache.keys().next().value;
      if (oldestKey) this.audioCache.delete(oldestKey);
    }

    return {
      audioId,
      audioUrl: `/api/audio/${audioId}`,
      wavBuffer,
      ms: Number(res["ms"] ?? 0),
    };
  }

  getAudioBuffer(audioId: string): Buffer | undefined {
    return this.audioCache.get(audioId);
  }
}

export function isRiffWav(buf: Buffer): boolean {
  return (
    buf.length >= 44 &&
    buf.toString("ascii", 0, 4) === "RIFF" &&
    buf.toString("ascii", 8, 12) === "WAVE"
  );
}

export function pcmToWav(
  pcm: Buffer,
  sampleRate: number,
  channels: number,
  bitDepth: number
): Buffer {
  const byteRate = (sampleRate * channels * bitDepth) / 8;
  const blockAlign = (channels * bitDepth) / 8;
  const dataSize = pcm.length;
  const headerSize = 44;
  const buf = Buffer.alloc(headerSize + dataSize);

  buf.write("RIFF", 0);
  buf.writeUInt32LE(36 + dataSize, 4);
  buf.write("WAVE", 8);
  buf.write("fmt ", 12);
  buf.writeUInt32LE(16, 16);
  buf.writeUInt16LE(1, 20);
  buf.writeUInt16LE(channels, 22);
  buf.writeUInt32LE(sampleRate, 24);
  buf.writeUInt32LE(byteRate, 28);
  buf.writeUInt16LE(blockAlign, 32);
  buf.writeUInt16LE(bitDepth, 34);
  buf.write("data", 36);
  buf.writeUInt32LE(dataSize, 40);
  pcm.copy(buf, headerSize);

  return buf;
}
