using System.Collections.Generic;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using Skoven.Network;

namespace Skoven.UI
{
    /// <summary>
    /// Persistent Wrist / Hand Menu with three submenus:
    /// 1. Settings: Switch LLM provider (Ollama / Anthropic / OpenAI), model name,
    ///    thinking effort slider, and voice speed.
    /// 2. Controls: Quick guide on operating the app ('A' to talk, left grip to grab/move cards,
    ///    ray + trigger to click).
    /// 3. Terminal Log Forwarding: Live streaming panel displaying stdout/stderr of host
    ///    shell commands in real time.
    /// </summary>
    public class HandMenu : MonoBehaviour
    {
        [Header("Dependencies")]
        public WebSocketClient wsClient;
        public Transform leftHandAnchor;

        [Header("Submenu Containers")]
        public GameObject settingsSubmenu;
        public GameObject controlsSubmenu;
        public GameObject terminalLogSubmenu;

        [Header("Tab Buttons")]
        public Button settingsTabButton;
        public Button controlsTabButton;
        public Button terminalTabButton;

        [Header("Settings UI")]
        public Button providerCycleButton;
        public TextMeshProUGUI providerValueText;
        public Button modelCycleButton;
        public TextMeshProUGUI modelValueText;
        public Slider thinkingEffortSlider;
        public Button effortMinusButton;
        public Button effortPlusButton;
        public TextMeshProUGUI thinkingEffortValueText;
        public Slider voiceSpeedSlider;
        public Button speedMinusButton;
        public Button speedPlusButton;
        public TextMeshProUGUI voiceSpeedValueText;

        [Header("Terminal Log Forwarding UI")]
        public TextMeshProUGUI terminalLogText;
        public Button runGitStatusButton;
        public Button clearTerminalButton;

        private readonly string[] _providers = { "ollama", "anthropic", "openai" };
        private readonly Dictionary<string, string[]> _providerModels = new()
        {
            { "ollama", new[] { "qwen2.5-coder:7b", "qwen2.5:7b", "muse-glimmer:30b-mlx" } },
            { "anthropic", new[] { "claude-sonnet-4-6", "claude-opus-4-6" } },
            { "openai", new[] { "gpt-4o", "gpt-4o-mini" } }
        };

        private int _providerIndex;
        private int _modelIndex;
        private float _thinkingEffort = 0.5f;
        private float _voiceSpeed = 1.0f;

        private readonly List<string> _logLines = new();
        private const int MaxLogLines = 36;

        private void Awake()
        {
            if (wsClient == null)
                wsClient = FindFirstObjectByType<WebSocketClient>();

            if (settingsTabButton != null)
                settingsTabButton.onClick.AddListener(ShowSettingsSubmenu);
            if (controlsTabButton != null)
                controlsTabButton.onClick.AddListener(ShowControlsSubmenu);
            if (terminalTabButton != null)
                terminalTabButton.onClick.AddListener(ShowTerminalLogSubmenu);

            if (providerCycleButton != null)
                providerCycleButton.onClick.AddListener(CycleProvider);
            if (modelCycleButton != null)
                modelCycleButton.onClick.AddListener(CycleModel);

            if (effortMinusButton != null)
                effortMinusButton.onClick.AddListener(() => AdjustThinkingEffort(-0.25f));
            if (effortPlusButton != null)
                effortPlusButton.onClick.AddListener(() => AdjustThinkingEffort(0.25f));
            if (thinkingEffortSlider != null)
                thinkingEffortSlider.onValueChanged.AddListener(OnThinkingEffortChanged);

            if (speedMinusButton != null)
                speedMinusButton.onClick.AddListener(() => AdjustVoiceSpeed(-0.1f));
            if (speedPlusButton != null)
                speedPlusButton.onClick.AddListener(() => AdjustVoiceSpeed(0.1f));
            if (voiceSpeedSlider != null)
                voiceSpeedSlider.onValueChanged.AddListener(OnVoiceSpeedChanged);

            if (runGitStatusButton != null)
                runGitStatusButton.onClick.AddListener(RequestGitStatus);
            if (clearTerminalButton != null)
                clearTerminalButton.onClick.AddListener(ClearTerminalLogs);
        }

        private void Start()
        {
            RefreshSettingsLabels();
            ShowSettingsSubmenu();
        }

        // ── Submenu Switching ──────────────────────────────────────────────

        public void ShowSettingsSubmenu()
        {
            if (settingsSubmenu != null) settingsSubmenu.SetActive(true);
            if (controlsSubmenu != null) controlsSubmenu.SetActive(false);
            if (terminalLogSubmenu != null) terminalLogSubmenu.SetActive(false);
        }

        public void ShowControlsSubmenu()
        {
            if (settingsSubmenu != null) settingsSubmenu.SetActive(false);
            if (controlsSubmenu != null) controlsSubmenu.SetActive(true);
            if (terminalLogSubmenu != null) terminalLogSubmenu.SetActive(false);
        }

