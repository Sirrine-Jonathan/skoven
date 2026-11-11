# Skoven — Voice-Driven AI Agent Interface & MVP Plan

> **Reference Document for the Skoven Agent**  
> Grounded in battle-tested lessons, pitfalls, and architectures discovered during the implementation of the voice chat pipeline in `scared-wizard`.

---

## 1. Executive Summary & Vision

**Skoven** is a voice-first XR workspace for Meta Quest 3 that connects the user to an autonomous AI engineering agent running on their Mac host.

Instead of sitting at a desk typing terminal commands, you put on the Quest 3 (in VR or Color Passthrough AR), press and hold **'A'**, and talk directly to your agent. The agent lives in a full desktop development environment with:
- Shell / terminal access (`zsh`, `bash`, build tools).
- GitHub access (`gh` CLI, `git`).
- File system read/write access across local repositories (specifically `/Users/jonathansirrine/douglas/workspace/vr-games/*`).
- Interactive tool calling: spawning planning documents in 3D space, asking multiple-choice/confirmation questions, and delegating sub-tasks to helper agents.
- Real-time spatial visualization: floating agent orbs, live terminal log streaming, thought bubbles, and synchronized spoken voice + subtitles.

---

## 2. Battle-Tested Lessons from `scared-wizard`

The voice pipeline in `scared-wizard` encountered several non-obvious Meta Horizon OS, Unity 6 OpenXR, and audio engine traps. **Do not repeat these mistakes in Skoven.**

### 2.1 Meta Quest Has No Google TTS Engine
- **Failure**: Attempting to use `AndroidJavaClass("android.speech.tts.TextToSpeech")` on Quest fails or logs warnings. Meta Horizon OS does **not** ship with Google Mobile Services (GMS) or the Google TTS engine.
- **Solution**: Keep TTS on the host machine. The Mac runs **Kokoro-82M** (or ElevenLabs/Piper) and produces studio-grade 24 kHz WAV audio. Unity downloads the audio via `UnityWebRequestMultimedia.GetAudioClip` and plays it with an `AudioSource`.

