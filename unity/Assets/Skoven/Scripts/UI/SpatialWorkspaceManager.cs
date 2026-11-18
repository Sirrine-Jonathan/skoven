using System.Collections.Generic;
using System.Text.RegularExpressions;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using UnityEngine.XR.Interaction.Toolkit.Interactables;
using Skoven.Agent;
using Skoven.Network;
using Skoven.UI.Panels;

namespace Skoven.UI
{
    /// <summary>
    /// Manages dynamic 3D spatial tools in the Skoven AR/VR workspace:
    /// - `present_document(title, markdown)`: Floating grabbable 3D document cards
    /// - `ask_question(prompt, options)`: Interactive clickable button prompt cards
    /// - `spawn_agent(name, role, task)`: Secondary helper orbs with status badge & thought bubble
    /// </summary>
    public class SpatialWorkspaceManager : MonoBehaviour
    {
        [Header("Dependencies")]
        public WebSocketClient wsClient;
        public AgentOrb mainOrb;
        public TMP_FontAsset regularFont;
        public TMP_FontAsset boldFont;
        public TMP_FontAsset monoFont;

        private readonly Dictionary<string, GameObject> _documentCards = new();
        private readonly Dictionary<string, GameObject> _questionCards = new();
        private readonly Dictionary<string, SubAgentOrb> _subAgents = new();
        private int _docSlotIndex;

        private void Awake()
        {
            if (wsClient == null)
                wsClient = FindFirstObjectByType<WebSocketClient>();
            if (mainOrb == null)
                mainOrb = FindFirstObjectByType<AgentOrb>();

            if (regularFont == null)
                regularFont = Resources.Load<TMP_FontAsset>("Fonts & Materials/LiberationSans SDF");
        }

        // ── 1. present_document(title, markdown) ───────────────────────────

        public void OnPresentDocument(PresentDocumentMessage msg)
        {
            if (msg == null) return;
            string docId = string.IsNullOrEmpty(msg.docId) ? $"doc-{Time.time}" : msg.docId;

            if (_documentCards.TryGetValue(docId, out GameObject existing) && existing != null)
            {
                Destroy(existing);
            }

            // Place cards in comfortable slots around the central orb
            float xOffset = (_docSlotIndex % 2 == 0) ? -0.68f : 0.68f;
            float yOffset = 1.35f + ((_docSlotIndex / 2) % 2) * 0.12f;
            float yaw = (xOffset < 0f) ? 20f : -20f;
            _docSlotIndex++;

            Vector3 spawnPos = new Vector3(xOffset, yOffset, 1.35f);
            GameObject cardGO = new GameObject($"DocumentCard_{docId}");
            cardGO.transform.SetParent(transform, false);
            cardGO.transform.position = spawnPos;
            // Face the camera and rotate Canvas by Euler(0, 180, 0) so text is un-mirrored
            cardGO.transform.rotation = Quaternion.Euler(0f, 180f + yaw, 0f) * Quaternion.Euler(0f, 180f, 0f);
            cardGO.layer = LayerMask.NameToLayer("UI");

            Canvas canvas = cardGO.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.WorldSpace;
            if (Camera.main != null) canvas.worldCamera = Camera.main;
            cardGO.AddComponent<GraphicRaycaster>();

            RectTransform rect = cardGO.GetComponent<RectTransform>();
            Vector2 cardSize = new Vector2(680f, 520f);
            rect.sizeDelta = cardSize;
            rect.localScale = new Vector3(0.0012f, 0.0012f, 0.0012f);

            BoxCollider col = cardGO.AddComponent<BoxCollider>();
            col.size = new Vector3(cardSize.x, cardSize.y, 12f);

            var grab = cardGO.AddComponent<XRGrabInteractable>();
            grab.movementType = XRBaseInteractable.MovementType.Instantaneous;
            var rb = cardGO.GetComponent<Rigidbody>();
            if (rb != null)
            {
                rb.useGravity = false;
                rb.isKinematic = true;
            }

            FloatingPanel fp = cardGO.AddComponent<FloatingPanel>();
            fp.defaultLocalPosition = spawnPos;
            fp.defaultLocalEuler = cardGO.transform.localEulerAngles;
            fp.defaultScale = rect.localScale;

            // Card background
            CreateImage(cardGO.transform, "Background", Vector2.zero, cardSize, new Color(0.07f, 0.09f, 0.14f, 0.96f), stretch: true);
            // Top accent bar
            CreateImage(cardGO.transform, "HeaderBar", new Vector2(0f, 232f), new Vector2(cardSize.x, 54f), new Color(0.14f, 0.28f, 0.48f, 0.98f));

            // Title
            var titleTmp = CreateTMP(cardGO.transform, "Title", $"📄 <b>{msg.title}</b>", 20f, new Vector2(540f, 44f), new Vector2(-50f, 232f), boldFont ?? regularFont);
            titleTmp.alignment = TextAlignmentOptions.MidlineLeft;

            // Close button
            Button closeBtn = CreateButton(cardGO.transform, "CloseBtn", "✕ Close", new Vector2(105f, 38f), new Vector2(272f, 232f), new Color(0.75f, 0.22f, 0.25f, 0.95f));
            closeBtn.onClick.AddListener(() =>
            {
                _documentCards.Remove(docId);
                Destroy(cardGO);
            });

            // Formatted markdown content
            string richMarkdown = ConvertMarkdownToTmp(msg.markdown ?? "");
            var bodyTmp = CreateTMP(cardGO.transform, "Body", richMarkdown, 16.5f, new Vector2(630f, 400f), new Vector2(0f, -15f), regularFont);
            bodyTmp.alignment = TextAlignmentOptions.TopLeft;
            bodyTmp.overflowMode = TextOverflowModes.Truncate;

            // Footer hint
            var footerTmp = CreateTMP(cardGO.transform, "FooterHint", "<color=#7DD3FC>Hold [Left Grip] to grab & reposition card in 3D space</color>", 13f, new Vector2(620f, 26f), new Vector2(0f, -238f), regularFont);
            footerTmp.alignment = TextAlignmentOptions.Center;

            _documentCards[docId] = cardGO;
            Debug.Log($"[SpatialWorkspace] Spawned Document Card '{msg.title}' ({docId})");
        }

