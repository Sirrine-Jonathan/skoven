using System;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;
using UnityEngine.Events;

namespace Skoven.Network
{
    /// <summary>
    /// Deserializes raw JSON messages from the companion app and routes
    /// them to the appropriate event listeners.
    /// </summary>
    public class MessageRouter : MonoBehaviour
    {
        [Header("Dependencies")]
        public WebSocketClient wsClient;

        // ── Events — subscribe in the Inspector or from other components ──

        public UnityEvent<HandshakeAckMessage> onHandshakeAck = new();
        public UnityEvent<PartialTranscriptMessage> onPartialTranscript = new();
        public UnityEvent<TranscriptAckMessage> onTranscriptAck = new();
        public UnityEvent<OrbStateMessage> onOrbState = new();
        public UnityEvent<AgentUpdateMessage> onAgentUpdate = new();
        public UnityEvent<PlanReadyMessage> onPlanReady = new();
        public UnityEvent<DiffReadyMessage> onDiffReady = new();
        public UnityEvent<VerifyResultMessage> onVerifyResult = new();
        public UnityEvent<CommitReadyMessage> onCommitReady = new();
        public UnityEvent<PrReadyMessage> onPrReady = new();
        public UnityEvent<AgentCompleteMessage> onAgentComplete = new();
        public UnityEvent<AgentErrorMessage> onAgentError = new();
        public UnityEvent<SessionStateMessage> onSessionState = new();
        public UnityEvent<SpeechMessage> onSpeech = new();
        public UnityEvent<PresentDocumentMessage> onPresentDocument = new();
        public UnityEvent<AskQuestionMessage> onAskQuestion = new();
        public UnityEvent<SubAgentSpawnMessage> onSubAgentSpawn = new();
        public UnityEvent<SubAgentUpdateMessage> onSubAgentUpdate = new();
        public UnityEvent<SubAgentDismissMessage> onSubAgentDismiss = new();
        public UnityEvent<LogStreamMessage> onLogStream = new();
        public UnityEvent<SettingsAckMessage> onSettingsAck = new();

        private void Awake()
        {
            if (wsClient == null)
                wsClient = FindFirstObjectByType<WebSocketClient>();

            if (wsClient != null)
                wsClient.OnMessageReceived += Route;
            else
                Debug.LogWarning("[MessageRouter] WebSocketClient not found in Awake; will retry in Start.");
        }

        private void Start()
        {
            if (wsClient == null)
            {
                wsClient = FindFirstObjectByType<WebSocketClient>();
                if (wsClient != null)
                {
                    wsClient.OnMessageReceived -= Route;
                    wsClient.OnMessageReceived += Route;
                }
                else
                {
                    Debug.LogError("[MessageRouter] WebSocketClient not found in scene. Message routing will not function.");
                }
            }
        }

        private void OnDestroy()
        {
            if (wsClient != null)
                wsClient.OnMessageReceived -= Route;
        }

        private void Route(string json)
        {
            if (json.Contains("\"_meta\":\"connected\"")) return; // internal sentinel

            try
            {
                var obj = JObject.Parse(json);
                var type = obj["type"]?.Value<string>();

                switch (type)
                {
                    case "handshake_ack":
                        onHandshakeAck?.Invoke(JsonConvert.DeserializeObject<HandshakeAckMessage>(json));
                        break;
                    case "partial_transcript":
                        onPartialTranscript?.Invoke(JsonConvert.DeserializeObject<PartialTranscriptMessage>(json));
                        break;
                    case "transcript_ack":
                        onTranscriptAck?.Invoke(JsonConvert.DeserializeObject<TranscriptAckMessage>(json));
                        break;
                    case "orb_state":
                        onOrbState?.Invoke(JsonConvert.DeserializeObject<OrbStateMessage>(json));
                        break;
                    case "agent_update":
                        onAgentUpdate?.Invoke(JsonConvert.DeserializeObject<AgentUpdateMessage>(json));
                        break;
                    case "plan_ready":
                        onPlanReady?.Invoke(JsonConvert.DeserializeObject<PlanReadyMessage>(json));
                        break;
                    case "diff_ready":
                        onDiffReady?.Invoke(JsonConvert.DeserializeObject<DiffReadyMessage>(json));
                        break;
                    case "verify_result":
                        onVerifyResult?.Invoke(JsonConvert.DeserializeObject<VerifyResultMessage>(json));
                        break;
                    case "commit_ready":
                        onCommitReady?.Invoke(JsonConvert.DeserializeObject<CommitReadyMessage>(json));
                        break;
                    case "pr_ready":
                        onPrReady?.Invoke(JsonConvert.DeserializeObject<PrReadyMessage>(json));
                        break;
                    case "agent_complete":
                        onAgentComplete?.Invoke(JsonConvert.DeserializeObject<AgentCompleteMessage>(json));
                        break;
                    case "agent_error":
                        onAgentError?.Invoke(JsonConvert.DeserializeObject<AgentErrorMessage>(json));
                        break;
                    case "session_state":
                        onSessionState?.Invoke(JsonConvert.DeserializeObject<SessionStateMessage>(json));
                        break;
                    case "speech":
                        onSpeech?.Invoke(JsonConvert.DeserializeObject<SpeechMessage>(json));
                        break;
                    case "present_document":
                        onPresentDocument?.Invoke(JsonConvert.DeserializeObject<PresentDocumentMessage>(json));
                        break;
                    case "ask_question":
                        onAskQuestion?.Invoke(JsonConvert.DeserializeObject<AskQuestionMessage>(json));
                        break;
                    case "subagent_spawn":
                        onSubAgentSpawn?.Invoke(JsonConvert.DeserializeObject<SubAgentSpawnMessage>(json));
                        break;
                    case "subagent_update":
                        onSubAgentUpdate?.Invoke(JsonConvert.DeserializeObject<SubAgentUpdateMessage>(json));
                        break;
                    case "subagent_dismiss":
                        onSubAgentDismiss?.Invoke(JsonConvert.DeserializeObject<SubAgentDismissMessage>(json));
                        break;
                    case "log_stream":
                        onLogStream?.Invoke(JsonConvert.DeserializeObject<LogStreamMessage>(json));
                        break;
                    case "settings_ack":
                        onSettingsAck?.Invoke(JsonConvert.DeserializeObject<SettingsAckMessage>(json));
                        break;
                    default:
                        Debug.LogWarning($"[Skoven] Unknown message type: {type}");
                        break;
                }
            }
            catch (Exception ex)
            {
                Debug.LogError($"[Skoven] Failed to route message: {ex.Message}\nJSON: {json}");
            }
        }
    }