### 2.2 The Multi-Sentence WAV Concatenation Bug
- **Failure**: Kokoro splits responses into individual sentences. If a server synthesizes each sentence and concatenates raw bytes (`b"".join([wav1, wav2])`), the result contains multiple RIFF headers. Audio decoders (including Unity's `GetAudioClip`) stop parsing at the end of the first RIFF data chunk, causing **only the first sentence to be spoken aloud while subtitles display the full text**.
- **Solution**: Synthesize sentences into raw float/int16 PCM buffers first, concatenate the sample arrays in memory, and wrap the complete audio stream in **a single RIFF WAV header**.

### 2.3 Real-Time Live Speech-to-Text Streaming
- **Requirement**: Users need to see their words appear on screen *as they speak*, not just a static `[Processing...]` spinner after releasing the button.
- **Architecture**:
  - In Unity, `Microphone.Start(loop: true, lengthSec: 10, frequency: 16000)` records into a circular buffer.
  - A coroutine polls every ~500–600ms, copies available samples up to the current write head, writes a partial WAV in memory, and sends it to `/api/stt`.
  - The UI updates immediately with `"[You]: " + partialTranscript`.
  - On button release, the final full audio clip is sent to the LLM turn endpoint.

### 2.4 Button Bounces, Accidental Taps, and Speech Cut-Offs
- **Pitfall A (Cut-off endings)**: Users frequently release the PTT button milliseconds before finishing their last syllable.
  - **Fix**: Trailing audio padding. When 'A' is released, do not immediately stop the microphone; wait **140ms** before stopping so the audio driver flushes trailing phonemes.
- **Pitfall B (Accidental taps & barge-in empty turns)**: If a user taps 'A' to dismiss speech or accidentally grazes the button (<400ms), an empty audio clip is sent to STT. Whisper returns `""`, which causes the LLM or router to reply with *"Say that again?"*.
  - **Fix**: Gating. Drop any recording shorter than **450ms** or with RMS / peak amplitude below **0.015**. Discard silently without dispatching an LLM turn.

### 2.5 OpenXR Controller Profiles on Unity 6
- **Failure**: In standalone Quest builds, `InputDevices.GetDeviceAtXRNode(XRNode.RightHand)` or `CommonUsages.primaryButton` may return false even when physical buttons are pressed.
- **Cause**: In `OpenXR Package Settings.asset`, the controller feature profiles for Android (`metaquestplus`, `metaquestpro`, `oculustouch`, `metaquest`) default to disabled (`m_enabled: 0`).
- **Fix**: Ensure all Quest interaction profiles are explicitly enabled (`m_enabled: 1`) in Android build settings.

### 2.6 Camera Height and UI Inversion
- **Floor-Level Eye Height**: With Meta Quest tracking set to `FloorLevel`, `OVRManager` or OpenXR automatically places the camera at standing eye height (~1.6m). Adding an extra manual 1.6m offset to `CameraOffset` puts the player in the ceiling (3.2m). `CameraOffset.localPosition` must be `Vector3.zero`.
- **Canvas Orientation**: Unity world-space canvases face backwards by default. Canvas rotation must be set to `Quaternion.Euler(0f, 180f, 0f)` to prevent all UI text from appearing horizontally mirrored.

### 2.7 Android Cleartext Traffic
- Local development connects the Quest to `http://192.168.1.x:8765`. Android 9+ blocks unencrypted HTTP/WS by default.
- `AndroidManifest.xml` must include `android:usesCleartextTraffic="true"`, and Unity's `ProjectSettings.asset` must have `insecureHttpOption: 1`.

---

## 3. Skoven System Architecture

Skoven uses a **split compute model**:

```
┌─────────────────────────────────────────────────────────────┐
│                   Meta Quest 3 (XR Front-End)              │
│                                                             │
│  - Push-to-Talk ('A' Button) with Audio Chimes              │
│  - Real-Time Live STT Streaming UI                          │
│  - Agent Orb Entity (Pulse / State / Audio Reactive)        │
│  - Sub-Agent Orbs with Thought & Status Bubbles             │
│  - Interactive Spatial Cards (Plan Documents, Yes/No Prompts)│
│  - Wrist/Hand Menu (Settings, Controls, Terminal Log Stream)│
└──────────────────────────────┬──────────────────────────────┘
                               │
            WebSocket (JSON Event Bus) + HTTP (Audio Streaming)
            Port 8765 over Local Wi-Fi or USB adb reverse
                               │
┌──────────────────────────────▼──────────────────────────────┐
│                    Mac Host (Agent Runtime)                 │
│                                                             │
│  - Agent Loop (Tool Calling, Memory, Multi-turn Context)    │
│  - Tools:                                                   │
│      * Shell Execution (`bash`, `zsh`, project builds)      │
│      * GitHub CLI (`gh pr create`, `gh issue`, `git`)       │
│      * File System (`read_file`, `write_file`, `edit_file`) │
│      * Spatial UI (`present_document`, `ask_question`)      │
│      * Sub-Agent Orchestrator (`spawn_agent`, `status`)     │
│  - Speech Services:                                         │
│      * Faster-Whisper (Real-time partial & final STT)       │
│      * Kokoro-82M TTS (Multi-sentence WAV generator)        │
│  - Configurable LLM Backend:                                │
│      * Ollama (Local: qwen2.5:7b, llama3.1:8b)              │
│      * Anthropic Claude / OpenAI / OpenRouter               │
└─────────────────────────────────────────────────────────────┘
```

---

## 4. Skoven MVP Scope & Phased Implementation

### Phase 1: Rock-Solid Voice Loop & Spatial Presence (Week 1)
- **Objective**: Establish flawless two-way voice communication with audio/visual feedback.
- **Features**:
  1. **Single Button PTT ('A')**:
     - Press 'A': Play high-frequency chime (`chime_start.wav`), open mic stream.
     - While holding: Stream live speech to host every 500ms; host runs Faster-Whisper and returns live partial text. UI subtitle box shows `[You]: <words...>` in real time.
     - Release 'A': Wait 140ms trailing padding, play chime (`chime_stop.wav`), send final WAV.
     - Gating: Clips <450ms or peak <0.015 dropped with soft tick or silence.
     - Error: Play error sound (`chime_error.wav`) on network drop or STT failure.
  2. **Primary Agent Orb Entity**:
     - A floating 3D sphere placed ~1.5m in front of the user at eye level (`y = 1.35m`).
     - States:
       - *Idle*: Soft cyan glow, gentle breathing scale pulsation.
       - *Listening*: Bright green core with expanding sound ring.
       - *Thinking / Working*: Amber orbit rings spinning around the core.
       - *Speaking*: Deep blue / violet core pulsing in sync with TTS audio amplitude.
  3. **Voice Response & Subtitles**:
     - Agent replies with full multi-sentence audio generated by Kokoro TTS.
     - Subtitle card positioned cleanly beneath the orb displays agent response text matching spoken words.

### Phase 2: Host Tools & Terminal Log Forwarding (Week 2)
- **Objective**: Enable the agent to perform real work on the Mac host and show progress.
- **Features**:
  1. **Terminal Log Streamer Panel**:
     - A dedicated curved UI panel displaying the agent's live shell stdout/stderr, git operations, and tool actions.
     - Allows developer to watch compilation (`unity_build_scene.log`, `cargo build`, `npm run build`) in real time.
  2. **Core Host Tools**:
     - `run_command(cmd, cwd)`: Executes arbitrary terminal commands.
     - `read_file(path)` & `edit_file(path, target, replacement)`.
     - `gh_command(args)`: GitHub PR inspection, checkout, comment.
  3. **Settings & Controls Submenu**:
     - Floating wrist or toggleable menu:
       - **Controls**: Button mappings ('A' to talk, Ray + Grip to reposition panels, Trigger to select).
       - **Settings**: LLM Provider dropdown (Ollama / Anthropic / OpenAI), Model name, Thinking Effort slider, Voice selection.

### Phase 3: Spatial Artifacts & Interactive Prompts (Week 3)
- **Objective**: Replace text-only feedback with interactive spatial elements.
- **Features**:
  1. **`present_document(title, markdown_content)` Tool**:
     - Agent spawns a readable 3D markdown document card (e.g. Plan, Task Breakdown, Architecture Diff) directly in the user's field of view.
     - User can dismiss or keep pinned in their workspace.
  2. **`ask_question(prompt, options)` Tool**:
     - Agent halts and displays a dialog card with 2 to 4 clickable buttons (e.g., `["Approve Plan", "Revise Plan", "Cancel"]`).
     - User clicks with laser pointer + trigger or says their choice via voice.

### Phase 4: Sub-Agent Delegation & Multi-Orb Visualization (Week 4)
- **Objective**: Multi-agent task execution visualized spatially.
- **Features**:
  1. **`spawn_agent(name, role, task)` Tool**:
     - Spawns a secondary, smaller helper orb next to the main orchestrator orb.
     - Assigns a color theme per sub-agent (e.g., Research Agent = Purple, Code Builder = Orange).
  2. **Status & Thought Bubbles**:
     - Floating text bubble above the helper orb showing current tool action: `[Running pytest tests/...]`.
     - Thought bubble showing the sub-agent's high-level goal or reasoning.
  3. **Re-integration**:
     - When sub-agent completes, helper orb smoothly glides back into the main orchestrator orb and delivers its report.

---

## 5. Detailed Technical Specifications

### 5.1 Push-to-Talk & Audio Streaming (C# Unity)

```csharp
// Push-to-talk loop in Unity
void Update()
{
    bool aPressed = false;
    if (_rightController.isValid)
    {
        _rightController.TryGetFeatureValue(CommonUsages.primaryButton, out aPressed);
    }

    if (aPressed && !_wasPressed)
    {
        OnPttDown();
    }
    else if (!aPressed && _wasPressed)
    {
        StartCoroutine(OnPttUpWithPadding());
    }
    _wasPressed = aPressed;
}

void OnPttDown()
{
    _audioSource.PlayOneShot(chimeStart);
    _micClip = Microphone.Start(_micDevice, true, 10, 16000);
    _recordStartTime = Time.time;
    _isRecording = true;
    _liveStreamingCoroutine = StartCoroutine(StreamLivePartialStt());
}

IEnumerator OnPttUpWithPadding()
{
    // 140ms trailing padding to prevent cutting off last syllable
    yield return new WaitForSecondsRealtime(0.14f);
    
    if (_liveStreamingCoroutine != null) StopCoroutine(_liveStreamingCoroutine);
    Microphone.End(_micDevice);
    _isRecording = false;

    float duration = Time.time - _recordStartTime;
    if (duration < 0.45f) 
    {
        // Discard accidental tap
        yield break;
    }

    _audioSource.PlayOneShot(chimeStop);
    SendFinalAudioToTurn(_micClip);
}
```

### 5.2 Server Multi-Sentence WAV Assembly (Python/Node)

```python
# Kokoro TTS: concatenate all sentence chunks into ONE WAV container
def synthesize_full_speech(text: str, voice: str) -> bytes:
    chunks = []
    # Generate raw float32 samples for each sentence
    for sentence in split_sentences(text):
        samples, sr = kokoro.create(sentence, voice=voice)
        chunks.append(samples)
    
    # Concatenate raw sample arrays BEFORE writing RIFF header
    full_samples = np.concatenate(chunks)
    int16_samples = (np.clip(full_samples, -1.0, 1.0) * 32767).astype(np.int16)
    
    # Write exactly one RIFF container
    buffer = io.BytesIO()
    with wave.open(buffer, "wb") as wav_file:
        wav_file.setnchannels(1)
        wav_file.setsampwidth(2)
        wav_file.setframerate(sr)
        wav_file.writeframes(int16_samples.tobytes())
    return buffer.getvalue()
```

### 5.3 WebSocket Protocol Extensions for Spatial UI

Extend `skoven/companion/src/types/protocol.ts` with these messages:

```typescript
// 1. Spawning interactive planning documents
export interface HostPresentDocument {
  type: "present_document";
  docId: string;
  title: string;
  markdown: string;
}

// 2. Interactive questions with UI buttons
export interface HostAskQuestion {
  type: "ask_question";
  questionId: string;
  prompt: string;
  options: string[]; // e.g. ["Approve", "Reject", "Explain More"]
}

// 3. User question reply
export interface QuestAnswerQuestion {
  type: "answer_question";
  questionId: string;
  selectedOption: string;
}

// 4. Sub-agent lifecycle
export interface HostSubAgentSpawn {
  type: "subagent_spawn";
  agentId: string;
  name: string;
  role: string;
}

export interface HostSubAgentUpdate {
  type: "subagent_update";
  agentId: string;
  statusText: string;
  thoughtText?: string;
  state: "thinking" | "executing" | "complete" | "failed";
}

export interface HostSubAgentDismiss {
  type: "subagent_dismiss";
  agentId: string;
}

// 5. Terminal log forwarding
export interface HostLogStream {
  type: "log_stream";
  stream: "stdout" | "stderr";
  text: string;
}
```

---

## 6. Implementation Checklist for the Skoven Agent

When starting work on the Skoven repository:

1. **Verify OpenXR Settings**: Check `Assets/XR/Settings/OpenXR Package Settings.asset`. Ensure Quest controller profiles have `m_enabled: 1`.
2. **Switch Voice Capture to Push-to-Talk ('A')**: Update `VoiceInputController.cs` to map to `CommonUsages.primaryButton` with start/stop audio chimes and 140ms trailing padding.
3. **Replace Android TTS with Host Audio Streaming**: Deprecate `TtsPlayer.cs`'s call to Android Java TTS. Point TTS to the host audio output endpoint and play generated WAVs via Unity `AudioSource`.
4. **Implement Real-Time Speech Streaming in UI**: Add partial transcript polling during PTT hold so the user sees their words immediately.
5. **Create the Agent Orb Shader & Rig**: Set up the central 3D Orb entity with state-driven color/pulse properties.
6. **Wire Tool Execution & Log Streaming**: Connect the Node/Python host companion to execute bash commands and stream live logs over WebSocket to the Unity Terminal Panel.

This blueprint guarantees a rock-solid, responsive voice experience that matches what has been tested and verified in `scared-wizard`.
