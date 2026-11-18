/**
 * Unified HTTP + WebSocket Server — Quest ↔ Companion Bridge (Port 8765)
 *
 * Exposes on port 8765:
 * - WebSocket (`ws://<host>:8765`) for real-time spatial UI & agent events
 * - `GET  /api/health`     — health & speech engine status
 * - `POST /api/stt`        — real-time partial & final Faster-Whisper STT
 * - `POST /api/tts`        — Kokoro-82M multi-sentence single-RIFF WAV synthesis
 * - `GET  /api/audio/:id`  — serves synthesized WAV audio to Unity's AudioSource
 */

import http from "http";
import fs from "fs";
import path from "path";
import { WebSocketServer, WebSocket } from "ws";
import type { RawData } from "ws";
import type { QuestMessage, HostMessage } from "../types/protocol.js";
import { GitClient } from "../git/index.js";
import { LLMClient } from "../llm/index.js";
import { SpeechToText } from "../stt/index.js";
import { HostSpeechService } from "../speech/index.js";
import { AgentOrchestrator } from "../agent/orchestrator.js";
import type { ProjectContext, ConversationTurn } from "../llm/index.js";
import { resolveProviderConfig } from "../llm/providers.js";
import type { ProviderID } from "../llm/providers.js";

// ── Session ────────────────────────────────────────────────────────────────

interface Session {
  deviceId: string;
  git: GitClient | null;
  projectContext: ProjectContext | null;
  orchestrator: AgentOrchestrator | null;
  audioBuffer: Buffer[];
  conversationHistory: ConversationTurn[];
}

function resolveDefaultProjectPath(requested?: string): string {
  const candidates = [
    requested,
    process.env["SKOVEN_DEFAULT_PROJECT"],
    path.resolve(__dirname, "../../.."),
    "/Users/jonathansirrine/douglas/workspace/vr-games/skoven",
    "/Users/jonathansirrine/dev/vr-games/skoven",
  ];
  for (const c of candidates) {
    if (c && fs.existsSync(c)) {
      return c;
    }
  }
  return process.cwd();
}

// ── Server ─────────────────────────────────────────────────────────────────

