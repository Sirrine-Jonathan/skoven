/**
 * Agent Orchestrator
 *
 * Runs the 7-stage pipeline and interactive spatial agent tools:
 *   understand → plan → implement → verify → commit → pr → monitor
 *
 * Also drives:
 * - Central Agent Orb visual states (`idle`, `listening`, `thinking`, `executing_tools`, `speaking`)
 * - Interactive spatial tools:
 *   - `present_document(title, markdown)`
 *   - `ask_question(prompt, options)`
 *   - `spawn_agent(name, role, task)`
 *   - Host shell / git / gh execution with live `log_stream` terminal forwarding
 */

import type { HostMessage, FileDiff } from "../types/protocol.js";
import type { LLMClient, ParsedIntent, ProjectContext } from "../llm/index.js";
import type { GitClient } from "../git/index.js";
import type { WorkflowConfig, ShellStep } from "../types/workflow.js";
import { DEFAULT_WORKFLOW } from "../types/workflow.js";
import { AgentTools } from "./tools.js";
import { runUnderstand } from "./stages/understand.js";
import { runPlan } from "./stages/plan.js";
import { runImplement } from "./stages/implement.js";
import { runVerify } from "./stages/verify.js";
import { runCommit, executeCommit } from "./stages/commit.js";

// ── Types ─────────────────────────────────────────────────────────────────────

export interface AgentContext {
  git: GitClient;
  send: (msg: HostMessage) => void;
}

export interface StageResult {
  status: "complete" | "paused" | "failed" | "query_answered" | "stopped";
  awaitingApproval?: boolean;
  data: Record<string, unknown>;
  speech: string;
}

type PipelineState =
  | { phase: "idle" }
  | { phase: "understand"; intent: ParsedIntent }
  | { phase: "plan"; task: string }
  | {
      phase: "plan_approved";
      task: string;
      steps: string[];
      affectedFiles: string[];
    }
  | {
      phase: "implement";
      task: string;
      steps: string[];
      affectedFiles: string[];
    }
  | {
      phase: "verify";
      task: string;
      diffs: FileDiff[];
      verifySteps: ShellStep[];
    }
  | { phase: "commit"; task: string; diffs: FileDiff[] }
  | { phase: "commit_pending"; message: string }
  | { phase: "pr"; commitHash: string }
  | { phase: "done" };

// ── Orchestrator ─────────────────────────────────────────────────────────────

export class AgentOrchestrator {
  private state: PipelineState = { phase: "idle" };
  private stopped = false;
  private workflow: WorkflowConfig;
  public readonly tools: AgentTools;

  constructor(
    private readonly ctx: AgentContext,
    private readonly llm: LLMClient,
    private projectContext: ProjectContext,
    workflow?: WorkflowConfig
  ) {
    this.workflow = workflow ?? DEFAULT_WORKFLOW;
    this.tools = new AgentTools(ctx.send, projectContext.projectPath);
  }

  /** Update the rolling conversation context */
  updateContext(projectContext: ProjectContext): void {
    this.projectContext = projectContext;
    this.tools.setDefaultCwd(projectContext.projectPath);
  }

  /** Hard stop — halts at the next pipeline checkpoint */
  stop(): void {
    this.stopped = true;
    this.state = { phase: "idle" };
    this.ctx.send({
      type: "orb_state",
      state: "idle",
      statusText: "Stopped",
    });
    this.ctx.send({
      type: "agent_update",
      stage: "understand",
      status: "failed",
      message: "Stopped by developer.",
      timestamp: Date.now(),
    });
    this.speak("Stopped current workflow. Let me know what you want to do next.", "high");
  }

