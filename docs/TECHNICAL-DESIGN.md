# Skoven — Technical Design

_Pipeline stage: 3 — Define the product_
_Last updated: 2026-10-31_
_Status: Draft — architecture pending prototype validation_

---

## Platform and engine

| Decision | Choice | Status |
|---|---|---|
| Target hardware | Meta Quest 3 (primary), Quest 2 (secondary) | Decided |
| Engine | Unity 6 LTS | Recommended — confirm at Stage 5 |
| XR backend | OpenXR via Meta XR SDK (All-in-One) | Recommended — confirm at Stage 5 |
| Render pipeline | Universal Render Pipeline (URP) | Recommended for Quest performance |
| Passthrough | Supported (Quest 3 color passthrough AR + immersive VR modes) | Decided |

Skoven supports both color passthrough AR (working with your physical desk, keyboard, and room visible) and purpose-built immersive VR environments. In AR mode, the central Agent Orb, documents, and tool menus float seamlessly in your real-world space.

---

## System architecture overview

Skoven is a **two-process system**: the Quest app is the interface layer, and a host process (companion app or cloud environment) is the compute layer. Agents, LLM calls, and code execution happen on the host. The Quest streams voice input to the host and receives structured UI updates in return.

```
┌─────────────────────────────────────┐     ┌──────────────────────────────────────────┐
│         Meta Quest 3 (UI layer)     │     │       Host (compute layer)               │
│                                     │     │                                          │
│  Mic → VAD → STT                    │────▶│  Voice intent parser (LLM)              │
│  Spatial UI (panels, environments)  │◀────│  Agent orchestrator                     │
│  Voice confirmation + transcripts   │     │  Code execution sandbox                 │
│  Session state / workspace layout   │     │  Git operations                         │
│                                     │     │  LLM API calls (OpenAI / Anthropic)     │
│  Unity 6 / Meta XR SDK / OpenXR     │     │  File system access                     │
└─────────────────────────────────────┘     └──────────────────────────────────────────┘
         WebSocket / local network                  macOS / Windows companion app
                                                    OR cloud dev environment
```

This architecture keeps the Quest doing what it's good at (rendering, voice capture, spatial UI) and offloads everything compute-intensive to hardware that can handle it. It also means the agent layer can be iterated without a Unity rebuild.

---

## Voice pipeline

```
Quest built-in mic (Hold 'A' button)
  → Audio chime on press (`chime_start.wav`)
  → In-flight samples polled every ~500ms → Host Faster-Whisper
  → Live partial transcript streamed directly into Quest subtitle box
  → Release 'A' button → 140ms trailing padding flushed
  → Audio chime on release (`chime_stop.wav`) [anti-bounce drop if <450ms]
  → Host agent execution (LLM reasoning, shell tools, file edits)
  → Host Kokoro TTS generates full multi-sentence audio (single RIFF WAV)
  → Quest plays spoken response via AudioSource + updates subtitles & agent orb
```

### Microphone capture & Push-to-Talk

- **Primary Input**: Hold **'A' Button** (`CommonUsages.primaryButton` on Right Controller).
- **Audio Chimes**: Instant auditory feedback:
  - `chime_start.wav` on 'A' press (indicates mic opened).
  - `chime_stop.wav` on 'A' release (indicates recording concluded).
  - `chime_error.wav` on network error, mic failure, or STT rejection.
- **Audio Padding**: 140ms trailing buffer captured after 'A' release before stopping the microphone to prevent clipping the final phonemes of a sentence.
- **Anti-Bounce & Silence Gating**: Any recording under 450ms (accidental taps or speech dismissals) or with peak RMS < 0.015 is dropped silently without sending an empty turn to the agent.

### Speech-to-Text (STT)

- **Architecture**: **Host-side Faster-Whisper** (`faster-whisper-tiny` or `base` running on Mac CPU/MPS).
- **Real-Time Live Streaming**: During recording, Unity polls available samples every ~500ms, encodes a partial WAV in memory, and posts to `/api/stt` (or streams over WebSocket). The Quest subtitle box displays `[You]: <words...>` in real time as the developer speaks.
- **Why Host-side**: Running Whisper directly on Quest 3 competes with XR rendering for GPU/NPU compute, risking frame drops below the required 72 fps target.

### Text-to-Speech (TTS)

- **Architecture**: **Host-side Kokoro-82M TTS**.
- **Horizon OS Constraint**: Meta Horizon OS does not have Google Mobile Services (GMS) or the Android TTS engine. Native Android `TextToSpeech` calls fail on Quest.
- **Multi-Sentence WAV Synthesis**: Kokoro splits responses into sentences. To prevent audio clipping where Unity only plays the first sentence, all sentence sample buffers are concatenated in memory before writing **a single RIFF WAV header**. Unity downloads the full audio via `UnityWebRequestMultimedia.GetAudioClip` and plays it through an `AudioSource`.