export function startServer(): void {
  const port = parseInt(process.env["SKOVEN_PORT"] ?? "8765", 10);
  const allowedDevices = (process.env["SKOVEN_ALLOWED_DEVICES"] ?? "")
    .split(",")
    .map((d) => d.trim())
    .filter(Boolean);

  const speechService = new HostSpeechService();
  const fallbackStt = new SpeechToText();
  const llm = new LLMClient();

  const providerInfo = llm.getProviderInfo();
  const config = resolveProviderConfig(providerInfo.provider as ProviderID);
  console.log(
    `[Skoven] LLM provider: ${config.displayName} / model: ${providerInfo.model}`
  );

  const activeClients = new Set<WebSocket>();

  // ── HTTP Server (shares port 8765 with WebSocket) ────────────────────────
  const httpServer = http.createServer(async (req, res) => {
    const url = req.url ?? "/";

    // CORS headers
    res.setHeader("Access-Control-Allow-Origin", "*");
    res.setHeader("Access-Control-Allow-Methods", "GET, POST, OPTIONS");
    res.setHeader("Access-Control-Allow-Headers", "Content-Type");

    if (req.method === "OPTIONS") {
      res.writeHead(204);
      res.end();
      return;
    }

    // 1. GET /api/health
    if (req.method === "GET" && url.startsWith("/api/health")) {
      const voiceInfo = speechService.getVoiceSettings();
      const pInfo = llm.getProviderInfo();
      res.writeHead(200, { "Content-Type": "application/json" });
      res.end(
        JSON.stringify({
          ok: true,
          stt: "faster-whisper",
          tts: "kokoro-82m",
          speechWorkerReady: voiceInfo.ready,
          voice: voiceInfo.voice,
          voiceSpeed: voiceInfo.speed,
          llmProvider: pInfo.provider,
          llmModel: pInfo.model,
        })
      );
      return;
    }

    // 2. GET /api/audio/:id — Serve single-RIFF WAV container to Unity AudioSource
    if (req.method === "GET" && url.startsWith("/api/audio/")) {
      const audioId = decodeURIComponent(url.replace("/api/audio/", "").split("?")[0] ?? "");
      const wavBuf = speechService.getAudioBuffer(audioId);
      if (!wavBuf) {
        res.writeHead(404, { "Content-Type": "application/json" });
        res.end(JSON.stringify({ ok: false, error: "Audio clip not found" }));
        return;
      }
      res.writeHead(200, {
        "Content-Type": "audio/wav",
        "Content-Length": wavBuf.length,
        "Cache-Control": "no-cache",
      });
      res.end(wavBuf);
      return;
    }

    // 3. POST /api/stt — Real-time partial (~500ms) or final STT via Faster-Whisper
    if (req.method === "POST" && url.startsWith("/api/stt")) {
      try {
        const bodyBuf = await readRequestBody(req);
        if (bodyBuf.length === 0) {
          res.writeHead(400, { "Content-Type": "application/json" });
          res.end(JSON.stringify({ ok: false, transcript: "" }));
          return;
        }

        const sttRes = await speechService.transcribe(bodyBuf);
        if (sttRes.text) {
          console.log(
            `[STT Live] "${sttRes.text}" (dur=${sttRes.duration}s, rms=${sttRes.rms}, ${sttRes.ms}ms)`
          );
          // Also broadcast partial_transcript over WebSocket for any subscribed UI
          const partialMsg = JSON.stringify({
            type: "partial_transcript",
            text: sttRes.text,
          });
          for (const client of activeClients) {
            if (client.readyState === WebSocket.OPEN) {
              client.send(partialMsg);
            }
          }
        }

        res.writeHead(200, { "Content-Type": "application/json" });
        res.end(
          JSON.stringify({
            ok: true,
            transcript: sttRes.text,
            rms: sttRes.rms,
            duration: sttRes.duration,
            ms: sttRes.ms,
          })
        );
      } catch (err) {
        const msg = err instanceof Error ? err.message : String(err);
        console.error("[STT HTTP] Error:", msg);
        res.writeHead(500, { "Content-Type": "application/json" });
        res.end(JSON.stringify({ ok: false, error: msg, transcript: "" }));
      }
      return;
    }

    // 4. POST /api/tts — Direct Kokoro-82M synthesis endpoint
    if (req.method === "POST" && url.startsWith("/api/tts")) {
      try {
        const bodyBuf = await readRequestBody(req);
        const bodyJson = JSON.parse(bodyBuf.toString("utf-8") || "{}") as {
          text?: string;
          voice?: string;
          speed?: number;
          rawWav?: boolean;
        };
        const text = bodyJson.text ?? "Ready.";
        const ttsRes = await speechService.synthesize(text, bodyJson.voice, bodyJson.speed);
        console.log(
          `[TTS] Synthesized "${text.slice(0, 60)}" -> ${ttsRes.audioUrl} (${ttsRes.wavBuffer.length} bytes, ${ttsRes.ms}ms)`
        );

        if (bodyJson.rawWav) {
          res.writeHead(200, {
            "Content-Type": "audio/wav",
            "Content-Length": ttsRes.wavBuffer.length,
          });
          res.end(ttsRes.wavBuffer);
        } else {
          res.writeHead(200, { "Content-Type": "application/json" });
          res.end(
            JSON.stringify({
              ok: true,
              audioId: ttsRes.audioId,
              audioUrl: ttsRes.audioUrl,
              bytes: ttsRes.wavBuffer.length,
              ms: ttsRes.ms,
            })
          );
        }
      } catch (err) {
        const msg = err instanceof Error ? err.message : String(err);
        console.error("[TTS HTTP] Error:", msg);
        res.writeHead(500, { "Content-Type": "application/json" });
        res.end(JSON.stringify({ ok: false, error: msg }));
      }
      return;
    }

    res.writeHead(404, { "Content-Type": "application/json" });
    res.end(JSON.stringify({ ok: false, error: "Not found" }));
  });

  const wss = new WebSocketServer({ server: httpServer });

  httpServer.listen(port, "0.0.0.0", () => {
    console.log(`[Skoven] Companion HTTP + WebSocket listening on http://0.0.0.0:${port}`);
    console.log(
      `[Skoven] Accessible via Wi-Fi or USB reverse tethering (adb reverse tcp:${port} tcp:${port})`
    );
    if (allowedDevices.length > 0) {
      console.log(`[Skoven] Allowed device IDs: ${allowedDevices.join(", ")}`);
    } else {
      console.log(
        `[Skoven] No device allowlist configured — accepting any device (dev mode).`
      );
    }
  });

  wss.on("connection", (ws: WebSocket) => {
    activeClients.add(ws);

    const session: Session = {
      deviceId: "",
      git: null,
      projectContext: null,
      orchestrator: null,
      audioBuffer: [],
      conversationHistory: [],
    };

    const sendRaw = (msg: HostMessage): void => {
      if (ws.readyState === WebSocket.OPEN) {
        ws.send(JSON.stringify(msg));
      }
    };

    // Intercept `speech` messages so every spoken response is synthesized via Kokoro-82M
    // into a single RIFF WAV container and accompanied by `audioUrl`!
    const send = (msg: HostMessage): void => {
      if (msg.type === "speech") {
        void (async () => {
          try {
            const ttsRes = await speechService.synthesize(msg.text);
            console.log(
              `[Kokoro TTS] "${msg.text.slice(0, 70)}" -> ${ttsRes.audioUrl} (${ttsRes.wavBuffer.length} bytes, ${ttsRes.ms}ms)`
            );
            sendRaw({
              type: "orb_state",
              state: "speaking",
              statusText: "Speaking...",
            });
            sendRaw({
              ...msg,
              audioUrl: ttsRes.audioUrl,
            });
          } catch (err) {
            console.error("[Kokoro TTS] Synthesis fallback:", err);
            sendRaw(msg);
          }
        })();
        return;
      }
      sendRaw(msg);
    };

    ws.on("message", async (raw: RawData) => {
      let msg: QuestMessage;
      try {
        msg = JSON.parse(raw.toString()) as QuestMessage;
      } catch {
        console.warn("[Skoven] Received non-JSON message — ignoring.");
        return;
      }

      try {
        await handleMessage(
          msg,
          session,
          send,
          speechService,
          fallbackStt,
          llm,
          allowedDevices
        );
      } catch (err) {
        const message = err instanceof Error ? err.message : String(err);
        console.error(`[Skoven] Error handling message type=${msg.type}:`, message);
        send({
          type: "agent_error",
          stage: "understand",
          message: `Internal error: ${message}`,
          suggestion: "Check the companion app logs.",
        });
        send({
          type: "speech",
          text: "Something went wrong on my end. Check the terminal logs.",
          priority: "high",
        });
      }
    });

    ws.on("close", () => {
      activeClients.delete(ws);
      if (session.deviceId) {
        console.log(`[Skoven] Quest disconnected: ${session.deviceId}`);
      }
    });

    ws.on("error", (err) => {
      console.error("[Skoven] WebSocket error:", err.message);
    });
  });

  wss.on("error", (err) => {
    console.error("[Skoven] Server error:", err.message);
  });
}