        // ── 2. ask_question(prompt, options) ───────────────────────────────

        public void OnAskQuestion(AskQuestionMessage msg)
        {
            if (msg == null) return;
            string qId = string.IsNullOrEmpty(msg.questionId) ? $"q-{Time.time}" : msg.questionId;

            if (_questionCards.TryGetValue(qId, out GameObject existing) && existing != null)
            {
                Destroy(existing);
            }

            Vector3 spawnPos = new Vector3(0f, 0.92f, 1.25f);
            GameObject cardGO = new GameObject($"QuestionCard_{qId}");
            cardGO.transform.SetParent(transform, false);
            cardGO.transform.position = spawnPos;
            // Face the camera with Euler(0, 180, 0) flip so text is un-mirrored
            cardGO.transform.rotation = Quaternion.Euler(8f, 180f, 0f) * Quaternion.Euler(0f, 180f, 0f);
            cardGO.layer = LayerMask.NameToLayer("UI");

            Canvas canvas = cardGO.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.WorldSpace;
            if (Camera.main != null) canvas.worldCamera = Camera.main;
            cardGO.AddComponent<GraphicRaycaster>();

            RectTransform rect = cardGO.GetComponent<RectTransform>();
            Vector2 cardSize = new Vector2(660f, 250f);
            rect.sizeDelta = cardSize;
            rect.localScale = new Vector3(0.0012f, 0.0012f, 0.0012f);

            BoxCollider col = cardGO.AddComponent<BoxCollider>();
            col.size = new Vector3(cardSize.x, cardSize.y, 10f);

            FloatingPanel fp = cardGO.AddComponent<FloatingPanel>();
            fp.defaultLocalPosition = spawnPos;
            fp.defaultLocalEuler = cardGO.transform.localEulerAngles;
            fp.defaultScale = rect.localScale;

            CreateImage(cardGO.transform, "Background", Vector2.zero, cardSize, new Color(0.09f, 0.11f, 0.18f, 0.97f), stretch: true);
            CreateImage(cardGO.transform, "TopAccent", new Vector2(0f, 118f), new Vector2(cardSize.x, 12f), new Color(0.28f, 0.65f, 1.0f, 1f));

            var promptTmp = CreateTMP(cardGO.transform, "PromptText", $"<b>{msg.prompt}</b>", 20f, new Vector2(610f, 90f), new Vector2(0f, 42f), boldFont ?? regularFont);
            promptTmp.alignment = TextAlignmentOptions.Center;

            string[] options = (msg.options != null && msg.options.Length > 0)
                ? msg.options
                : new[] { "Approve", "Revise", "Cancel" };

            int count = Mathf.Min(options.Length, 4);
            float btnWidth = (580f - (count - 1) * 18f) / count;
            float startX = -((count - 1) * (btnWidth + 18f)) * 0.5f;

            for (int i = 0; i < count; i++)
            {
                string optLabel = options[i];
                float xPos = startX + i * (btnWidth + 18f);

                Color btnCol = i switch
                {
                    0 => new Color(0.16f, 0.72f, 0.38f, 0.96f), // Emerald Approve
                    1 => new Color(0.22f, 0.52f, 0.88f, 0.96f), // Blue Revise / Option 2
                    _ => new Color(0.78f, 0.25f, 0.28f, 0.96f), // Red Cancel / Option 3
                };

                Button optBtn = CreateButton(cardGO.transform, $"Option_{i}_{optLabel}", $"<b>{optLabel}</b>", new Vector2(btnWidth, 56f), new Vector2(xPos, -52f), btnCol);
                string capturedOpt = optLabel;
                optBtn.onClick.AddListener(() =>
                {
                    SubmitQuestionAnswer(qId, capturedOpt);
                });
            }

            var hintTmp = CreateTMP(cardGO.transform, "VoiceHint", "<color=#94A3B8>Click with Laser Ray + Trigger, or speak your choice aloud</color>", 13f, new Vector2(600f, 24f), new Vector2(0f, -104f), regularFont);
            hintTmp.alignment = TextAlignmentOptions.Center;

            _questionCards[qId] = cardGO;
            Debug.Log($"[SpatialWorkspace] Spawned Question Card '{msg.prompt}' ({qId})");
        }