### Intent parsing (LLM on host)

The STT transcript is sent to the host's LLM layer with a structured system prompt. The LLM produces a typed intent object that the agent orchestrator acts on.

The system prompt includes:
- Current project context (repo name, active branch, recent commits, open tasks)
- Available command types and agent pipeline stages
- Instruction to output structured JSON for machine-readable commands and natural language for spoken response
- Instruction to ask one clarifying question rather than guess on ambiguous input
- Rolling conversation history (last N turns)

**LLM options:**

| Option | Latency | Cost | Offline | Notes |
|---|---|---|---|---|
| OpenAI GPT-4o API | ~300–600 ms | ~$0.01–0.05/turn | No | Best intent understanding; highest cost |
| Anthropic Claude 3.5 Sonnet | ~300–700 ms | ~$0.01–0.04/turn | No | Strong at code tasks |
| Local Ollama (Llama 3.1 70B on host) | ~1–3 s on M2/M3 Mac | Free | Yes | Viable for developer-owned hardware; slower |
| Local Ollama (Llama 3.1 8B on host) | ~200–500 ms on M2/M3 Mac | Free | Yes | Faster; weaker intent understanding |

Recommendation: model-agnostic architecture with the developer supplying their own API key or pointing at a local Ollama instance. Ship with OpenAI GPT-4o as the tested default.

---

## Agent orchestration

### Framework decision (pending Stage 2)

Options to evaluate:
- **Custom orchestrator** — simple sequential pipeline, full control, no external dependency. Appropriate given the workflow is well-defined and linear.
- **LangChain / LangGraph** — widely used, Python-native, good tool-calling support. Overhead for simple pipelines.
- **AutoGen / CrewAI** — multi-agent coordination; more relevant if parallel agents are needed.
- **Kiro agents** — workspace-native; evaluate for integration with existing workflow conventions.

Recommendation: start with a **custom lightweight orchestrator** (TypeScript or Python) targeting the 7-stage pipeline. Avoid framework lock-in until the pipeline shape is stable.

### Pipeline execution model

Each pipeline stage is a typed step with:
- `input` — what the step receives (transcript, plan, diff, test results)
- `execute` — the work done (LLM call, shell command, git operation)
- `output` — what the step produces (structured result sent to Quest UI)
- `pause_policy` — `always`, `on_failure`, `never`, or `if_configured`
- `timeout` — maximum execution time before the agent reports a stall

Stages run sequentially by default. The developer can configure parallel execution for independent stages (e.g., run tests and lint simultaneously) in `.skoven/workflow.yml`.

### `.skoven/workflow.yml` (per-project configuration)

```yaml
version: 1
pipeline:
  - stage: understand
    pause: on_ambiguity
  - stage: plan
    pause: always            # always show the plan before implementing
  - stage: implement
    pause: never
  - stage: verify
    steps:
      - run: npm test
      - run: npm run lint
      - run: npx tsc --noEmit
    pause: on_failure
  - stage: commit
    pause: always            # always approve commit message
    auto_approve_if:
      branch_pattern: "feat/*"
      tests_pass: true
  - stage: pr
    pause: always
  - stage: monitor
    pause: on_failure

preferences:
  llm: openai                # openai | anthropic | ollama
  model: gpt-4o
  voice_mode: push_to_talk   # push_to_talk | always_listening
  auto_save_session: true
```

---

## Host companion app

The companion app runs on the developer's macOS machine. It:
- Exposes a local WebSocket server the Quest connects to over Wi-Fi or USB reverse tethering
- Streams voice audio & transcripts from the Quest; sends structured UI and audio updates back
- Runs the autonomous agent runtime and LLM calls
- Has full access to the local file system and git repository (specifically `/Users/jonathansirrine/douglas/workspace/vr-games/*`)
- Executes shell commands directly (`zsh`, `bash`, build tools, unity batchmode)
- Has GitHub CLI access (`gh` CLI, `git`) for pull requests and issues
- Provides tools for the agent to spawn 3D documents (`present_document`), ask interactive questions (`ask_question`), and delegate to sub-agents (`spawn_agent`)
- Manages LLM API keys locally (never sent to Quest or stored on headset)

### Security and permissions model

- Local connection restricted to paired Quest device or localhost.
- The agent has full terminal, git, and file editing tools required to act as an autonomous developer, working in tandem with the human developer in VR.
- Interactive approval gates (`ask_question`) allow the developer to confirm major plans, destructive actions, or PR creations.

