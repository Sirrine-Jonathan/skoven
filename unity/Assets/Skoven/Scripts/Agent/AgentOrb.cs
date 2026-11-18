using TMPro;
using UnityEngine;
using Skoven.Network;

namespace Skoven.Agent
{
    /// <summary>
    /// Central 3D Agent Orb Entity anchored ~1.5m in front of the player at seated eye level.
    ///
    /// Implements 5 visual states:
    /// 1. Idle:            Soft cyan breathing glow
    /// 2. Listening:       Bright emerald core with expanding sound wave ring
    /// 3. Thinking:        Amber orbit rings spinning around the core
    /// 4. ExecutingTools:  Magenta/purple energy pulse with counter-rotating rings
    /// 5. Speaking:        Violet/blue core pulsing in sync with Kokoro TTS voice audio amplitude
    ///
    /// Also drives the live Subtitle Box positioned beneath the orb (`[You]: <words...>` and `[Skoven]: <words...>`).
    /// </summary>
    public class AgentOrb : MonoBehaviour
    {
        public enum OrbState
        {
            Idle,
            Listening,
            Thinking,
            ExecutingTools,
            Speaking
        }

        [Header("Visual Transforms")]
        public Transform coreSphere;
        public Transform outerHalo;
        public Transform expandingRing;
        public Transform orbitRing1;
        public Transform orbitRing2;
        public Transform orbitRing3;

        [Header("Renderers")]
        public Renderer coreRenderer;
        public Renderer haloRenderer;
        public Renderer expandingRingRenderer;
        public Renderer orbitRing1Renderer;
        public Renderer orbitRing2Renderer;
        public Renderer orbitRing3Renderer;

        [Header("Subtitle UI")]
        public Canvas subtitleCanvas;
        public TextMeshProUGUI stateBadgeText;
        public TextMeshProUGUI subtitleText;

        [Header("State Colors")]
        public Color idleColor = new Color(0.22f, 0.85f, 0.96f, 1f);           // Soft Cyan
        public Color listeningColor = new Color(0.12f, 0.96f, 0.48f, 1f);      // Bright Emerald
        public Color thinkingColor = new Color(1.0f, 0.66f, 0.12f, 1f);        // Amber
        public Color executingToolsColor = new Color(0.86f, 0.28f, 0.95f, 1f); // Magenta / Purple
        public Color speakingColor = new Color(0.45f, 0.38f, 0.98f, 1f);       // Violet / Blue

        public OrbState CurrentState { get; private set; } = OrbState.Idle;
        public float AudioAmplitude { get; set; }

        private Material _coreMat;
        private Material _haloMat;
        private Material _expandMat;
        private Material _ring1Mat;
        private Material _ring2Mat;
        private Material _ring3Mat;

        private Color _currentColor;
        private Vector3 _baseCoreScale = new Vector3(0.22f, 0.22f, 0.22f);
        private float _ringWaveProgress;
        private float _mergeFlashTimer;

        private void Awake()
        {
            _currentColor = idleColor;
            InitMaterials();

            // Ensure SubtitleCanvas local rotation is Quaternion.Euler(0, 180, 0) relative to camera-facing orb
            // or oriented so text is never horizontally mirrored
            if (subtitleCanvas != null)
            {
                subtitleCanvas.transform.localRotation = Quaternion.Euler(0f, 180f, 0f);
            }
        }

        private void InitMaterials()
        {
            if (coreRenderer != null) _coreMat = coreRenderer.material;
            if (haloRenderer != null) _haloMat = haloRenderer.material;
            if (expandingRingRenderer != null) _expandMat = expandingRingRenderer.material;
            if (orbitRing1Renderer != null) _ring1Mat = orbitRing1Renderer.material;
            if (orbitRing2Renderer != null) _ring2Mat = orbitRing2Renderer.material;
            if (orbitRing3Renderer != null) _ring3Mat = orbitRing3Renderer.material;
        }

        private void Update()
        {
            // Keep orb facing the user horizontally so child SubtitleCanvas with Euler(0, 180, 0) faces the user un-mirrored
            Camera cam = Camera.main;
            if (cam != null)
            {
                Vector3 toCam = cam.transform.position - transform.position;
                toCam.y = 0f;
                if (toCam.sqrMagnitude > 0.001f)
                {
                    transform.rotation = Quaternion.LookRotation(toCam);
                }
                if (subtitleCanvas != null)
                {
                    subtitleCanvas.transform.localRotation = Quaternion.Euler(0f, 180f, 0f);
                }
            }

            Color targetColor = CurrentState switch
            {
                OrbState.Idle => idleColor,
                OrbState.Listening => listeningColor,
                OrbState.Thinking => thinkingColor,
                OrbState.ExecutingTools => executingToolsColor,
                OrbState.Speaking => speakingColor,
                _ => idleColor
            };

            if (_mergeFlashTimer > 0f)
            {
                _mergeFlashTimer -= Time.deltaTime;
                targetColor = Color.Lerp(targetColor, Color.white, Mathf.Clamp01(_mergeFlashTimer * 3f));
            }

            _currentColor = Color.Lerp(_currentColor, targetColor, Time.deltaTime * 8f);
            ApplyColors(_currentColor);
            AnimateState();
        }

