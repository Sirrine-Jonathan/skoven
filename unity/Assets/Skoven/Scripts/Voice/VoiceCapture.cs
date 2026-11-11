using System;
using System.Collections;
using System.IO;
using Newtonsoft.Json.Linq;
using UnityEngine;
using UnityEngine.Networking;
using Skoven.Agent;
using Skoven.Network;

namespace Skoven.Voice
{
    /// <summary>
    /// Captures microphone audio on Push-to-Talk ('A' button on right controller):
    /// - Plays `chime_start.wav` immediately when 'A' is pressed and opens the mic.
    /// - Streams partial WAV audio every ~500ms to host Faster-Whisper (`POST /api/stt`)
    ///   so the developer's words appear in the subtitle box in real time (`[You]: <words...>`).
    /// - On 'A' release, captures 140ms trailing padding before ending mic recording.
    /// - Discards any recording shorter than 450ms or with RMS silence < 0.015 without sending an empty turn.
    /// - Plays `chime_stop.wav` on valid release and sends final WAV to the companion server.
    /// - Plays `chime_error.wav` on network or transcription failure.
    /// </summary>
    public class VoiceCapture : MonoBehaviour
    {
        [Header("Dependencies")]
        public WebSocketClient wsClient;
        public AgentOrb agentOrb;
        public TtsPlayer ttsPlayer;

        [Header("Audio Chimes")]
        public AudioClip chimeStart;
        public AudioClip chimeStop;
        public AudioClip chimeError;

        [Header("Settings")]
        [Tooltip("Sample rate sent to the companion app STT backend.")]
        public int sampleRate = 16000;

        [Tooltip("Interval in seconds between live partial STT uploads (~500ms).")]
        public float partialPollIntervalSec = 0.50f;

        [Tooltip("Trailing audio padding in seconds after 'A' button release (140ms).")]
        public float trailingPaddingSec = 0.14f;

        [Tooltip("Minimum valid recording duration in seconds (450ms).")]
        public float minRecordingDurationSec = 0.45f;

        [Tooltip("Minimum RMS threshold to accept speech (0.015).")]
        public float minRmsThreshold = 0.015f;

        public bool IsRecording => _isRecording;

        private AudioSource _chimeSource;
        private AudioClip _micClip;
        private string _deviceName;
        private bool _isRecording;
        private float _recordStartTime;
        private Coroutine _liveStreamingCoroutine;
        private Coroutine _paddingStopCoroutine;

        // ── Unity lifecycle ────────────────────────────────────────────────

        private void Awake()
        {
            if (wsClient == null)
                wsClient = FindFirstObjectByType<WebSocketClient>();
            if (agentOrb == null)
                agentOrb = FindFirstObjectByType<AgentOrb>();
            if (ttsPlayer == null)
                ttsPlayer = FindFirstObjectByType<TtsPlayer>();

            _chimeSource = gameObject.AddComponent<AudioSource>();
            _chimeSource.spatialBlend = 0f; // 2D head-relative
            _chimeSource.playOnAwake = false;

            LoadChimeClips();
        }

        private void Start()
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            if (!UnityEngine.Android.Permission.HasUserAuthorizedPermission(UnityEngine.Android.Permission.Microphone))
            {
                UnityEngine.Android.Permission.RequestUserPermission(UnityEngine.Android.Permission.Microphone);
            }
#endif
            InitMicrophone();
        }

        private void LoadChimeClips()
        {
            if (chimeStart == null)
                chimeStart = Resources.Load<AudioClip>("Audio/chime_start");
            if (chimeStop == null)
                chimeStop = Resources.Load<AudioClip>("Audio/chime_stop");
            if (chimeError == null)
                chimeError = Resources.Load<AudioClip>("Audio/chime_error");

            // Fallback procedural synthesis if Resources are missing in Editor
            if (chimeStart == null)
                chimeStart = SynthesizeTwoTone("chime_start", 520f, 740f, 0.08f, 0.11f, 0.72f);
            if (chimeStop == null)
                chimeStop = SynthesizeTwoTone("chime_stop", 740f, 540f, 0.07f, 0.10f, 0.65f);
            if (chimeError == null)
                chimeError = SynthesizeErrorTone("chime_error", 240f, 180f, 0.24f, 0.7f);
        }