---

## Spatial UI & Agent Visualization System

Instead of a cluttered desktop array of static 2D windows, Skoven centers on an interactive **Agent Orb Entity** and dynamic spatial tools:

### 1. The Central Agent Orb Entity
A floating 3D orb placed comfortably in the user's field of view (~1.5m distance, eye level ~1.35m in seated AR/VR).
- **Idle**: Gentle breathing pulsation in soft cyan.
- **Listening**: Bright emerald core with expanding sound wave rings when 'A' is held.
- **Thinking / Planning**: Amber orbit rings spinning around the core during LLM inference.
- **Executing Tools**: Pulsing magenta/purple energy while running shell commands, builds, or git operations.
- **Speaking**: Deep blue / violet core pulsing in sync with Kokoro audio playback amplitude.

### 2. Sub-Agent Helper Orbs
When the primary agent delegates work to a helper agent (via `spawn_agent`):
- A secondary, smaller helper orb smoothly emerges beside the primary orb.
- **Status Bubble**: A floating billboard text card above the helper orb showing current activity (e.g., `[Running adb logcat...]` or `[Synthesizing diff...]`).
- **Thought Bubble**: A translucent bubble displaying what the sub-agent is actively considering.
- Upon task completion, the helper orb glides back into the primary orb and delivers its findings.

### 3. Dynamic Interactive Spatial Cards
Rather than permanent fixed windows, cards are summoned dynamically:
- **Planning & Document Cards (`present_document`)**: Rendered in clean TextMeshPro markdown in world-space. Grabbable and repositionable with Left Grip.
- **Interactive Question Cards (`ask_question`)**: Spawns when developer input is needed, presenting clickable buttons (e.g. `["Approve", "Revise", "Cancel"]`) selectable via laser pointer or voice.
- **Subtitle Card**: Positioned beneath the primary orb, displaying real-time streaming transcripts of user speech and matching subtitles of agent speech.

### 4. Wrist / Hand Menu
A clean, non-intrusive menu anchored to the non-dominant controller/wrist with three submenus:
- **Settings**: Switch LLM provider (Ollama / Anthropic / OpenAI), choose model, adjust thinking strength/effort slider, and set voice parameters.
- **Controls**: Quick reference card explaining app controls ('A' button for PTT, ray + trigger for selection, left grip to reposition cards).
- **Terminal / Log Forwarding**: Live stream of terminal stdout/stderr forwarding the exact terminal logs from the Mac host so the developer can watch compilation and build processes in real time.

---

## Connectivity and latency budget

Target: **voice end → world update start < 3 seconds** (P80) on Quest 3 with local Wi-Fi connection to host.

| Step | Target latency |
|---|---|
| VAD detection + audio capture | < 200 ms |
| STT (host-side) | < 500 ms |
| LLM intent parse | < 700 ms |
| Agent stage 1 (understand) | < 500 ms |
| WebSocket round trip (local) | < 20 ms |
| Quest UI update | < 100 ms |
| **Total (to first visible response)** | **< 2 s** |

Full pipeline (understand → plan displayed to developer): < 5 seconds.
Full pipeline (understand → implement → diff displayed): < 30 seconds for a typical small change.

These are targets for Stage 4 measurement, not guarantees.

---

## Performance targets (Quest 3, UI rendering only)

| Metric | Target |
|---|---|
| Sustained frame rate | 72 fps |
| Draw calls | < 80 per frame (panels + environment) |
| GPU time | < 8 ms |
| Memory (app) | < 800 MB |
| Panel RenderTexture resolution | 1024×768 per panel (adjustable) |

The Quest is rendering UI panels and a static environment — compute load is low compared to a game. Performance risk is in text rendering quality, not raw GPU throughput.

---

## Open technical decisions

| Decision | Options | Resolve at |
|---|---|---|
| STT location: Quest on-device vs. host-side vs. cloud | Stage 4 latency + accuracy test | Stage 4 |
| LLM provider default | OpenAI GPT-4o vs. Anthropic vs. model-agnostic | Stage 4 (ship model-agnostic) |
| Agent framework | Custom orchestrator vs. LangChain vs. AutoGen | Stage 2 evaluation |
| Companion app tech | Electron vs. native macOS | Stage 4 prototype |
| Panel text rendering | Unity TextMeshPro + custom shader vs. embedded browser | Stage 4 legibility test |
| Syntax highlighting approach | Pre-processed on host vs. shader on Quest | Stage 4 |
| Cloud dev environment (post-launch) | GitHub Codespaces, Gitpod, custom | Post-launch scoping |