        public void SubmitQuestionAnswer(string questionId, string selectedOption)
        {
            if (wsClient != null)
            {
                string escapedId = EscapeJson(questionId ?? "");
                string escapedOpt = EscapeJson(selectedOption ?? "");
                wsClient.Send($"{{\"type\":\"answer_question\",\"questionId\":\"{escapedId}\",\"selectedOption\":\"{escapedOpt}\"}}");
            }

            if (_questionCards.TryGetValue(questionId, out GameObject card) && card != null)
            {
                _questionCards.Remove(questionId);
                Destroy(card);
            }
            Debug.Log($"[SpatialWorkspace] Answered Question {questionId} -> '{selectedOption}'");
        }

        // ── 3. spawn_agent(name, role, task) ───────────────────────────────

        public void OnSubAgentSpawn(SubAgentSpawnMessage msg)
        {
            if (msg == null) return;
            string id = string.IsNullOrEmpty(msg.agentId) ? $"subagent-{Time.time}" : msg.agentId;

            if (_subAgents.TryGetValue(id, out SubAgentOrb existing) && existing != null)
            {
                Destroy(existing.gameObject);
                _subAgents.Remove(id);
            }

            int idx = _subAgents.Count;
            Vector3 origin = mainOrb != null ? mainOrb.transform.position : new Vector3(0f, 1.35f, 1.5f);
            float xDir = (idx % 2 == 0) ? -0.46f : 0.46f;
            float yOff = 0.14f + (idx / 2) * 0.16f;
            Vector3 slotPos = origin + new Vector3(xDir, yOff, -0.05f);

            Color[] palette =
            {
                new Color(0.68f, 0.35f, 0.98f, 1f), // Purple
                new Color(1.0f, 0.55f, 0.18f, 1f),  // Orange
                new Color(0.2f, 0.88f, 0.75f, 1f),  // Teal
            };
            Color orbCol = palette[idx % palette.Length];

            SubAgentOrb helper = BuildSubAgentOrbObject(id);
            helper.Initialize(id, msg.name ?? "Helper", msg.role ?? "Sub-Agent", msg.task ?? "Executing task...", origin, slotPos, orbCol);
            _subAgents[id] = helper;
            Debug.Log($"[SpatialWorkspace] Spawned Sub-Agent Orb '{msg.name}' ({id})");
        }