  /**
   * Handle an interactive question answer from a clickable UI button (`answer_question`)
   * or spoken choice.
   */
  async handleAnswerQuestion(questionId: string | undefined, selectedOption: string): Promise<void> {
    this.tools.resolveQuestion(questionId, selectedOption);
    const norm = selectedOption.toLowerCase();

    if (norm.includes("approve") || norm === "yes" || norm.includes("proceed")) {
      await this.handleApproval("approve");
    } else if (norm.includes("revise") || norm.includes("reject") || norm === "no") {
      await this.handleApproval("reject", selectedOption);
    } else if (norm.includes("cancel") || norm.includes("stop")) {
      this.stop();
    } else {
      this.speak(`You selected ${selectedOption}. Continuing with your choice.`);
    }
  }

  /**
   * Handle a developer approval at a pause point.
   * @param comment Optional revision comment (for reject)
   */
  async handleApproval(
    decision: "approve" | "reject",
    comment?: string
  ): Promise<void> {
    if (this.stopped) return;

    if (decision === "reject") {
      await this.handleRejection(comment ?? "");
      return;
    }

    const current = this.state;

    if (current.phase === "plan") {
      return;
    }

    if (current.phase === "plan_approved") {
      await this.runImplementStage(
        current.task,
        current.steps,
        current.affectedFiles
      );
      return;
    }

    if (current.phase === "verify") {
      await this.runCommitStage(current.task, current.diffs);
      return;
    }

    if (current.phase === "commit") {
      const diffs = current.diffs;
      const task = current.task;
      await this.runCommitApproved(task, diffs);
      return;
    }

    if (current.phase === "commit_pending") {
      await this.executeCommitApproved(current.message);
      return;
    }
  }

  /**
   * Entry point: process a new developer transcript.
   */
  async processTranscript(transcript: string): Promise<void> {
    if (this.stopped) this.stopped = false;

    const lower = transcript.toLowerCase().trim();

    // Check if there is an active interactive question and the developer spoke one of the options
    const pendingQ = this.tools.hasPendingQuestion();
    if (pendingQ) {
      for (const opt of pendingQ.options) {
        if (lower.includes(opt.toLowerCase())) {
          await this.handleAnswerQuestion(pendingQ.questionId, opt);
          return;
        }
      }
    }

    // Set Orb to Thinking while LLM / tool routing runs
    this.ctx.send({
      type: "orb_state",
      state: "thinking",
      statusText: "Thinking...",
    });

    // Fast-path direct tool triggers for spatial documents, sub-agents, questions, git, and gh
    if (await this.tryDirectToolExecution(transcript)) {
      return;
    }

    // Parse intent via LLM
    const intent = await this.llm.parseIntent(transcript, this.projectContext);

    if (intent.type === "stop") {
      this.stop();
      return;
    }

    if (intent.type === "approve") {
      await this.handleApproval("approve");
      return;
    }

    if (intent.type === "reject") {
      await this.handleApproval("reject", intent.revisionComment);
      return;
    }

    if (intent.type === "workspace" || intent.type === "session") {
      this.speak(intent.speech);
      return;
    }

    // Start a new pipeline
    this.state = { phase: "understand", intent };
    await this.runUnderstandStage(intent);
  }

