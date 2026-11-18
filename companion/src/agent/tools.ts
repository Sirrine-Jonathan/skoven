/**
 * Interactive Agent Tools & Host Tool Execution for Skoven
 *
 * Implements:
 * 1. `present_document(title, markdown)` — Spawns a floating 3D card in VR/AR.
 * 2. `ask_question(prompt, options)` — Spawns interactive clickable button cards and awaits selection.
 * 3. `spawn_agent(name, role, task)` — Spawns a secondary helper orb with status badge & thought bubble,
 *    executes work, and merges back into the main orb upon completion.
 * 4. Host tool execution:
 *    - `run_command(command, cwd?)` — Full shell execution (zsh/bash) with live `log_stream` forwarding.
 *    - `git_command(args, cwd?)` — Git operations with live `log_stream` forwarding.
 *    - `gh_command(args, cwd?)` — GitHub CLI (`gh`) integration with live `log_stream` forwarding.
 *    - `read_file`, `write_file`, `edit_file` — File system tools.
 */

import { spawn } from "child_process";
import fs from "fs";
import path from "path";
import type { HostMessage } from "../types/protocol.js";

export interface ShellExecutionResult {
  exitCode: number;
  stdout: string;
  stderr: string;
}

export class AgentTools {
  private docCounter = 0;
  private questionCounter = 0;
  private agentCounter = 0;
  private pendingQuestions = new Map<
    string,
    {
      prompt: string;
      options: string[];
      resolve: (selected: string) => void;
    }
  >();

  constructor(
    private readonly send: (msg: HostMessage) => void,
    private defaultCwd: string
  ) {}

  setDefaultCwd(cwd: string): void {
    this.defaultCwd = cwd;
  }

  /**
   * 1. `present_document(title, markdown)`:
   * Spawns a floating 3D card in the user's workspace presenting plans, diffs, or architecture specs.
   */
  presentDocument(title: string, markdown: string): string {
    const docId = `doc-${Date.now()}-${++this.docCounter}`;
    this.send({
      type: "present_document",
      docId,
      title,
      markdown,
    });
    this.streamLog("stdout", `[Tool: present_document] Spawned 3D card "${title}" (${docId})\n`);
    return docId;
  }

  /**
   * 2. `ask_question(prompt, options)`:
   * Displays an interactive clickable button card (e.g. ["Approve", "Revise", "Cancel"])
   * selectable via laser ray or voice.
   */
  askQuestion(prompt: string, options: string[] = ["Approve", "Revise", "Cancel"]): Promise<string> {
    const questionId = `q-${Date.now()}-${++this.questionCounter}`;
    const validOptions = options.length > 0 ? options : ["Approve", "Revise", "Cancel"];

    this.send({
      type: "ask_question",
      questionId,
      prompt,
      options: validOptions,
    });
    this.streamLog(
      "stdout",
      `[Tool: ask_question] Prompt: "${prompt}" | Options: [${validOptions.join(", ")}]\n`
    );

    return new Promise<string>((resolve) => {
      this.pendingQuestions.set(questionId, {
        prompt,
        options: validOptions,
        resolve,
      });
    });
  }

  /**
   * Resolves a pending `ask_question` when the user clicks a button or speaks an option.
   */
  resolveQuestion(questionId: string | undefined, selectedOption: string): boolean {
    if (questionId && this.pendingQuestions.has(questionId)) {
      const q = this.pendingQuestions.get(questionId)!;
      this.pendingQuestions.delete(questionId);
      this.streamLog("stdout", `[Question Answered] ${q.prompt} -> "${selectedOption}"\n`);
      q.resolve(selectedOption);
      return true;
    }

    // If no questionId specified (e.g. answered via voice), resolve the latest pending question
    const entries = Array.from(this.pendingQuestions.entries());
    if (entries.length > 0) {
      const [latestId, latestQ] = entries[entries.length - 1]!;
      this.pendingQuestions.delete(latestId);
      this.streamLog("stdout", `[Question Answered by Voice] ${latestQ.prompt} -> "${selectedOption}"\n`);
      latestQ.resolve(selectedOption);
      return true;
    }
    return false;
  }

  hasPendingQuestion(): { questionId: string; prompt: string; options: string[] } | null {
    const entries = Array.from(this.pendingQuestions.entries());
    if (entries.length === 0) return null;
    const [questionId, q] = entries[entries.length - 1]!;
    return { questionId, prompt: q.prompt, options: q.options };
  }