function readRequestBody(req: http.IncomingMessage): Promise<Buffer> {
  return new Promise((resolve, reject) => {
    const chunks: Buffer[] = [];
    req.on("data", (chunk: Buffer) => chunks.push(chunk));
    req.on("end", () => resolve(Buffer.concat(chunks)));
    req.on("error", reject);
  });
}

// ── Message handler ────────────────────────────────────────────────────────

async function handleMessage(
  msg: QuestMessage,
  session: Session,
  send: (msg: HostMessage) => void,
  speechService: HostSpeechService,
  fallbackStt: SpeechToText,
  llm: LLMClient,
  allowedDevices: string[]
): Promise<void> {
  // ── Handshake ──────────────────────────────────────────────────────────

  if (msg.type === "handshake") {
    if (
      allowedDevices.length > 0 &&
      !allowedDevices.includes(msg.deviceId)
    ) {
      console.warn(
        `[Skoven] Rejected connection from unknown device: ${msg.deviceId}`
      );
      send({
        type: "agent_error",
        stage: "understand",
        message: `Device not authorized: ${msg.deviceId}`,
        suggestion: "Add this device ID to SKOVEN_ALLOWED_DEVICES in .env",
      });
      return;
    }

    session.deviceId = msg.deviceId;
    console.log(`[Skoven] Quest connected: ${msg.deviceId}`);

    const projectPath = resolveDefaultProjectPath(msg.projectPath);

    const git = new GitClient(projectPath);
    session.git = git;

    const [projectName, branch, recentCommits] = await Promise.all([
      git.getProjectName(),
      git.getCurrentBranch(),
      git.getRecentCommits(5),
    ]);

    const projectContext: ProjectContext = {
      projectName,
      projectPath,
      branch,
      recentCommits,
      conversationHistory: session.conversationHistory,
    };
    session.projectContext = projectContext;

    const agentCtx = { git, send };
    session.orchestrator = new AgentOrchestrator(agentCtx, llm, projectContext);

    send({
      type: "handshake_ack",
      projectName,
      projectPath,
      branch,
      recentCommits,
      status: "connected",
    });

    send({
      type: "orb_state",
      state: "idle",
      statusText: `Connected: ${projectName} (${branch})`,
    });

    // Stream initial status to the Terminal Log Forwarding panel
    session.orchestrator.tools.streamLog(
      "stdout",
      `[Skoven Host] Connected to ${projectName} on branch ${branch} (${projectPath})\n`
    );

    const lastCommit = recentCommits[0];
    const briefing = lastCommit
      ? `Connected to ${projectName} on branch ${branch}. The latest commit is ${lastCommit.message}.`
      : `Connected to ${projectName} on branch ${branch}.`;

    send({
      type: "speech",
      text: `${briefing} Hold the A button whenever you're ready to talk.`,
      priority: "normal",
    });
    return;
  }

  // Auto-initialize session if a message arrives before handshake
  if (!session.git || !session.orchestrator || !session.projectContext) {
    const projectPath = resolveDefaultProjectPath();
    const git = new GitClient(projectPath);
    session.git = git;
    const [projectName, branch, recentCommits] = await Promise.all([
      git.getProjectName(),
      git.getCurrentBranch(),
      git.getRecentCommits(5),
    ]);
    session.projectContext = {
      projectName,
      projectPath,
      branch,
      recentCommits,
      conversationHistory: session.conversationHistory,
    };
    session.orchestrator = new AgentOrchestrator({ git, send }, llm, session.projectContext);
  }

  // ── Hard stop ──────────────────────────────────────────────────────────

  if (msg.type === "stop") {
    session.orchestrator.stop();
    return;
  }

  // ── Approval / rejection ───────────────────────────────────────────────

  if (msg.type === "approval") {
    await session.orchestrator.handleApproval(msg.decision, msg.comment);
    return;
  }

  // ── Interactive question reply (`answer_question`) ─────────────────────

  if (msg.type === "answer_question") {
    await session.orchestrator.handleAnswerQuestion(msg.questionId, msg.selectedOption);
    return;
  }

  // ── Settings update from Wrist/Hand Menu ───────────────────────────────

  if (msg.type === "update_settings") {
    llm.updateSettings(msg.provider, msg.model, msg.thinkingEffort);
    speechService.setVoiceSettings(msg.voice, msg.voiceSpeed);
    const pInfo = llm.getProviderInfo();
    const vInfo = speechService.getVoiceSettings();

    send({
      type: "settings_ack",
      provider: pInfo.provider,
      model: pInfo.model,
      thinkingEffort: llm.getThinkingEffort(),
      voiceSpeed: vInfo.speed,
    });
    session.orchestrator.tools.streamLog(
      "stdout",
      `[Settings] Provider=${pInfo.provider}, Model=${pInfo.model}, Effort=${Math.round(
        llm.getThinkingEffort() * 100
      )}%, VoiceSpeed=${vInfo.speed.toFixed(1)}x\n`
    );
    return;
  }

  // ── Explicit workspace/session commands ────────────────────────────────

  if (msg.type === "command") {
    handleCommand(msg.action, msg.payload ?? {}, session, send);
    return;
  }

  // ── Audio chunk — partial live STT or final turn transcription ─────────

  if (msg.type === "audio_chunk") {
    const chunkBuf = Buffer.from(msg.data, "base64");

    // Live ~500ms partial audio streaming while holding 'A'
    if (msg.isPartial) {
      try {
        const partialRes = await speechService.transcribe(chunkBuf);
        if (partialRes.text) {
          send({
            type: "partial_transcript",
            text: partialRes.text,
          });
        }
      } catch (err) {
        console.warn("[Skoven] Partial STT warning:", err);
      }
      return;
    }

    session.audioBuffer.push(chunkBuf);

    if (msg.isFinal) {
      const audio = Buffer.concat(session.audioBuffer);
      session.audioBuffer = [];

      send({
        type: "orb_state",
        state: "thinking",
        statusText: "Transcribing speech...",
      });

      let transcript = "";
      try {
        const res = await speechService.transcribe(audio);
        transcript = res.text;
        console.log(
          `[STT Final] "${transcript}" (dur=${res.duration}s, rms=${res.rms}, ${res.ms}ms)`
        );
      } catch (err) {
        console.warn("[Skoven] Primary Faster-Whisper STT failed, trying fallback:", err);
        try {
          transcript = await fallbackStt.transcribe(audio);
        } catch (err2) {
          const error = err2 instanceof Error ? err2.message : String(err2);
          send({
            type: "agent_error",
            stage: "understand",
            message: `Speech transcription failed: ${error}`,
          });
          send({
            type: "speech",
            text: "I couldn't transcribe that audio. Please try again.",
            priority: "high",
          });
          console.error("[Skoven] STT error:", error);
          return;
        }
      }

      if (!transcript.trim()) {
        // Silent or accidental tap — return orb to idle quietly without an empty turn
        send({
          type: "orb_state",
          state: "idle",
          statusText: "Ready",
        });
        return;
      }

      await processTranscript(transcript, session, send, llm);
    }
    return;
  }

  // ── Pre-transcribed text (passthrough mode / desktop testing) ──────────

  if (msg.type === "transcript") {
    await processTranscript(msg.text, session, send, llm);
    return;
  }
}