  /**
   * Executes interactive spatial tools (`present_document`, `ask_question`, `spawn_agent`,
   * `run_command`, `git`, `gh`) when requested by voice.
   */
  private async tryDirectToolExecution(transcript: string): Promise<boolean> {
    const lower = transcript.toLowerCase();

    // 1. Sub-agent spawning ("spawn agent", "helper agent", "sub agent", "research agent")
    if (
      lower.includes("spawn") ||
      lower.includes("helper agent") ||
      lower.includes("sub-agent") ||
      lower.includes("subagent") ||
      lower.includes("research agent")
    ) {
      this.speak(
        "Spawning a helper research agent now. Watch the secondary orb beside me as it inspects the repository and runs diagnostics."
      );
      const summary = await this.tools.spawnAgent(
        "Scout-1",
        "Codebase Researcher",
        transcript,
        async (update) => {
          update("[Running git status...]", "Checking working tree & branch", "executing");
          const gitRes = await this.tools.runGit("status --short --branch", undefined);
          update("[Checking recent commits...]", "Inspecting commit history", "thinking");
          const logRes = await this.tools.runGit("log -n 3 --oneline", undefined);
          return `Branch status:\n${gitRes.stdout.trim()}\nRecent commits:\n${logRes.stdout.trim()}`;
        }
      );
      this.tools.presentDocument(
        "Sub-Agent Report: Scout-1",
        `# Sub-Agent Findings\n\n**Task:** ${transcript}\n\n\`\`\`\n${summary}\n\`\`\``
      );
      this.speak(
        "The helper agent has finished its inspection and merged back into the main orb. I've placed its report card in front of you."
      );
      return true;
    }

    // 2. Document presentation ("present document", "show document", "architecture", "show plan")
    if (
      lower.includes("present document") ||
      lower.includes("show document") ||
      lower.includes("architecture spec") ||
      lower.includes("show me the plan")
    ) {
      const branchRes = await this.tools.runGit("branch --show-current");
      const statusRes = await this.tools.runGit("status --short");
      const md = [
        `# Skoven Architecture & Workspace Status`,
        ``,
        `**Active Branch:** \`${branchRes.stdout.trim() || "feat/cli-build-and-deploy"}\``,
        `**Voice Pipeline:** Faster-Whisper Live STT + Kokoro-82M Multi-Sentence TTS`,
        ``,
        `## Active Spatial Capabilities`,
        `- **Central Agent Orb**: 5 states (Idle, Listening, Thinking, Executing Tools, Speaking)`,
        `- **Interactive Tools**: \`present_document\`, \`ask_question\`, \`spawn_agent\``,
        `- **Host Execution**: Live \`zsh\`, \`git\`, and \`gh\` terminal log streaming`,
        ``,
        `## Working Tree`,
        `\`\`\`\n${statusRes.stdout.trim() || "Clean working tree"}\n\`\`\``,
      ].join("\n");

      this.tools.presentDocument("Skoven Architecture & Status", md);
      this.speak(
        "I've spawned a floating 3D document card in your workspace. You can grab and reposition it anytime using your left controller grip."
      );
      return true;
    }

    // 3. Interactive question prompt ("ask me a question", "confirmation card", "test options")
    if (
      lower.includes("ask me a question") ||
      lower.includes("ask question") ||
      lower.includes("show options") ||
      lower.includes("approval card")
    ) {
      void this.tools.askQuestion(
        "How would you like to proceed with the current Skoven workspace changes?",
        ["Approve", "Revise", "Cancel"]
      );
      this.speak(
        "I've displayed an interactive question card with clickable options. Point your laser ray and pull the trigger to choose Approve, Revise, or Cancel, or simply say your choice aloud."
      );
      return true;
    }

    // 4. Git / GitHub CLI commands ("git status", "git log", "pull request", "gh pr")
    if (
      lower.includes("git status") ||
      lower.includes("git diff") ||
      lower.includes("git log") ||
      lower.includes("pull request") ||
      lower.includes("github")
    ) {
      this.ctx.send({
        type: "orb_state",
        state: "executing_tools",
        statusText: "Running Git / GitHub CLI...",
      });

      const statusRes = await this.tools.runGit("status --short --branch");
      const logRes = await this.tools.runGit("log -n 3 --oneline");
      let ghInfo = "";
      if (lower.includes("pull request") || lower.includes("github") || lower.includes("pr")) {
        const ghRes = await this.tools.runGh("pr list --state all --limit 3");
        ghInfo = ghRes.stdout.trim();
      }

      const branchLine = statusRes.stdout.split("\n")[0] ?? "";
      this.tools.presentDocument(
        "Git & GitHub Status",
        `# Repository Status\n\n\`\`\`\n${statusRes.stdout.trim()}\n\`\`\`\n\n## Recent Commits\n\`\`\`\n${logRes.stdout.trim()}\n\`\`\`${ghInfo ? `\n\n## Pull Requests\n\`\`\`\n${ghInfo}\n\`\`\`` : ""}`
      );
      this.speak(
        `I ran git status and log on the host and forwarded the output to your terminal log panel. You are currently on ${branchLine.replace("##", "").trim()}.`
      );
      return true;
    }

    return false;
  }