        private void InitMicrophone()
        {
            if (Microphone.devices.Length > 0)
            {
                _deviceName = Microphone.devices[0];
                Debug.Log($"[Skoven] Using microphone: {_deviceName}");
            }
            else
            {
                Debug.LogWarning("[Skoven] No microphone devices currently enumerated.");
            }
        }

        private void OnDestroy()
        {
            if (_isRecording && !string.IsNullOrEmpty(_deviceName))
            {
                Microphone.End(_deviceName);
                _isRecording = false;
            }
        }

        // ── Public API ─────────────────────────────────────────────────────

        public void StartCapture()
        {
            OnPttDown();
        }

        public void StopCapture()
        {
            OnPttUp();
        }

        /// <summary>
        /// Called immediately when 'A' button is pressed.
        /// Plays chime_start.wav, opens microphone, sets Orb to Listening,
        /// and begins 500ms real-time partial STT streaming.
        /// </summary>
        public void OnPttDown()
        {
            if (_isRecording) return;

            if (_paddingStopCoroutine != null)
            {
                StopCoroutine(_paddingStopCoroutine);
                _paddingStopCoroutine = null;
            }

            // Interrupt any active TTS playback (barge-in)
            if (ttsPlayer != null && ttsPlayer.IsSpeaking)
            {
                ttsPlayer.Stop();
            }

            if (string.IsNullOrEmpty(_deviceName))
            {
                InitMicrophone();
                if (string.IsNullOrEmpty(_deviceName))
                {
                    Debug.LogWarning("[Skoven] Cannot start capture: no microphone available.");
                    PlayErrorChime();
                    return;
                }
            }

            // Play chime_start.wav immediately
            if (chimeStart != null && _chimeSource != null)
            {
                _chimeSource.PlayOneShot(chimeStart, 0.8f);
            }

            // Record into a 30-second clip at 16 kHz
            _micClip = Microphone.Start(_deviceName, loop: true, lengthSec: 30, frequency: sampleRate);
            if (_micClip == null)
            {
                Debug.LogWarning("[Skoven] Microphone.Start returned null.");
                PlayErrorChime();
                return;
            }

            _recordStartTime = Time.realtimeSinceStartup;
            _isRecording = true;

            if (agentOrb != null)
            {
                agentOrb.SetState(AgentOrb.OrbState.Listening);
                agentOrb.SetLiveUserTranscript("Listening...");
            }

            _liveStreamingCoroutine = StartCoroutine(StreamLivePartialStt());
            Debug.Log("[Skoven] PTT Down ('A' pressed) -> chime_start.wav played, mic recording started.");
        }

        /// <summary>
        /// Called when 'A' button is released.
        /// Waits 140ms trailing padding before stopping the microphone.
        /// </summary>
        public void OnPttUp()
        {
            if (!_isRecording || _paddingStopCoroutine != null) return;
            _paddingStopCoroutine = StartCoroutine(OnPttUpWithPadding());
        }

        public void PlayErrorChime()
        {
            if (chimeError != null && _chimeSource != null)
            {
                _chimeSource.PlayOneShot(chimeError, 0.85f);
            }
        }

        // ── Coroutines: 500ms Live Partial STT & 140ms Trailing Padding ───

        private IEnumerator StreamLivePartialStt()
        {
            // Wait for mic write head to advance
            while (_isRecording && Microphone.GetPosition(_deviceName) <= 0)
            {
                yield return null;
            }

            while (_isRecording)
            {
                yield return new WaitForSecondsRealtime(partialPollIntervalSec);
                if (!_isRecording || _micClip == null) yield break;

                int pos = Microphone.GetPosition(_deviceName);
                if (pos > (int)(sampleRate * 0.30f))
                {
                    float[] monoSamples = ExtractMonoSamples(_micClip, pos);
                    float rms = ComputeRms(monoSamples);
                    if (rms >= minRmsThreshold * 0.6f)
                    {
                        byte[] partialWav = EncodeWav(monoSamples, sampleRate);
                        StartCoroutine(PostPartialSttHttp(partialWav));
                    }
                }
            }
        }