// ── Transcript pipeline ───────────────────────────────────────────────────

async function processTranscript(
  transcript: string,
  session: Session,
  send: (msg: HostMessage) => void,
  _llm: LLMClient
): Promise<void> {
  if (!session.orchestrator || !session.projectContext) return;

  // Echo transcript to Quest
  send({ type: "transcript_ack", text: transcript });

  // Update conversation history
  session.conversationHistory.push({ role: "developer", content: transcript });
  if (session.conversationHistory.length > 20) {
    session.conversationHistory = session.conversationHistory.slice(-20);
  }

  // Refresh project context with latest git state + history
  const [branch, recentCommits] = await Promise.all([
    session.git!.getCurrentBranch(),
    session.git!.getRecentCommits(3),
  ]);

  session.projectContext = {
    ...session.projectContext,
    branch,
    recentCommits,
    conversationHistory: session.conversationHistory,
  };

  session.orchestrator.updateContext(session.projectContext);
  await session.orchestrator.processTranscript(transcript);
}

// ── Workspace/session command handler ─────────────────────────────────────

function handleCommand(
  action: string,
  payload: Record<string, string>,
  session: Session,
  send: (msg: HostMessage) => void
): void {
  switch (action) {
    case "stop":
      session.orchestrator?.stop();
      break;

    case "save_session":
      send({
        type: "session_state",
        projectName: session.projectContext?.projectName ?? "",
        branch: session.projectContext?.branch ?? "",
        activeTasks: [],
        panelLayout: { panels: [] },
        environment: "void",
      });
      send({ type: "speech", text: "Session saved.", priority: "normal" });
      break;

    case "switch_branch":
      if (payload["branch"] && session.git) {
        session.git
          .switchBranch(payload["branch"])
          .then(() => {
            send({
              type: "speech",
              text: `Switched to branch ${payload["branch"]}.`,
              priority: "normal",
            });
          })
          .catch((err: Error) => {
            send({
              type: "speech",
              text: `Failed to switch branch: ${err.message}`,
              priority: "high",
            });
          });
      }
      break;

    case "run_shell":
      if (payload["command"] && session.orchestrator) {
        void session.orchestrator.tools.runCommand(payload["command"]);
      }
      break;

    default:
      console.log(`[Skoven] Workspace command: ${action}`, payload);
      break;
  }
}