        public void OnSubAgentUpdate(SubAgentUpdateMessage msg)
        {
            if (msg == null || string.IsNullOrEmpty(msg.agentId)) return;
            if (_subAgents.TryGetValue(msg.agentId, out SubAgentOrb helper) && helper != null)
            {
                helper.UpdateStatus(msg.statusText, msg.thoughtText, msg.state);
            }
        }

        public void OnSubAgentDismiss(SubAgentDismissMessage msg)
        {
            if (msg == null || string.IsNullOrEmpty(msg.agentId)) return;
            if (_subAgents.TryGetValue(msg.agentId, out SubAgentOrb helper) && helper != null)
            {
                _subAgents.Remove(msg.agentId);
                helper.MergeBackAndDismiss(mainOrb);
            }
        }

        private SubAgentOrb BuildSubAgentOrbObject(string id)
        {
            GameObject root = new GameObject($"SubAgentOrb_{id}");
            root.transform.SetParent(transform, false);

            SubAgentOrb comp = root.AddComponent<SubAgentOrb>();

            // Core sphere
            GameObject sphere = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            sphere.name = "HelperCore";
            sphere.transform.SetParent(root.transform, false);
            sphere.transform.localScale = new Vector3(0.11f, 0.11f, 0.11f);
            Destroy(sphere.GetComponent<Collider>());
            Renderer sRend = sphere.GetComponent<Renderer>();
            sRend.material = new Material(Shader.Find("Universal Render Pipeline/Lit") ?? Shader.Find("Standard"));
            comp.coreSphere = sphere.transform;
            comp.coreRenderer = sRend;

            // Orbit ring
            GameObject ring = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
            ring.name = "HelperRing";
            ring.transform.SetParent(root.transform, false);
            ring.transform.localScale = new Vector3(0.17f, 0.004f, 0.17f);
            Destroy(ring.GetComponent<Collider>());
            Renderer rRend = ring.GetComponent<Renderer>();
            rRend.material = new Material(Shader.Find("Sprites/Default") ?? Shader.Find("UI/Default"));
            comp.orbitRing = ring.transform;
            comp.ringRenderer = rRend;

            // Floating Status Badge & Thought Bubble Canvas (rotated Euler(0, 180, 0) relative to camera-facing orb)
            GameObject canvasGO = new GameObject("BubbleCanvas");
            canvasGO.transform.SetParent(root.transform, false);
            canvasGO.transform.localPosition = new Vector3(0f, 0.16f, 0f);
            canvasGO.transform.localRotation = Quaternion.Euler(0f, 180f, 0f);
            canvasGO.layer = LayerMask.NameToLayer("UI");

            Canvas canvas = canvasGO.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.WorldSpace;
            RectTransform cRect = canvasGO.GetComponent<RectTransform>();
            cRect.sizeDelta = new Vector2(360f, 130f);
            cRect.localScale = new Vector3(0.0009f, 0.0009f, 0.0009f);
            comp.bubbleCanvas = canvas;

            CreateImage(canvasGO.transform, "BubbleBg", Vector2.zero, new Vector2(360f, 130f), new Color(0.08f, 0.1f, 0.16f, 0.92f), stretch: true);

            comp.headerText = CreateTMP(canvasGO.transform, "Header", "<b>Helper Agent</b>", 16f, new Vector2(340f, 28f), new Vector2(0f, 42f), boldFont ?? regularFont);
            comp.headerText.alignment = TextAlignmentOptions.Center;

            comp.statusBadgeText = CreateTMP(canvasGO.transform, "StatusBadge", "[Working...]", 14.5f, new Vector2(340f, 32f), new Vector2(0f, 8f), monoFont ?? regularFont);
            comp.statusBadgeText.alignment = TextAlignmentOptions.Center;

            comp.thoughtBubbleText = CreateTMP(canvasGO.transform, "ThoughtBubble", "💭 Analyzing...", 13.5f, new Vector2(340f, 42f), new Vector2(0f, -32f), regularFont);
            comp.thoughtBubbleText.alignment = TextAlignmentOptions.Center;

            return comp;
        }

