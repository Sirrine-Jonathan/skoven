/**
 * Skoven Wire Protocol
 *
 * All messages exchanged between the Quest app and the companion app
 * over the WebSocket connection are typed here.
 *
 * Quest → Companion: QuestMessage
 * Companion → Quest: HostMessage
 */

// ── Quest → Companion ────────────────────────────────────────────────────────

export type QuestMessage =
  | QuestHandshake
  | QuestAudioChunk
  | QuestTranscript
  | QuestApproval
  | QuestAnswerQuestion
  | QuestUpdateSettings
  | QuestCommand
  | QuestStop;

/** First message after connection. Identifies the device and requests a project. */
export interface QuestHandshake {
  type: "handshake";
  deviceId: string;
  projectPath?: string; // optional override; host uses default if absent
}

/** Raw PCM or WAV audio chunk (16 kHz, mono, 16-bit little-endian, base64-encoded). */
export interface QuestAudioChunk {
  type: "audio_chunk";
  data: string; // base64
  isFinal: boolean; // true on PTT release — triggers final STT & turn
  isPartial?: boolean; // true during 500ms live streaming while holding 'A'
}

/**
 * Pre-transcribed text from the Quest (used when Quest-side STT is active,
 * or for desktop testing via the passthrough STT backend).
 */
export interface QuestTranscript {
  type: "transcript";
  text: string;
}

/** Developer approves or rejects the current pipeline pause point. */
export interface QuestApproval {
  type: "approval";
  decision: "approve" | "reject";
  comment?: string; // spoken revision comment on reject
}

/** User reply to an interactive `ask_question` prompt card. */
export interface QuestAnswerQuestion {
  type: "answer_question";
  questionId: string;
  selectedOption: string;
}

/** Updates LLM & voice settings from the Wrist/Hand Menu. */
export interface QuestUpdateSettings {
  type: "update_settings";
  provider?: string;
  model?: string;
  thinkingEffort?: number;
  voiceSpeed?: number;
  voice?: string;
}

/** Explicit workspace / session commands that bypass the agent pipeline. */
export interface QuestCommand {
  type: "command";
  action:
    | "stop"
    | "save_session"
    | "end_session"
    | "show_panel"
    | "hide_panel"
    | "switch_environment"
    | "open_project"
    | "switch_branch"
    | "run_shell";
  payload?: Record<string, string>;
}

/** Hard stop — halt all agent execution immediately. */
export interface QuestStop {
  type: "stop";
}

// ── Companion → Quest ────────────────────────────────────────────────────────

export type HostMessage =
  | HostHandshakeAck
  | HostPartialTranscript
  | HostTranscriptAck
  | HostOrbState
  | HostAgentUpdate
  | HostPlanReady
  | HostDiffReady
  | HostVerifyResult
  | HostCommitReady
  | HostPrReady
  | HostAgentComplete
  | HostAgentError
  | HostSessionState
  | HostSpeech
  | HostPresentDocument
  | HostAskQuestion
  | HostSubAgentSpawn
  | HostSubAgentUpdate
  | HostSubAgentDismiss
  | HostLogStream
  | HostSettingsAck;

/** Acknowledges the handshake and provides initial project context. */
export interface HostHandshakeAck {
  type: "handshake_ack";
  projectName: string;
  projectPath: string;
  branch: string;
  recentCommits: CommitSummary[];
  status: "connected" | "no_project";
}

/** Real-time live speech-to-text partial transcript streamed while holding 'A'. */
export interface HostPartialTranscript {
  type: "partial_transcript";
  text: string;
}

/** Echoes the recognized final transcript back to the Quest for display. */
export interface HostTranscriptAck {
  type: "transcript_ack";
  text: string;
}

/** Drives the Central 3D Agent Orb state and status text. */
export interface HostOrbState {
  type: "orb_state";
  state: "idle" | "listening" | "thinking" | "executing_tools" | "speaking";
  statusText?: string;
}

/** Live progress update as a pipeline stage runs. */
export interface HostAgentUpdate {
  type: "agent_update";
  stage: PipelineStage;
  status: "running" | "paused" | "complete" | "failed";
  message: string; // human-readable log line
  timestamp: number; // ms since epoch
}

/** Plan ready — waiting for developer approval before implement. */
export interface HostPlanReady {
  type: "plan_ready";
  task: string;
  steps: PlanStep[];
  affectedFiles: string[];
  estimatedScope: "small" | "medium" | "large";
  awaitingApproval: true;
}