    // ── Message types (mirrors protocol.ts) ──────────────────────────────

    [Serializable]
    public class HandshakeAckMessage
    {
        public string type;
        public string projectName;
        public string projectPath;
        public string branch;
        public CommitSummary[] recentCommits;
        public string status;
    }

    [Serializable]
    public class CommitSummary
    {
        public string hash;
        public string message;
        public string author;
        public string date;
    }

    [Serializable]
    public class PartialTranscriptMessage
    {
        public string type;
        public string text;
    }

    [Serializable]
    public class TranscriptAckMessage
    {
        public string type;
        public string text;
    }

    [Serializable]
    public class OrbStateMessage
    {
        public string type;
        public string state;
        public string statusText;
    }

    [Serializable]
    public class AgentUpdateMessage
    {
        public string type;
        public string stage;
        public string status;
        public string message;
        public long timestamp;
    }

    [Serializable]
    public class PlanStep
    {
        public int index;
        public string description;
        public string file;
    }

    [Serializable]
    public class PlanReadyMessage
    {
        public string type;
        public string task;
        public PlanStep[] steps;
        public string[] affectedFiles;
        public string estimatedScope;
        public bool awaitingApproval;
    }

    [Serializable]
    public class FileDiff
    {
        public string path;
        public string status;
        public string patch;
        public int additions;
        public int deletions;
    }

    [Serializable]
    public class DiffReadyMessage
    {
        public string type;
        public FileDiff[] diff;
        public string summary;
        public bool awaitingApproval;
    }

    [Serializable]
    public class VerifyStepResult
    {
        public string command;
        public int exitCode;
        public string output;
        public bool passed;
    }

    [Serializable]
    public class VerifyResultMessage
    {
        public string type;
        public bool passed;
        public VerifyStepResult[] results;
        public bool awaitingApproval;
    }

    [Serializable]
    public class CommitReadyMessage
    {
        public string type;
        public string message;
        public string branch;
        public int filesChanged;
        public bool awaitingApproval;
    }

    [Serializable]
    public class PrReadyMessage
    {
        public string type;
        public string url;
        public string title;
        public string body;
        public bool awaitingApproval;
    }

    [Serializable]
    public class AgentCompleteMessage
    {
        public string type;
        public string summary;
    }

    [Serializable]
    public class AgentErrorMessage
    {
        public string type;
        public string stage;
        public string message;
        public string suggestion;
    }

    [Serializable]
    public class SessionStateMessage
    {
        public string type;
        public string projectName;
        public string branch;
    }

    [Serializable]
    public class SpeechMessage
    {
        public string type;
        public string text;
        public string priority;
        public string audioUrl;
    }

    [Serializable]
    public class PresentDocumentMessage
    {
        public string type;
        public string docId;
        public string title;
        public string markdown;
    }

    [Serializable]
    public class AskQuestionMessage
    {
        public string type;
        public string questionId;
        public string prompt;
        public string[] options;
    }

    [Serializable]
    public class SubAgentSpawnMessage
    {
        public string type;
        public string agentId;
        public string name;
        public string role;
        public string task;
    }

    [Serializable]
    public class SubAgentUpdateMessage
    {
        public string type;
        public string agentId;
        public string statusText;
        public string thoughtText;
        public string state;
    }

    [Serializable]
    public class SubAgentDismissMessage
    {
        public string type;
        public string agentId;
    }

    [Serializable]
    public class LogStreamMessage
    {
        public string type;
        public string stream;
        public string text;
    }

    [Serializable]
    public class SettingsAckMessage
    {
        public string type;
        public string provider;
        public string model;
        public float thinkingEffort;
        public float voiceSpeed;
    }
}