  /**
   * 3. `spawn_agent(name, role, task)`:
   * Spawns a secondary helper orb next to the main orchestrator orb, updates its
   * status badge and thought bubble as it executes, and merges it back upon completion.
   */
  async spawnAgent(
    name: string,
    role: string,
    task: string,
    workFn?: (update: (statusText: string, thoughtText?: string, state?: "thinking" | "executing" | "complete" | "failed") => void) => Promise<string>
  ): Promise<string> {
    const agentId = `subagent-${Date.now()}-${++this.agentCounter}`;

    this.send({
      type: "subagent_spawn",
      agentId,
      name,
      role,
      task,
    });
    this.streamLog("stdout", `[Tool: spawn_agent] Spawned helper orb "${name}" (${role}): ${task}\n`);

    const update = (
      statusText: string,
      thoughtText?: string,
      state: "thinking" | "executing" | "complete" | "failed" = "executing"
    ) => {
      this.send({
        type: "subagent_update",
        agentId,
        statusText,
        thoughtText,
        state,
      });
    };

    update(`[Starting: ${task.slice(0, 48)}]`, `Analyzing ${role} requirements...`, "thinking");

    let summary = `Completed ${task}`;
    try {
      if (workFn) {
        summary = await workFn(update);
      } else {
        await sleep(700);
        update(`[Scanning workspace...]`, `Checking repository state for ${name}`, "executing");
        const statusRes = await this.runCommand("git status --short --branch", this.defaultCwd, false);
        await sleep(800);
        summary = statusRes.stdout.trim() || `Sub-agent ${name} finished task: ${task}`;
      }

      update(`[Complete]`, summary.slice(0, 80), "complete");
      await sleep(1200); // Allow user to see completion before helper orb glides/merges back
    } catch (err) {
      const msg = err instanceof Error ? err.message : String(err);
      update(`[Failed: ${msg.slice(0, 40)}]`, msg, "failed");
      await sleep(1200);
    } finally {
      this.send({
        type: "subagent_dismiss",
        agentId,
      });
      this.streamLog("stdout", `[Tool: spawn_agent] Helper orb "${name}" merged back into main orb.\n`);
    }

    return summary;
  }

  /**
   * 4a. Full shell execution (zsh/bash) with live `log_stream` stdout/stderr forwarding.
   */
  async runCommand(
    command: string,
    cwd?: string,
    updateOrbState = true
  ): Promise<ShellExecutionResult> {
    const workDir = cwd || this.defaultCwd || process.cwd();
    const shell = process.env["SHELL"] || "/bin/zsh";

    if (updateOrbState) {
      this.send({
        type: "orb_state",
        state: "executing_tools",
        statusText: `Running: ${command.slice(0, 45)}`,
      });
    }

    this.streamLog("stdout", `$ ${command}\n`);

    return new Promise<ShellExecutionResult>((resolve) => {
      const child = spawn(shell, ["-c", command], {
        cwd: fs.existsSync(workDir) ? workDir : process.cwd(),
        env: process.env,
      });

      let stdout = "";
      let stderr = "";

      child.stdout.on("data", (data: Buffer) => {
        const text = data.toString();
        stdout += text;
        this.streamLog("stdout", text);
      });

      child.stderr.on("data", (data: Buffer) => {
        const text = data.toString();
        stderr += text;
        this.streamLog("stderr", text);
      });

      child.on("error", (err) => {
        const msg = `${err.message}\n`;
        stderr += msg;
        this.streamLog("stderr", msg);
        resolve({ exitCode: 1, stdout, stderr });
      });

      child.on("close", (code) => {
        resolve({
          exitCode: code ?? 0,
          stdout,
          stderr,
        });
      });
    });
  }

  /**
   * 4b. Git operations helper (`git <args>`) with live log forwarding.
   */
  async runGit(args: string, cwd?: string): Promise<ShellExecutionResult> {
    return this.runCommand(`git ${args}`, cwd);
  }

  /**
   * 4c. GitHub CLI integration (`gh <args>`) with live log forwarding.
   */
  async runGh(args: string, cwd?: string): Promise<ShellExecutionResult> {
    return this.runCommand(`gh ${args}`, cwd);
  }

  /**
   * 4d. File system operations (`read_file`, `write_file`, `edit_file`).
   */
  readFile(filePath: string): string {
    const resolved = path.isAbsolute(filePath)
      ? filePath
      : path.join(this.defaultCwd, filePath);
    this.streamLog("stdout", `[Tool: read_file] ${resolved}\n`);
    return fs.readFileSync(resolved, "utf-8");
  }

  writeFile(filePath: string, content: string): void {
    const resolved = path.isAbsolute(filePath)
      ? filePath
      : path.join(this.defaultCwd, filePath);
    fs.mkdirSync(path.dirname(resolved), { recursive: true });
    fs.writeFileSync(resolved, content, "utf-8");
    this.streamLog("stdout", `[Tool: write_file] Wrote ${content.length} bytes to ${resolved}\n`);
  }

  editFile(filePath: string, target: string, replacement: string): boolean {
    const resolved = path.isAbsolute(filePath)
      ? filePath
      : path.join(this.defaultCwd, filePath);
    const current = fs.readFileSync(resolved, "utf-8");
    if (!current.includes(target)) {
      this.streamLog("stderr", `[Tool: edit_file] Target not found in ${resolved}\n`);
      return false;
    }
    const updated = current.replace(target, replacement);
    fs.writeFileSync(resolved, updated, "utf-8");
    this.streamLog("stdout", `[Tool: edit_file] Updated ${resolved}\n`);
    return true;
  }

  streamLog(stream: "stdout" | "stderr", text: string): void {
    this.send({
      type: "log_stream",
      stream,
      text,
    });
  }
}

function sleep(ms: number): Promise<void> {
  return new Promise((r) => setTimeout(r, ms));
}