/** Implement complete — diff ready for review. */
export interface HostDiffReady {
  type: "diff_ready";
  diff: FileDiff[];
  summary: string; // AI-generated summary of what changed
  awaitingApproval: boolean; // false if implement pause is 'never'
}

/** Verify complete — test/lint results. */
export interface HostVerifyResult {
  type: "verify_result";
  passed: boolean;
  results: VerifyStepResult[];
  awaitingApproval: boolean; // true if pause is 'on_failure' and tests failed
}

/** Commit ready — waiting for approval of commit message. */
export interface HostCommitReady {
  type: "commit_ready";
  message: string;
  branch: string;
  filesChanged: number;
  awaitingApproval: true;
}

/** PR opened/updated. */
export interface HostPrReady {
  type: "pr_ready";
  url: string;
  title: string;
  body: string;
  awaitingApproval: boolean;
}

/** Full pipeline complete. */
export interface HostAgentComplete {
  type: "agent_complete";
  summary: string;
}

/** Unrecoverable agent error. */
export interface HostAgentError {
  type: "agent_error";
  stage: PipelineStage;
  message: string;
  suggestion?: string;
}

/** Full workspace/session state snapshot (sent on connect and on save). */
export interface HostSessionState {
  type: "session_state";
  projectName: string;
  branch: string;
  activeTasks: TaskSummary[];
  panelLayout: PanelLayout;
  environment: WorkspaceEnvironment;
}

/** AI speech for the Quest to play via Kokoro TTS audio stream. */
export interface HostSpeech {
  type: "speech";
  text: string;
  priority: "normal" | "high"; // high interrupts current speech
  audioUrl?: string; // e.g. "/api/audio/speech-123.wav"
}

/** 1. Spawning interactive planning documents in 3D space. */
export interface HostPresentDocument {
  type: "present_document";
  docId: string;
  title: string;
  markdown: string;
}

/** 2. Interactive questions with clickable UI buttons. */
export interface HostAskQuestion {
  type: "ask_question";
  questionId: string;
  prompt: string;
  options: string[]; // e.g. ["Approve", "Revise", "Cancel"]
}

/** 4. Sub-agent lifecycle — spawn helper orb. */
export interface HostSubAgentSpawn {
  type: "subagent_spawn";
  agentId: string;
  name: string;
  role: string;
  task?: string;
}

/** Sub-agent lifecycle — update status badge and thought bubble. */
export interface HostSubAgentUpdate {
  type: "subagent_update";
  agentId: string;
  statusText: string;
  thoughtText?: string;
  state: "thinking" | "executing" | "complete" | "failed";
}

/** Sub-agent lifecycle — merge back into main orb and dismiss. */
export interface HostSubAgentDismiss {
  type: "subagent_dismiss";
  agentId: string;
}

/** 5. Terminal log forwarding — live stdout/stderr stream. */
export interface HostLogStream {
  type: "log_stream";
  stream: "stdout" | "stderr";
  text: string;
}

/** Settings confirmation sent back to Quest. */
export interface HostSettingsAck {
  type: "settings_ack";
  provider: string;
  model: string;
  thinkingEffort: number;
  voiceSpeed: number;
}

// ── Shared sub-types ─────────────────────────────────────────────────────────

export type PipelineStage =
  | "understand"
  | "plan"
  | "implement"
  | "verify"
  | "commit"
  | "pr"
  | "monitor";

export interface CommitSummary {
  hash: string;
  message: string;
  author: string;
  date: string;
}

export interface PlanStep {
  index: number;
  description: string;
  file?: string;
}

export interface FileDiff {
  path: string;
  status: "added" | "modified" | "deleted";
  /** Unified diff text (the patch). Syntax-highlighted on the Quest side. */
  patch: string;
  additions: number;
  deletions: number;
}

export interface VerifyStepResult {
  command: string;
  exitCode: number;
  output: string; // trimmed stdout + stderr
  passed: boolean;
}

export interface TaskSummary {
  id: string;
  description: string;
  stage: PipelineStage;
  status: "running" | "paused" | "complete" | "failed";
}

export type WorkspaceEnvironment = "void" | "studio" | "exterior";

export interface PanelLayout {
  panels: PanelState[];
}

export interface PanelState {
  id: "chat" | "diff" | "taskboard" | "agentlog" | "terminal";
  visible: boolean;
  position: { x: number; y: number; z: number };
  rotation: { x: number; y: number; z: number; w: number };
  scale: { x: number; y: number; z: number };
}
