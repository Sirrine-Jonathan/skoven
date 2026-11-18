using System;
using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Networking;
using Skoven.Network;

namespace Skoven.Agent
{
    /// <summary>
    /// Host Kokoro-82M TTS Audio Player for Meta Quest.
    ///
    /// Downloads single-RIFF multi-sentence WAV audio from the Mac companion server
    /// (`GET /api/audio/:id` or `POST /api/tts`) via `UnityWebRequestMultimedia.GetAudioClip`
    /// and plays it through a Unity `AudioSource`.
    ///
    /// Drives `AgentOrb.AudioAmplitude` in real time so the central Orb's Speaking state
    /// (violet/blue core) pulses in sync with the spoken voice.
    /// </summary>
    public class TtsPlayer : MonoBehaviour
    {
        [Header("Dependencies")]
        public WebSocketClient wsClient;
        public AgentOrb agentOrb;

        [Header("Settings")]
        public float speechVolume = 1.0f;
        public bool ttsEnabled = true;

        public bool IsSpeaking => _speaking || (_audioSource != null && _audioSource.isPlaying);
        public float CurrentAmplitude { get; private set; }

        private AudioSource _audioSource;
        private readonly Queue<SpeechMessage> _queue = new();
        private bool _speaking;
        private Coroutine _playCoroutine;
        private readonly float[] _sampleWindow = new float[256];

        private void Awake()
        {
            if (wsClient == null)
                wsClient = FindFirstObjectByType<WebSocketClient>();
            if (agentOrb == null)
                agentOrb = FindFirstObjectByType<AgentOrb>();

            _audioSource = GetComponent<AudioSource>();
            if (_audioSource == null)
                _audioSource = gameObject.AddComponent<AudioSource>();

            _audioSource.spatialBlend = 0f; // 2D crisp head-relative voice
            _audioSource.playOnAwake = false;
            _audioSource.volume = speechVolume;
        }

        private void Update()
        {
            if (_audioSource != null && _audioSource.isPlaying)
            {
                _audioSource.GetOutputData(_sampleWindow, 0);
                float sumSq = 0f;
                for (int i = 0; i < _sampleWindow.Length; i++)
                {
                    float s = _sampleWindow[i];
                    sumSq += s * s;
                }
                CurrentAmplitude = Mathf.Sqrt(sumSq / _sampleWindow.Length);
                if (agentOrb != null)
                {
                    agentOrb.AudioAmplitude = CurrentAmplitude;
                }
            }
            else
            {
                CurrentAmplitude = 0f;
                if (agentOrb != null)
                {
                    agentOrb.AudioAmplitude = 0f;
                }
            }

            if (!_speaking && _queue.Count > 0)
            {
                SpeechMessage next = _queue.Dequeue();
                _playCoroutine = StartCoroutine(DownloadAndPlayRoutine(next));
            }
        }

        public void OnSpeech(SpeechMessage msg)
        {
            if (!ttsEnabled || msg == null || string.IsNullOrEmpty(msg.text)) return;

            if (msg.priority == "high")
            {
                _queue.Clear();
                Stop();
                _playCoroutine = StartCoroutine(DownloadAndPlayRoutine(msg));
            }
            else
            {
                _queue.Enqueue(msg);
            }
        }

        public void Stop()
        {
            if (_playCoroutine != null)
            {
                StopCoroutine(_playCoroutine);
                _playCoroutine = null;
            }
            if (_audioSource != null && _audioSource.isPlaying)
            {
                _audioSource.Stop();
            }
            _speaking = false;
            CurrentAmplitude = 0f;
            if (agentOrb != null)
            {
                agentOrb.AudioAmplitude = 0f;
            }
        }

        private IEnumerator DownloadAndPlayRoutine(SpeechMessage msg)
        {
            _speaking = true;

            if (agentOrb != null)
            {
                agentOrb.SetState(AgentOrb.OrbState.Speaking);
                agentOrb.SetAgentSubtitle(msg.text);
            }

            string baseUrl = wsClient != null ? wsClient.HttpBaseUrl : "http://127.0.0.1:8765";
            string url = !string.IsNullOrEmpty(msg.audioUrl)
                ? (msg.audioUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                    ? msg.audioUrl
                    : $"{baseUrl.TrimEnd('/')}/{msg.audioUrl.TrimStart('/')}")
                : null;

            AudioClip clip = null;

            if (!string.IsNullOrEmpty(url))
            {
                using UnityWebRequest req = UnityWebRequestMultimedia.GetAudioClip(url, AudioType.WAV);
                req.timeout = 15;
                yield return req.SendWebRequest();

                if (req.result == UnityWebRequest.Result.Success)
                {
                    clip = DownloadHandlerAudioClip.GetContent(req);
                }
                else
                {
                    Debug.LogWarning($"[TtsPlayer] Failed to download TTS audio from {url}: {req.error}");
                }
            }

            if (clip != null && _audioSource != null)
            {
                _audioSource.clip = clip;
                _audioSource.volume = speechVolume;
                _audioSource.Play();
                Debug.Log($"[TtsPlayer] Playing Kokoro TTS clip ({clip.length:F2}s, {clip.frequency}Hz): \"{msg.text}\"");

                while (_audioSource != null && _audioSource.isPlaying)
                {
                    yield return null;
                }

                Destroy(clip);
            }
            else
            {
                // Fallback wait so subtitle stays readable if audio couldn't be fetched
                float est = Mathf.Max(1.5f, msg.text.Split(' ').Length * 0.30f);
                yield return new WaitForSeconds(est);
            }

            _speaking = false;
            _playCoroutine = null;

            if (_queue.Count == 0 && agentOrb != null && agentOrb.CurrentState == AgentOrb.OrbState.Speaking)
            {
                agentOrb.SetState(AgentOrb.OrbState.Idle);
            }
        }
    }
}