        // ── UI Helpers ─────────────────────────────────────────────────────

        private static Image CreateImage(Transform parent, string name, Vector2 anchoredPos, Vector2 size, Color color, bool stretch = false)
        {
            GameObject go = new GameObject(name);
            go.transform.SetParent(parent, false);
            go.layer = LayerMask.NameToLayer("UI");
            Image img = go.AddComponent<Image>();
            img.color = color;
            RectTransform rt = go.GetComponent<RectTransform>();
            rt.localScale = Vector3.one;
            if (stretch)
            {
                rt.anchorMin = Vector2.zero;
                rt.anchorMax = Vector2.one;
                rt.offsetMin = Vector2.zero;
                rt.offsetMax = Vector2.zero;
            }
            else
            {
                rt.sizeDelta = size;
                rt.anchoredPosition = anchoredPos;
            }
            return img;
        }

        private Button CreateButton(Transform parent, string name, string label, Vector2 size, Vector2 anchoredPos, Color bgColor)
        {
            GameObject go = new GameObject(name);
            go.transform.SetParent(parent, false);
            go.layer = LayerMask.NameToLayer("UI");

            RectTransform rt = go.AddComponent<RectTransform>();
            rt.localScale = Vector3.one;
            rt.sizeDelta = size;
            rt.anchoredPosition = anchoredPos;
            rt.localPosition = new Vector3(anchoredPos.x, anchoredPos.y, -1f);

            Image img = go.AddComponent<Image>();
            img.color = bgColor;

            Button btn = go.AddComponent<Button>();
            var colors = btn.colors;
            colors.highlightedColor = bgColor * 1.25f;
            colors.pressedColor = bgColor * 0.8f;
            btn.colors = colors;

            BoxCollider col = go.AddComponent<BoxCollider>();
            col.size = new Vector3(size.x, size.y, 15f);

            var txt = CreateTMP(go.transform, "Label", label, 16f, size, Vector2.zero, boldFont ?? regularFont);
            txt.alignment = TextAlignmentOptions.Center;
            return btn;
        }

        private static TextMeshProUGUI CreateTMP(Transform parent, string name, string text, float fontSize, Vector2 size, Vector2 anchoredPos, TMP_FontAsset font)
        {
            GameObject go = new GameObject(name);
            go.transform.SetParent(parent, false);
            go.layer = LayerMask.NameToLayer("UI");

            TextMeshProUGUI tmp = go.AddComponent<TextMeshProUGUI>();
            if (font != null) tmp.font = font;
            tmp.text = text;
            tmp.fontSize = fontSize;
            tmp.color = Color.white;
            tmp.richText = true;

            RectTransform rt = go.GetComponent<RectTransform>();
            rt.localScale = Vector3.one;
            rt.sizeDelta = size;
            rt.anchoredPosition = anchoredPos;
            rt.localPosition = new Vector3(anchoredPos.x, anchoredPos.y, 0f);
            return tmp;
        }

        private static string ConvertMarkdownToTmp(string md)
        {
            if (string.IsNullOrEmpty(md)) return "";
            string s = md;
            s = Regex.Replace(s, @"^###\s+(.+)$", "<size=112%><b><color=#7DD3FC>$1</color></b></size>", RegexOptions.Multiline);
            s = Regex.Replace(s, @"^##\s+(.+)$", "<size=122%><b><color=#38BDF8>$1</color></b></size>", RegexOptions.Multiline);
            s = Regex.Replace(s, @"^#\s+(.+)$", "<size=135%><b><color=#F8FAFC>$1</color></b></size>", RegexOptions.Multiline);
            s = Regex.Replace(s, @"\*\*(.+?)\*\*", "<b>$1</b>");
            s = Regex.Replace(s, @"`([^`\n]+)`", "<color=#FDE047>$1</color>");
            s = s.Replace("```", "");
            return s;
        }

        private static string EscapeJson(string s) =>
            s.Replace("\\", "\\\\").Replace("\"", "\\\"");
    }
}