        private void ApplyColors(Color c)
        {
            SetMaterialColor(_coreMat, c);
            SetMaterialColor(_haloMat, new Color(c.r, c.g, c.b, 0.28f));
            SetMaterialColor(_ring1Mat, new Color(c.r, c.g, c.b, 0.85f));
            SetMaterialColor(_ring2Mat, new Color(c.r * 0.9f + 0.1f, c.g * 0.9f + 0.1f, c.b, 0.75f));
            SetMaterialColor(_ring3Mat, new Color(c.r, c.g, c.b * 0.9f + 0.1f, 0.7f));
        }

        private static void SetMaterialColor(Material mat, Color c)
        {
            if (mat == null) return;
            mat.color = c;
            if (mat.HasProperty("_BaseColor")) mat.SetColor("_BaseColor", c);
            if (mat.HasProperty("_EmissionColor")) mat.SetColor("_EmissionColor", c * 1.6f);
        }

        private void AnimateState()
        {
            float t = Time.time;

            switch (CurrentState)
            {
                case OrbState.Idle:
                {
                    // Soft cyan breathing glow
                    float breathe = 1f + Mathf.Sin(t * 2.1f) * 0.06f;
                    if (coreSphere != null) coreSphere.localScale = _baseCoreScale * breathe;
                    if (outerHalo != null) outerHalo.localScale = _baseCoreScale * (1.42f + Mathf.Sin(t * 2.1f - 0.4f) * 0.1f);
                    if (expandingRing != null) expandingRing.gameObject.SetActive(false);

                    RotateOrbitRings(22f, 16f, 12f);
                    break;
                }

                case OrbState.Listening:
                {
                    // Bright emerald core with expanding sound wave ring
                    float pulse = 1.08f + Mathf.Sin(t * 7.5f) * 0.08f;
                    if (coreSphere != null) coreSphere.localScale = _baseCoreScale * pulse;
                    if (outerHalo != null) outerHalo.localScale = _baseCoreScale * (1.55f + Mathf.Sin(t * 7.5f) * 0.15f);

                    if (expandingRing != null)
                    {
                        expandingRing.gameObject.SetActive(true);
                        _ringWaveProgress = (_ringWaveProgress + Time.deltaTime * 1.35f) % 1f;
                        float ringScale = Mathf.Lerp(0.24f, 0.58f, _ringWaveProgress);
                        expandingRing.localScale = new Vector3(ringScale, 0.008f, ringScale);
                        expandingRing.localRotation = Quaternion.Euler(90f, 0f, 0f);
                        float alpha = (1f - _ringWaveProgress) * 0.85f;
                        SetMaterialColor(_expandMat, new Color(listeningColor.r, listeningColor.g, listeningColor.b, alpha));
                    }

                    RotateOrbitRings(45f, 35f, 28f);
                    break;
                }

                case OrbState.Thinking:
                {
                    // Amber orbit rings spinning rapidly around the core
                    float thinkPulse = 1.0f + Mathf.Sin(t * 4.5f) * 0.05f;
                    if (coreSphere != null) coreSphere.localScale = _baseCoreScale * thinkPulse;
                    if (outerHalo != null) outerHalo.localScale = _baseCoreScale * 1.48f;
                    if (expandingRing != null) expandingRing.gameObject.SetActive(false);

                    RotateOrbitRings(165f, -135f, 115f);
                    break;
                }

                case OrbState.ExecutingTools:
                {
                    // Magenta/purple energy pulse
                    float toolPulse = 1.05f + Mathf.Abs(Mathf.Sin(t * 9.0f)) * 0.16f;
                    if (coreSphere != null) coreSphere.localScale = _baseCoreScale * toolPulse;
                    if (outerHalo != null) outerHalo.localScale = _baseCoreScale * (1.5f + Mathf.Cos(t * 9.0f) * 0.22f);

                    if (expandingRing != null)
                    {
                        expandingRing.gameObject.SetActive(true);
                        float wave = Mathf.PingPong(t * 2.5f, 1f);
                        float s = Mathf.Lerp(0.26f, 0.48f, wave);
                        expandingRing.localScale = new Vector3(s, 0.01f, s);
                        expandingRing.localRotation = Quaternion.Euler(90f, t * 90f, 0f);
                        SetMaterialColor(_expandMat, new Color(executingToolsColor.r, executingToolsColor.g, executingToolsColor.b, 0.7f));
                    }

                    RotateOrbitRings(220f, -190f, 160f);
                    break;
                }

                case OrbState.Speaking:
                {
                    // Violet/blue core pulsing in sync with voice audio amplitude
                    float amp = Mathf.Clamp01(AudioAmplitude * 4.5f);
                    float fallbackMod = 0.08f + Mathf.Abs(Mathf.Sin(t * 11f)) * 0.12f;
                    float level = Mathf.Max(amp, fallbackMod);

                    if (coreSphere != null) coreSphere.localScale = _baseCoreScale * (1.0f + level * 0.38f);
                    if (outerHalo != null) outerHalo.localScale = _baseCoreScale * (1.45f + level * 0.55f);
                    if (expandingRing != null) expandingRing.gameObject.SetActive(false);

                    RotateOrbitRings(70f + level * 120f, -60f - level * 100f, 50f + level * 80f);
                    break;
                }
            }
        }

