using UnityEngine;
using UnityEngine.XR;
using Skoven.Network;

namespace Skoven.Voice
{
    /// <summary>
    /// Maps XR controller input to Push-to-Talk voice capture.
    ///
    /// Push-to-Talk: Holding the 'A' button on the right controller
    /// (`CommonUsages.primaryButton` on `XRNode.RightHand`).
    /// </summary>
    public class VoiceInputController : MonoBehaviour
    {
        [Header("Dependencies")]
        public VoiceCapture voiceCapture;
        public WebSocketClient wsClient;

        [Header("Settings")]
        public VoiceMode voiceMode = VoiceMode.PushToTalk;

        public enum VoiceMode { PushToTalk, AlwaysListening }

        private bool _aButtonWasPressed;
        private InputDevice _rightController;
        private float _lastBindCheck;

        private void Awake()
        {
            if (voiceCapture == null)
                voiceCapture = FindFirstObjectByType<VoiceCapture>();
            if (wsClient == null)
                wsClient = FindFirstObjectByType<WebSocketClient>();
        }

        private void Start()
        {
            TryBindRightController();
            InputDevices.deviceConnected += OnDeviceConnected;
            InputDevices.deviceDisconnected += OnDeviceDisconnected;
        }

        private void OnDestroy()
        {
            InputDevices.deviceConnected -= OnDeviceConnected;
            InputDevices.deviceDisconnected -= OnDeviceDisconnected;
        }

        private void OnDeviceConnected(InputDevice device)
        {
            TryBindRightController();
        }

        private void OnDeviceDisconnected(InputDevice device)
        {
            if (device == _rightController)
            {
                _rightController = default;
            }
        }

        private void TryBindRightController()
        {
            var devices = new System.Collections.Generic.List<InputDevice>();
            InputDevices.GetDevicesWithCharacteristics(
                InputDeviceCharacteristics.Right | InputDeviceCharacteristics.Controller,
                devices
            );
            if (devices.Count > 0 && devices[0].isValid)
            {
                _rightController = devices[0];
            }
            else
            {
                _rightController = InputDevices.GetDeviceAtXRNode(XRNode.RightHand);
            }
        }

        private void Update()
        {
            if (!_rightController.isValid && Time.unscaledTime - _lastBindCheck > 0.5f)
            {
                _lastBindCheck = Time.unscaledTime;
                TryBindRightController();
            }

            if (voiceMode != VoiceMode.PushToTalk || voiceCapture == null) return;

            bool aPressed = ReadRightAButtonPressed();

            if (aPressed && !_aButtonWasPressed)
            {
                voiceCapture.OnPttDown();
            }
            else if (!aPressed && _aButtonWasPressed)
            {
                voiceCapture.OnPttUp();
            }

            _aButtonWasPressed = aPressed;
        }

        private bool ReadRightAButtonPressed()
        {
            // 1. OpenXR primaryButton ('A' on Right Quest Touch Plus / Pro controller)
            if (_rightController.isValid)
            {
                if (_rightController.TryGetFeatureValue(CommonUsages.primaryButton, out bool aBtn) && aBtn)
                    return true;
            }

            // 2. Direct XRNode.RightHand check
            InputDevice rightNode = InputDevices.GetDeviceAtXRNode(XRNode.RightHand);
            if (rightNode.isValid && rightNode.TryGetFeatureValue(CommonUsages.primaryButton, out bool nodeABtn) && nodeABtn)
            {
                return true;
            }

            // 3. OVRInput fallback for 'A' button on right touch controller
            if (OVRInput.Get(OVRInput.Button.One, OVRInput.Controller.RTouch) || OVRInput.Get(OVRInput.RawButton.A))
            {
                return true;
            }

#if UNITY_EDITOR
            if (Input.GetKey(KeyCode.Space))
                return true;
#endif
            return false;
        }

        // ── Hard stop (called from hand menu "Stop" button) ────────────────
        public void SendStop()
        {
            wsClient?.Send("{\"type\":\"stop\"}");
        }

        /// <summary>
        /// Send an approval decision. Called from UI approval buttons.
        /// </summary>
        public void SendApproval(bool approved)
        {
            string json = approved
                ? "{\"type\":\"approval\",\"decision\":\"approve\"}"
                : "{\"type\":\"approval\",\"decision\":\"reject\"}";
            wsClient?.Send(json);
        }
    }
}