        public void ShowTerminalLogSubmenu()
        {
            if (settingsSubmenu != null) settingsSubmenu.SetActive(false);
            if (controlsSubmenu != null) controlsSubmenu.SetActive(false);
            if (terminalLogSubmenu != null) terminalLogSubmenu.SetActive(true);
        }

        // ── Settings Actions ───────────────────────────────────────────────

        public void CycleProvider()
        {
            _providerIndex = (_providerIndex + 1) % _providers.Length;
            _modelIndex = 0;
            RefreshSettingsLabels();
            SendSettingsToHost();
        }

        public void CycleModel()
        {
            string currentProvider = _providers[_providerIndex];
            string[] models = _providerModels[currentProvider];
            _modelIndex = (_modelIndex + 1) % models.Length;
            RefreshSettingsLabels();
            SendSettingsToHost();
        }

        public void AdjustThinkingEffort(float delta)
        {
            _thinkingEffort = Mathf.Clamp01(_thinkingEffort + delta);
            if (thinkingEffortSlider != null)
                thinkingEffortSlider.SetValueWithoutNotify(_thinkingEffort);
            RefreshSettingsLabels();
            SendSettingsToHost();
        }

        private void OnThinkingEffortChanged(float val)
        {
            _thinkingEffort = Mathf.Clamp01(val);
            RefreshSettingsLabels();
            SendSettingsToHost();
        }

        public void AdjustVoiceSpeed(float delta)
        {
            _voiceSpeed = Mathf.Clamp(_voiceSpeed + delta, 0.7f, 1.5f);
            if (voiceSpeedSlider != null)
                voiceSpeedSlider.SetValueWithoutNotify(_voiceSpeed);
            RefreshSettingsLabels();
            SendSettingsToHost();
        }

        private void OnVoiceSpeedChanged(float val)
        {
            _voiceSpeed = Mathf.Clamp(val, 0.7f, 1.5f);
            RefreshSettingsLabels();
            SendSettingsToHost();
        }

        private void RefreshSettingsLabels()
        {
            string provider = _providers[_providerIndex];
            string[] models = _providerModels[provider];
            string model = models[_modelIndex % models.Length];

            string displayProvider = provider switch
            {
                "ollama" => "Ollama (Local)",
                "anthropic" => "Anthropic",
                "openai" => "OpenAI",
                _ => provider
            };

            if (providerValueText != null)
                providerValueText.text = $"<b>Provider:</b> <color=#38BDF8>{displayProvider}</color>";
            if (modelValueText != null)
                modelValueText.text = $"<b>Model:</b> <color=#A5B4FC>{model}</color>";
            if (thinkingEffortValueText != null)
                thinkingEffortValueText.text = $"<b>Thinking Effort:</b> <color=#FBBF24>{Mathf.RoundToInt(_thinkingEffort * 100f)}%</color>";
            if (voiceSpeedValueText != null)
                voiceSpeedValueText.text = $"<b>Voice Speed:</b> <color=#34D399>{_voiceSpeed:F1}x</color>";
        }

        private void SendSettingsToHost()
        {
            if (wsClient == null) return;
            string provider = _providers[_providerIndex];
            string[] models = _providerModels[provider];
            string model = models[_modelIndex % models.Length];

            string json = $"{{\"type\":\"update_settings\",\"provider\":\"{provider}\",\"model\":\"{model}\",\"thinkingEffort\":{_thinkingEffort:F2},\"voiceSpeed\":{_voiceSpeed:F2}}}";
            wsClient.Send(json);
        }

        public void OnSettingsAck(SettingsAckMessage msg)
        {
            if (msg == null) return;
            _thinkingEffort = msg.thinkingEffort;
            _voiceSpeed = msg.voiceSpeed;
            RefreshSettingsLabels();
        }

        // ── Terminal Log Forwarding ────────────────────────────────────────

        public void OnLogStream(LogStreamMessage msg)
        {
            if (msg == null || string.IsNullOrEmpty(msg.text)) return;

            string color = msg.stream == "stderr" ? "#FF8888" : "#D1FAE5";
            foreach (var rawLine in msg.text.Split('\n'))
            {
                string line = rawLine.TrimEnd('\r');
                if (string.IsNullOrEmpty(line)) continue;
                string c = line.StartsWith("$ ") ? "#38BDF8" : color;
                _logLines.Add($"<color={c}>{Sanitize(line)}</color>");
                if (_logLines.Count > MaxLogLines)
                    _logLines.RemoveAt(0);
            }

            if (terminalLogText != null)
            {
                terminalLogText.text = string.Join("\n", _logLines);
            }
        }

        public void RequestGitStatus()
        {
            wsClient?.Send("{\"type\":\"command\",\"action\":\"run_shell\",\"payload\":{\"command\":\"git status --short --branch && git log -n 3 --oneline\"}}");
            ShowTerminalLogSubmenu();
        }

        public void ClearTerminalLogs()
        {
            _logLines.Clear();
            if (terminalLogText != null)
                terminalLogText.text = "<color=#64748B>Terminal logs cleared.</color>";
        }

        private static string Sanitize(string s) =>
            s?.Replace("<", "\u003C").Replace(">", "\u003E") ?? string.Empty;
    }
}