        private void RotateOrbitRings(float speed1, float speed2, float speed3)
        {
            float dt = Time.deltaTime;
            if (orbitRing1 != null) orbitRing1.Rotate(new Vector3(1f, 0.6f, 0.2f), speed1 * dt, Space.Self);
            if (orbitRing2 != null) orbitRing2.Rotate(new Vector3(-0.4f, 1f, 0.5f), speed2 * dt, Space.Self);
            if (orbitRing3 != null) orbitRing3.Rotate(new Vector3(0.3f, -0.5f, 1f), speed3 * dt, Space.Self);
        }

        // ── Public API & Event Handlers ────────────────────────────────────

        public void SetState(OrbState newState, string customBadge = null)
        {
            CurrentState = newState;
            if (stateBadgeText != null)
            {
                string label = customBadge ?? newState switch
                {
                    OrbState.Idle => "<color=#38D8F5>● IDLE</color>  ·  Hold <b>'A'</b> to Talk",
                    OrbState.Listening => "<color=#25F578>🎙️ LISTENING</color>  ·  Speak Now...",
                    OrbState.Thinking => "<color=#FFA822>⚙️ THINKING</color>  ·  Planning...",
                    OrbState.ExecutingTools => "<color=#D946EF>⚡ EXECUTING TOOLS</color>  ·  Running Host Commands...",
                    OrbState.Speaking => "<color=#8B5CF6>🔊 SPEAKING</color>  ·  Kokoro-82M Voice",
                    _ => "● READY"
                };
                stateBadgeText.text = label;
            }
            Debug.Log($"[AgentOrb] State -> {newState} ({customBadge ?? "default"})");
        }

        public void TriggerMergeFlash()
        {
            _mergeFlashTimer = 0.45f;
        }

        /// <summary>Updates the subtitle box in real time while the developer speaks ([You]: &lt;words...&gt;).</summary>
        public void SetLiveUserTranscript(string words)
        {
            if (subtitleText != null)
            {
                subtitleText.text = $"<color=#38F594><b>[You]:</b></color> {words}";
            }
        }

        /// <summary>Updates the subtitle box with the agent's spoken reply.</summary>
        public void SetAgentSubtitle(string text)
        {
            if (subtitleText != null)
            {
                subtitleText.text = $"<color=#A5B4FC><b>[Skoven]:</b></color> {text}";
            }
        }

        public void OnOrbStateMessage(OrbStateMessage msg)
        {
            if (msg == null) return;
            OrbState parsed = msg.state switch
            {
                "listening" => OrbState.Listening,
                "thinking" => OrbState.Thinking,
                "executing_tools" => OrbState.ExecutingTools,
                "speaking" => OrbState.Speaking,
                _ => OrbState.Idle
            };
            string badge = !string.IsNullOrEmpty(msg.statusText)
                ? $"<b>{msg.state?.ToUpperInvariant()}</b>  ·  {msg.statusText}"
                : null;
            SetState(parsed, badge);
        }

        public void OnPartialTranscript(PartialTranscriptMessage msg)
        {
            if (msg != null && !string.IsNullOrEmpty(msg.text))
            {
                SetLiveUserTranscript(msg.text);
            }
        }

        public void OnTranscriptAck(TranscriptAckMessage msg)
        {
            if (msg != null && !string.IsNullOrEmpty(msg.text))
            {
                SetLiveUserTranscript(msg.text);
                SetState(OrbState.Thinking);
            }
        }

        public void OnSpeech(SpeechMessage msg)
        {
            if (msg != null && !string.IsNullOrEmpty(msg.text))
            {
                SetAgentSubtitle(msg.text);
                SetState(OrbState.Speaking);
            }
        }

        public void OnAgentUpdate(AgentUpdateMessage msg)
        {
            if (msg == null) return;
            if (msg.status == "running")
            {
                OrbState st = (msg.stage == "implement" || msg.stage == "verify" || msg.stage == "commit" || msg.stage == "pr")
                    ? OrbState.ExecutingTools
                    : OrbState.Thinking;
                SetState(st, $"<b>[{msg.stage.ToUpperInvariant()}]</b> {msg.message}");
            }
        }
    }
}