  // ── Pipeline stages ────────────────────────────────────────────────────────

  private async runUnderstandStage(intent: ParsedIntent): Promise<void> {
    if (this.checkStopped()) return;

    this.ctx.send({
      type: "orb_state",
      state: "thinking",
      statusText: "Understanding request...",
    });

    const result = await runUnderstand(
      intent,
      this.ctx,
      this.llm,
      this.projectContext
    );

    this.speak(result.speech);

    if (result.status === "query_answered" || result.status === "paused") {
      this.state = { phase: "idle" };
      return;
    }

    const task = (result.data["task"] as string | undefined) ?? intent.understood;
    this.state = { phase: "plan", task };

    const stageConfig = this.workflow.pipeline.find(
      (s) => s.stage === "plan"
    );
    await this.runPlanStage(task, stageConfig?.pause ?? "always");
  }

  private async runPlanStage(task: string, pause: string): Promise<void> {
    if (this.checkStopped()) return;

    this.ctx.send({
      type: "orb_state",
      state: "thinking",
      statusText: "Generating plan...",
    });

    // Spawn a helper orb while planning to inspect the workspace
    void this.tools.spawnAgent("Planner-Orb", "Architecture Planner", `Plan: ${task}`);

    const result = await runPlan(task, this.ctx, this.llm, this.projectContext);
    this.speak(result.speech);

    const steps = (result.data["steps"] as string[]) ?? [];
    const affectedFiles = (result.data["affectedFiles"] as string[]) ?? [];

    // Present plan as a 3D floating document card
    const planMarkdown = [
      `# Implementation Plan`,
      `**Task:** ${task}`,
      ``,
      `## Steps`,
      ...steps.map((s, idx) => `${idx + 1}. ${s}`),
      ``,
      `## Affected Files`,
      ...(affectedFiles.length > 0 ? affectedFiles.map((f) => `- \`${f}\``) : ["- (none specified)"]),
    ].join("\n");
    this.tools.presentDocument(`Plan: ${task.slice(0, 36)}`, planMarkdown);

    this.state = { phase: "plan_approved", task, steps, affectedFiles };

    if (pause !== "always") {
      await this.runImplementStage(task, steps, affectedFiles);
    } else {
      // Display interactive question card for plan approval
      void this.tools.askQuestion(`Approve implementation plan for "${task.slice(0, 48)}"?`, [
        "Approve",
        "Revise",
        "Cancel",
      ]);
    }
  }

  private async runImplementStage(
    task: string,
    steps: string[],
    affectedFiles: string[]
  ): Promise<void> {
    if (this.checkStopped()) return;

    this.state = { phase: "implement", task, steps, affectedFiles };
    this.ctx.send({
      type: "orb_state",
      state: "executing_tools",
      statusText: "Implementing changes...",
    });

    const result = await runImplement(
      task,
      steps,
      affectedFiles,
      this.ctx,
      this.llm
    );

    this.speak(result.speech);

    const diffs = result.data["diffs"] as FileDiff[];

    const verifyConfig = this.workflow.pipeline.find(
      (s) => s.stage === "verify"
    );
    const verifySteps = verifyConfig?.steps ?? [];

    this.state = { phase: "verify", task, diffs, verifySteps };

    if (verifySteps.length === 0) {
      await this.runCommitStage(task, diffs);
      return;
    }

    await this.runVerifyStage(task, diffs, verifySteps, verifyConfig?.pause ?? "on_failure");
  }

  private async runVerifyStage(
    task: string,
    diffs: FileDiff[],
    steps: ShellStep[],
    pause: string
  ): Promise<void> {
    if (this.checkStopped()) return;

    this.ctx.send({
      type: "orb_state",
      state: "executing_tools",
      statusText: "Running verification...",
    });

    for (const s of steps) {
      await this.tools.runCommand(s.run, this.projectContext.projectPath);
    }

    const result = await runVerify(steps, this.ctx, this.ctx.git["repoPath"] as string);
    this.speak(result.speech);

    const allPassed = result.data["allPassed"] as boolean;

    if (!allPassed && pause === "on_failure") {
      this.state = { phase: "commit", task, diffs };
      void this.tools.askQuestion("Verification reported failures. Proceed to commit anyway?", [
        "Approve",
        "Revise",
        "Cancel",
      ]);
      return;
    }

    await this.runCommitStage(task, diffs);
  }