        private IEnumerator PostPartialSttHttp(byte[] wavBytes)
        {
            if (wsClient == null || wavBytes == null || wavBytes.Length == 0) yield break;

            string url = $"{wsClient.HttpBaseUrl}/api/stt";
            using UnityWebRequest req = new UnityWebRequest(url, UnityWebRequest.kHttpVerbPOST);
            req.uploadHandler = new UploadHandlerRaw(wavBytes);
            req.downloadHandler = new DownloadHandlerBuffer();
            req.SetRequestHeader("Content-Type", "audio/wav");
            req.timeout = 3;

            yield return req.SendWebRequest();

            if (req.result == UnityWebRequest.Result.Success && req.downloadHandler != null)
            {
                string body = req.downloadHandler.text;
                if (!string.IsNullOrEmpty(body))
                {
                    try
                    {
                        var json = JObject.Parse(body);
                        string transcript = json["transcript"]?.Value<string>()?.Trim();
                        if (!string.IsNullOrEmpty(transcript) && _isRecording && agentOrb != null)
                        {
                            agentOrb.SetLiveUserTranscript(transcript);
                        }
                    }
                    catch
                    {
                        // Ignore partial parse errors
                    }
                }
            }
        }

        private IEnumerator OnPttUpWithPadding()
        {
            // 140ms trailing padding to prevent cutting off the last syllable
            yield return new WaitForSecondsRealtime(trailingPaddingSec);

            if (_liveStreamingCoroutine != null)
            {
                StopCoroutine(_liveStreamingCoroutine);
                _liveStreamingCoroutine = null;
            }

            int finalPos = !string.IsNullOrEmpty(_deviceName) ? Microphone.GetPosition(_deviceName) : 0;
            if (!string.IsNullOrEmpty(_deviceName))
            {
                Microphone.End(_deviceName);
            }

            AudioClip recordedClip = _micClip;
            _micClip = null;
            _isRecording = false;
            _paddingStopCoroutine = null;

            float duration = Time.realtimeSinceStartup - _recordStartTime;
            int minSamples = (int)(sampleRate * minRecordingDurationSec);

            // Gate 1: Discard any recording shorter than 450ms (accidental taps or speech dismissals)
            if (recordedClip == null || duration < minRecordingDurationSec || finalPos < minSamples)
            {
                Debug.Log($"[Skoven] Discarding short recording ({duration:F2}s < {minRecordingDurationSec:F2}s).");
                if (agentOrb != null)
                {
                    agentOrb.SetState(AgentOrb.OrbState.Idle);
                }
                yield break;
            }

            float[] monoSamples = ExtractMonoSamples(recordedClip, finalPos);
            float rms = ComputeRms(monoSamples);

            // Gate 2: Discard any recording with RMS silence < 0.015 without sending an empty turn
            if (rms < minRmsThreshold)
            {
                Debug.Log($"[Skoven] Discarding silent recording (RMS={rms:F4} < {minRmsThreshold:F4}).");
                if (agentOrb != null)
                {
                    agentOrb.SetState(AgentOrb.OrbState.Idle);
                }
                yield break;
            }

            // Check network connectivity before dispatching turn
            if (wsClient == null || !wsClient.IsConnected)
            {
                Debug.LogWarning("[Skoven] Cannot send voice turn: Companion WebSocket is offline.");
                PlayErrorChime();
                if (agentOrb != null)
                {
                    agentOrb.SetState(AgentOrb.OrbState.Idle, "<color=#FF6B6B>● OFFLINE</color>  ·  Start Companion on Port 8765");
                }
                yield break;
            }

            // Valid release -> Play chime_stop.wav
            if (chimeStop != null && _chimeSource != null)
            {
                _chimeSource.PlayOneShot(chimeStop, 0.78f);
            }

            if (agentOrb != null)
            {
                agentOrb.SetState(AgentOrb.OrbState.Thinking);
            }

            // Send final WAV over WebSocket
            byte[] finalWav = EncodeWav(monoSamples, sampleRate);
            string b64 = Convert.ToBase64String(finalWav);
            string json = $"{{\"type\":\"audio_chunk\",\"data\":\"{b64}\",\"isFinal\":true}}";
            wsClient.Send(json);

            Debug.Log($"[Skoven] PTT Up valid ({duration:F2}s, RMS={rms:F3}, {finalWav.Length} bytes) -> chime_stop.wav played, turn sent.");
        }

