using System.Collections;
using TMPro;
using UnityEngine;

namespace Skoven.Agent
{
    /// <summary>
    /// Secondary Helper Orb spawned by `spawn_agent(name, role, task)`.
    ///
    /// Visualizes delegated sub-agent work in 3D space:
    /// - Emerges from the central AgentOrb to a flanking slot
    /// - Displays a Status Badge (current tool activity) and Thought Bubble
    /// - Smoothly glides and merges back into the central AgentOrb upon completion
    /// </summary>
    public class SubAgentOrb : MonoBehaviour
    {
        public string agentId;
        public Transform coreSphere;
        public Transform orbitRing;
        public Renderer coreRenderer;
        public Renderer ringRenderer;

        public Canvas bubbleCanvas;
        public TextMeshProUGUI headerText;
        public TextMeshProUGUI statusBadgeText;
        public TextMeshProUGUI thoughtBubbleText;

        private Vector3 _targetPosition;
        private bool _merging;
        private Material _coreMat;
        private Material _ringMat;
        private Color _themeColor = new Color(0.68f, 0.35f, 0.98f, 1f);

        public void Initialize(string id, string agentName, string role, string task, Vector3 originPos, Vector3 slotPos, Color color)
        {
            agentId = id;
            transform.position = originPos;
            _targetPosition = slotPos;
            _themeColor = color;

            if (coreRenderer != null)
            {
                _coreMat = coreRenderer.material;
                _coreMat.color = _themeColor;
            }
            if (ringRenderer != null)
            {
                _ringMat = ringRenderer.material;
                _ringMat.color = new Color(_themeColor.r, _themeColor.g, _themeColor.b, 0.8f);
            }

            if (headerText != null)
                headerText.text = $"<b>{agentName}</b>  ·  <color=#C4B5FD>{role}</color>";
            if (statusBadgeText != null)
                statusBadgeText.text = $"<color=#38F594>[Starting]</color> {task}";
            if (thoughtBubbleText != null)
                thoughtBubbleText.text = $"<i>\"{task}\"</i>";

            if (bubbleCanvas != null)
                bubbleCanvas.transform.localRotation = Quaternion.Euler(0f, 180f, 0f);
        }

        public void UpdateStatus(string statusText, string thoughtText, string state)
        {
            Color stateCol = state switch
            {
                "thinking" => new Color(1.0f, 0.7f, 0.2f, 1f),
                "executing" => new Color(0.85f, 0.35f, 0.98f, 1f),
                "complete" => new Color(0.2f, 0.95f, 0.5f, 1f),
                "failed" => new Color(0.95f, 0.25f, 0.25f, 1f),
                _ => _themeColor
            };

            if (_coreMat != null) _coreMat.color = stateCol;

            if (statusBadgeText != null && !string.IsNullOrEmpty(statusText))
            {
                statusBadgeText.text = $"<color=#7DD3FC>{statusText}</color>";
            }
            if (thoughtBubbleText != null && !string.IsNullOrEmpty(thoughtText))
            {
                thoughtBubbleText.text = $"💭 <i>\"{thoughtText}\"</i>";
            }
        }

        public void MergeBackAndDismiss(AgentOrb mainOrb)
        {
            if (_merging) return;
            _merging = true;
            StartCoroutine(MergeRoutine(mainOrb));
        }

        private IEnumerator MergeRoutine(AgentOrb mainOrb)
        {
            Vector3 startPos = transform.position;
            Vector3 startScale = transform.localScale;
            float elapsed = 0f;
            float duration = 0.55f;

            while (elapsed < duration)
            {
                elapsed += Time.deltaTime;
                float t = Mathf.SmoothStep(0f, 1f, elapsed / duration);
                Vector3 dest = mainOrb != null ? mainOrb.transform.position : startPos;
                transform.position = Vector3.Lerp(startPos, dest, t);
                transform.localScale = Vector3.Lerp(startScale, startScale * 0.2f, t);
                yield return null;
            }

            if (mainOrb != null)
            {
                mainOrb.TriggerMergeFlash();
            }

            Destroy(gameObject);
        }

        private void Update()
        {
            if (!_merging)
            {
                Vector3 bob = new Vector3(0f, Mathf.Sin(Time.time * 2.8f) * 0.015f, 0f);
                transform.position = Vector3.Lerp(transform.position, _targetPosition + bob, Time.deltaTime * 5f);
            }

            if (orbitRing != null)
            {
                orbitRing.Rotate(new Vector3(0.5f, 1f, 0.3f), 140f * Time.deltaTime, Space.Self);
            }

            Camera cam = Camera.main;
            if (cam != null)
            {
                Vector3 toCam = cam.transform.position - transform.position;
                toCam.y = 0f;
                if (toCam.sqrMagnitude > 0.001f)
                {
                    transform.rotation = Quaternion.LookRotation(toCam);
                }
                if (bubbleCanvas != null)
                {
                    bubbleCanvas.transform.localRotation = Quaternion.Euler(0f, 180f, 0f);
                }
            }
        }
    }
}