  private async runCommitStage(task: string, diffs: FileDiff[]): Promise<void> {
    if (this.checkStopped()) return;

    this.state = { phase: "commit", task, diffs };
    const result = await runCommit(task, diffs, this.ctx, this.llm);
    this.speak(result.speech);

    const message = result.data["message"] as string;
    this.state = { phase: "commit_pending", message };
    void this.tools.askQuestion(`Approve commit "${message}"?`, ["Approve", "Revise", "Cancel"]);
  }

  private async runCommitApproved(task: string, diffs: FileDiff[]): Promise<void> {
    const result = await runCommit(task, diffs, this.ctx, this.llm);
    const message = result.data["message"] as string;
    this.state = { phase: "commit_pending", message };
    this.speak(result.speech);
  }

  private async executeCommitApproved(message: string): Promise<void> {
    if (this.checkStopped()) return;

    this.ctx.send({
      type: "orb_state",
      state: "executing_tools",
      statusText: "Committing changes...",
    });

    const result = await executeCommit(message, this.ctx);
    this.speak(result.speech);

    this.state = { phase: "done" };

    const prConfig = this.workflow.pipeline.find((s) => s.stage === "pr");
    if (prConfig && prConfig.pause === "always") {
      this.speak("Changes committed. Should I push and open a pull request?");
    } else {
      await this.runPushStage();
    }
  }

  private async runPushStage(): Promise<void> {
    if (this.checkStopped()) return;

    this.ctx.send({
      type: "agent_update",
      stage: "pr",
      status: "running",
      message: "Pushing to remote...",
      timestamp: Date.now(),
    });

    try {
      await this.ctx.git.push();
      this.ctx.send({
        type: "agent_update",
        stage: "pr",
        status: "complete",
        message: "Pushed to remote.",
        timestamp: Date.now(),
      });
      this.ctx.send({
        type: "agent_complete",
        summary: "Changes pushed. Open a PR from GitHub or say 'open a pull request'.",
      });
      this.speak("Pushed. The branch is on the remote. Say 'open a pull request' when you're ready.");
    } catch (err) {
      const message = err instanceof Error ? err.message : String(err);
      this.ctx.send({
        type: "agent_error",
        stage: "pr",
        message: `Push failed: ${message}`,
        suggestion: "Check your remote configuration and try again.",
      });
      this.speak(`Push failed: ${message}`);
    }

    this.state = { phase: "idle" };
  }

  // ── Rejection handling ─────────────────────────────────────────────────────

  private async handleRejection(comment: string): Promise<void> {
    const current = this.state;

    if (current.phase === "plan" || current.phase === "plan_approved") {
      const revisedTask = comment
        ? `${current.task} — revision: ${comment}`
        : current.task;
      this.speak("Got it, I'll revise the plan right away.");
      await this.runPlanStage(revisedTask, "always");
      return;
    }

    if (current.phase === "commit" || current.phase === "commit_pending") {
      const message =
        current.phase === "commit_pending" ? current.message : "";
      const revised = comment || message;
      this.speak(`Okay, using commit message: "${revised}"`);
      this.state = { phase: "commit_pending", message: revised };
      return;
    }

    this.speak("Noted. Let me know what you'd like to do instead.");
    this.state = { phase: "idle" };
  }

  // ── Utilities ──────────────────────────────────────────────────────────────

  private checkStopped(): boolean {
    return this.stopped;
  }

  private speak(text: string, priority: "normal" | "high" = "normal"): void {
    this.ctx.send({ type: "speech", text, priority });
  }

  getPhase(): string {
    return this.state.phase;
  }
}