        // ── Audio Utility Methods ──────────────────────────────────────────

        private static float[] ExtractMonoSamples(AudioClip clip, int frameCount)
        {
            int safeFrames = Mathf.Clamp(frameCount, 1, clip.samples);
            int channels = Mathf.Max(1, clip.channels);
            float[] raw = new float[safeFrames * channels];
            clip.GetData(raw, 0);

            if (channels == 1) return raw;

            float[] mono = new float[safeFrames];
            for (int i = 0; i < safeFrames; i++)
            {
                float sum = 0f;
                for (int c = 0; c < channels; c++)
                {
                    sum += raw[i * channels + c];
                }
                mono[i] = sum / channels;
            }
            return mono;
        }

        public static float ComputeRms(float[] samples)
        {
            if (samples == null || samples.Length == 0) return 0f;
            double sumSq = 0.0;
            for (int i = 0; i < samples.Length; i++)
            {
                double s = samples[i];
                sumSq += s * s;
            }
            return (float)Math.Sqrt(sumSq / samples.Length);
        }

        public static byte[] EncodeWav(float[] samples, int sampleRate)
        {
            samples ??= Array.Empty<float>();
            using var stream = new MemoryStream(44 + samples.Length * 2);
            using var writer = new BinaryWriter(stream);

            int dataBytes = samples.Length * 2;
            writer.Write(new[] { 'R', 'I', 'F', 'F' });
            writer.Write(36 + dataBytes);
            writer.Write(new[] { 'W', 'A', 'V', 'E' });
            writer.Write(new[] { 'f', 'm', 't', ' ' });
            writer.Write(16);
            writer.Write((short)1); // PCM
            writer.Write((short)1); // Mono
            writer.Write(sampleRate);
            writer.Write(sampleRate * 2);
            writer.Write((short)2);
            writer.Write((short)16);
            writer.Write(new[] { 'd', 'a', 't', 'a' });
            writer.Write(dataBytes);

            for (int i = 0; i < samples.Length; i++)
            {
                float clamped = Mathf.Clamp(samples[i], -1f, 1f);
                writer.Write((short)(clamped * short.MaxValue));
            }

            return stream.ToArray();
        }

        private static AudioClip SynthesizeTwoTone(string name, float f1, float f2, float d1, float d2, float vol)
        {
            int sr = 48000;
            int n1 = (int)(sr * d1);
            int n2 = (int)(sr * d2);
            float[] data = new float[n1 + n2];
            for (int i = 0; i < n1; i++)
            {
                float t = (float)i / sr;
                data[i] = Mathf.Sin(2f * Mathf.PI * f1 * t) * Mathf.Sin((float)i / n1 * Mathf.PI) * vol;
            }
            for (int i = 0; i < n2; i++)
            {
                float t = (float)i / sr;
                data[n1 + i] = Mathf.Sin(2f * Mathf.PI * f2 * t) * Mathf.Sin((float)i / n2 * Mathf.PI) * vol;
            }
            AudioClip clip = AudioClip.Create(name, data.Length, 1, sr, false);
            clip.SetData(data, 0);
            return clip;
        }

        private static AudioClip SynthesizeErrorTone(string name, float f1, float f2, float dur, float vol)
        {
            int sr = 48000;
            int total = (int)(sr * dur);
            float[] data = new float[total];
            for (int i = 0; i < total; i++)
            {
                float t = (float)i / sr;
                float env = 1f - ((float)i / total);
                float freq = (i < total / 2) ? f1 : f2;
                data[i] = (Mathf.Sin(2f * Mathf.PI * freq * t) * 0.7f + Mathf.Sin(2f * Mathf.PI * freq * 1.5f * t) * 0.3f) * env * vol;
            }
            AudioClip clip = AudioClip.Create(name, total, 1, sr, false);
            clip.SetData(data, 0);
            return clip;
        }
    }
}
