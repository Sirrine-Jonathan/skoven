#if UNITY_EDITOR
using System.IO;
using UnityEditor;
using UnityEditor.Events;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.UI;
using UnityEngine.SpatialTracking;
using UnityEngine.XR.Interaction.Toolkit.Interactables;
using TMPro;
using Skoven.Agent;
using Skoven.Network;
using Skoven.Settings;
using Skoven.UI;
using Skoven.UI.Panels;
using Skoven.Voice;
using Skoven.XR;

namespace Skoven.Editor
{
    /// <summary>
    /// Programmatic Scene Builder and Project Setup for Skoven.
    /// Constructs SkovenMain.unity hierarchy:
    /// - Meta Quest 3 Color Passthrough AR rig (FloorLevel with CameraOffset.localPosition = Vector3.zero)
    /// - Central 3D Agent Orb Entity (~1.5m in front of player) with 5 visual states & live Subtitle Box
    /// - Persistent Wrist / Hand Menu with Settings, Controls, and Terminal Log Forwarding submenus
    /// - Interactive Spatial Workspace Manager (present_document, ask_question, spawn_agent)
    /// - Floating Workspace Panels (Chat, Diff, TaskBoard, AgentLog, Terminal)
    /// </summary>
    public static class SkovenProjectSetup
    {
        public const string SceneFolder = "Assets/Skoven/Scenes";
        public const string ScenePath = SceneFolder + "/SkovenMain.unity";

        [MenuItem("Skoven/Import TMP Resources")]
        public static void ImportTMPResources()
        {
            if (AssetDatabase.FindAssets("t:TMP_Settings").Length == 0)
            {
                Debug.Log("[TMP] Importing TMP Essential Resources headlessly...");
                string[] packages = Directory.GetFiles("Library/PackageCache", "TMP Essential Resources.unitypackage", SearchOption.AllDirectories);
                if (packages.Length > 0)
                {
                    AssetDatabase.ImportPackage(packages[0], false);
                    Debug.Log($"[TMP] Successfully imported {packages[0]}");
                }
            }
        }

        [MenuItem("Skoven/Configure OpenXR")]
        public static void ConfigureOpenXR()
        {
            var settings = UnityEngine.XR.OpenXR.OpenXRSettings.GetSettingsForBuildTargetGroup(BuildTargetGroup.Android);
            if (settings != null)
            {
                foreach (var feature in settings.GetFeatures())
                {
                    string typeName = feature.GetType().Name;
                    if (typeName.Contains("MetaQuestFeature") ||
                        typeName.Contains("MetaXRFeature") ||
                        typeName.Contains("TouchPlus") ||
                        typeName.Contains("TouchPro") ||
                        typeName.Contains("OculusTouch") ||
                        typeName.Contains("HandInteraction") ||
                        typeName.Contains("HandTracking"))
                    {
                        feature.enabled = true;
                        Debug.Log($"[OpenXR] Enabled feature: {typeName}");
                    }
                }
                EditorUtility.SetDirty(settings);
            }

            var config = OVRProjectConfig.CachedProjectConfig;
            if (config != null)
            {
                config.insightPassthroughSupport = OVRProjectConfig.FeatureSupport.Required;
                config.handTrackingSupport = OVRProjectConfig.HandTrackingSupport.ControllersAndHands;
                config.systemLoadingScreenBackground = OVRProjectConfig.SystemLoadingScreenBackground.ContextualPassthrough;
                OVRProjectConfig.CommitProjectConfig(config);
                Debug.Log("[OVRProjectConfig] Configured passthrough support as Required and hands+controllers with contextual passthrough loading");
            }

            AssetDatabase.SaveAssets();
        }

        [MenuItem("Skoven/Build Main Scene")]
        public static void BuildScene()
        {
            Debug.Log("=== Assembling Skoven Main Scene ===");

            ImportTMPResources();
            ConfigureOpenXR();

            if (!Directory.Exists(SceneFolder))
                Directory.CreateDirectory(SceneFolder);

            var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);

            // Clear skybox so camera clears to transparent alpha 0 for Passthrough (AR) underlay
            RenderSettings.skybox = null;

            // 1. Directional Sun Light
            GameObject lightGO = new GameObject("Directional Light");
            Light light = lightGO.AddComponent<Light>();
            light.type = LightType.Directional;
            light.intensity = 1.1f;
            light.color = new Color(0.95f, 0.96f, 1.0f);
            lightGO.transform.rotation = Quaternion.Euler(50f, -30f, 0f);

            // 2. XR Rig & Color Passthrough Camera (AR Mode)
            GameObject xrOrigin = new GameObject("XROrigin");
            xrOrigin.transform.position = Vector3.zero;

            GameObject ovrGO = new GameObject("OVRManager");
            ovrGO.transform.SetParent(xrOrigin.transform);
            OVRManager ovr = ovrGO.AddComponent<OVRManager>();
            ovr.isInsightPassthroughEnabled = true;
            ovr.trackingOriginType = OVRManager.TrackingOrigin.FloorLevel;

            ovrGO.AddComponent<OVRPassthroughLayer>();

            // CameraOffset.localPosition MUST be Vector3.zero under FloorLevel tracking to avoid spawning in the ceiling
            GameObject cameraOffset = new GameObject("CameraOffset");
            cameraOffset.transform.SetParent(xrOrigin.transform);
            cameraOffset.transform.localPosition = Vector3.zero;

            GameObject mainCamGO = new GameObject("Main Camera");
            mainCamGO.transform.SetParent(cameraOffset.transform);
            mainCamGO.transform.localPosition = Vector3.zero;
            mainCamGO.tag = "MainCamera";

            Camera mainCam = mainCamGO.AddComponent<Camera>();
            mainCam.clearFlags = CameraClearFlags.SolidColor;
            mainCam.backgroundColor = new Color(0f, 0f, 0f, 0f); // Pure transparent for passthrough underlay
            mainCam.nearClipPlane = 0.05f;
            mainCam.farClipPlane = 100f;
            mainCamGO.AddComponent<AudioListener>();

            var tpd = mainCamGO.AddComponent<TrackedPoseDriver>();
            tpd.SetPoseSource(TrackedPoseDriver.DeviceType.GenericXRDevice, TrackedPoseDriver.TrackedPose.Center);

            // Left & Right Controllers with 6DOF tracking and laser pointer rays
            GameObject leftCtrlGO = CreateController(cameraOffset.transform, "LeftController", SkovenPointer.HandType.Left);
            GameObject rightCtrlGO = CreateController(cameraOffset.transform, "RightController", SkovenPointer.HandType.Right);

            // Load custom UI and monospace code fonts
            LoadFonts();

            // 3. Central 3D Agent Orb Entity (~1.5m in front of player at comfortable seated eye level)
            AgentOrb agentOrb = CreateAgentOrbEntity(mainCam);

            // 4. Skoven Core Systems
            GameObject coreGO = new GameObject("Skoven Core");
            WebSocketClient wsClient = coreGO.AddComponent<WebSocketClient>();
            MessageRouter msgRouter = coreGO.AddComponent<MessageRouter>();
            msgRouter.wsClient = wsClient;

            TtsPlayer ttsPlayer = coreGO.AddComponent<TtsPlayer>();
            ttsPlayer.wsClient = wsClient;
            ttsPlayer.agentOrb = agentOrb;

            VoiceCapture voiceCapture = coreGO.AddComponent<VoiceCapture>();
            voiceCapture.wsClient = wsClient;
            voiceCapture.agentOrb = agentOrb;
            voiceCapture.ttsPlayer = ttsPlayer;
            voiceCapture.chimeStart = AssetDatabase.LoadAssetAtPath<AudioClip>("Assets/Skoven/Resources/Audio/chime_start.wav");
            voiceCapture.chimeStop = AssetDatabase.LoadAssetAtPath<AudioClip>("Assets/Skoven/Resources/Audio/chime_stop.wav");
            voiceCapture.chimeError = AssetDatabase.LoadAssetAtPath<AudioClip>("Assets/Skoven/Resources/Audio/chime_error.wav");

            VoiceInputController voiceCtrl = coreGO.AddComponent<VoiceInputController>();
            voiceCtrl.voiceCapture = voiceCapture;
            voiceCtrl.wsClient = wsClient;

            WorkspaceSettings wsSettings = coreGO.AddComponent<WorkspaceSettings>();
            WorkspaceCommandHandler cmdHandler = coreGO.AddComponent<WorkspaceCommandHandler>();
            PanelManager panelManager = coreGO.AddComponent<PanelManager>();

            SpatialWorkspaceManager spatialMgr = coreGO.AddComponent<SpatialWorkspaceManager>();
            spatialMgr.wsClient = wsClient;
            spatialMgr.mainOrb = agentOrb;
            spatialMgr.regularFont = s_InterRegular;
            spatialMgr.boldFont = s_InterBold;
            spatialMgr.monoFont = s_JetBrainsMono;

            SkovenBootstrap bootstrap = coreGO.AddComponent<SkovenBootstrap>();
            bootstrap.wsClient = wsClient;
            bootstrap.voiceCapture = voiceCapture;

            // 5. Persistent Wrist / Hand Menu (Settings, Controls, Terminal Log Forwarding)
            HandMenu handMenu = CreateWristHandMenu(mainCam, wsClient, leftCtrlGO.transform);

            // 6. Floating Workspace Panels
            GameObject panelsRoot = new GameObject("Panels");
            panelsRoot.transform.position = new Vector3(0f, 1.35f, 0f);

            ChatPanel chatPanel = CreateChatPanel(panelsRoot.transform, mainCam);
            DiffPanel diffPanel = CreateDiffPanel(panelsRoot.transform, mainCam);
            TaskBoardPanel taskBoardPanel = CreateTaskBoardPanel(panelsRoot.transform, mainCam);
            AgentLogPanel agentLogPanel = CreateAgentLogPanel(panelsRoot.transform, mainCam);
            TerminalPanel terminalPanel = CreateTerminalPanel(panelsRoot.transform, mainCam);

            panelManager.chatPanel = chatPanel;
            panelManager.diffPanel = diffPanel;
            panelManager.taskBoardPanel = taskBoardPanel;
            panelManager.agentLogPanel = agentLogPanel;
            panelManager.terminalPanel = terminalPanel;

            bootstrap.chatPanel = chatPanel;

            // 7. Wire MessageRouter events
            UnityEventTools.AddPersistentListener(msgRouter.onPartialTranscript, agentOrb.OnPartialTranscript);
            UnityEventTools.AddPersistentListener(msgRouter.onPartialTranscript, chatPanel.OnPartialTranscript);
            UnityEventTools.AddPersistentListener(msgRouter.onTranscriptAck, agentOrb.OnTranscriptAck);
            UnityEventTools.AddPersistentListener(msgRouter.onTranscriptAck, chatPanel.OnTranscriptAck);
            UnityEventTools.AddPersistentListener(msgRouter.onOrbState, agentOrb.OnOrbStateMessage);
            UnityEventTools.AddPersistentListener(msgRouter.onSpeech, agentOrb.OnSpeech);
            UnityEventTools.AddPersistentListener(msgRouter.onSpeech, chatPanel.OnSpeech);
            UnityEventTools.AddPersistentListener(msgRouter.onSpeech, ttsPlayer.OnSpeech);
            UnityEventTools.AddPersistentListener(msgRouter.onHandshakeAck, chatPanel.OnHandshakeAck);
            UnityEventTools.AddPersistentListener(msgRouter.onHandshakeAck, taskBoardPanel.OnHandshakeAck);
            UnityEventTools.AddPersistentListener(msgRouter.onAgentUpdate, agentOrb.OnAgentUpdate);
            UnityEventTools.AddPersistentListener(msgRouter.onAgentUpdate, chatPanel.OnAgentUpdate);
            UnityEventTools.AddPersistentListener(msgRouter.onAgentUpdate, agentLogPanel.OnAgentUpdate);
            UnityEventTools.AddPersistentListener(msgRouter.onAgentUpdate, taskBoardPanel.OnAgentUpdate);
            UnityEventTools.AddPersistentListener(msgRouter.onPlanReady, chatPanel.OnPlanReady);
            UnityEventTools.AddPersistentListener(msgRouter.onPlanReady, taskBoardPanel.OnPlanReady);
            UnityEventTools.AddPersistentListener(msgRouter.onDiffReady, diffPanel.OnDiffReady);
            UnityEventTools.AddPersistentListener(msgRouter.onVerifyResult, diffPanel.OnVerifyResult);
            UnityEventTools.AddPersistentListener(msgRouter.onVerifyResult, terminalPanel.OnVerifyResult);
            UnityEventTools.AddPersistentListener(msgRouter.onCommitReady, chatPanel.OnCommitReady);
            UnityEventTools.AddPersistentListener(msgRouter.onAgentComplete, chatPanel.OnAgentComplete);
            UnityEventTools.AddPersistentListener(msgRouter.onAgentComplete, agentLogPanel.OnAgentComplete);
            UnityEventTools.AddPersistentListener(msgRouter.onAgentError, chatPanel.OnAgentError);
            UnityEventTools.AddPersistentListener(msgRouter.onAgentError, agentLogPanel.OnAgentError);
            UnityEventTools.AddPersistentListener(msgRouter.onSessionState, cmdHandler.OnSessionState);

            // Spatial Interactive Tools & Terminal Log Forwarding events
            UnityEventTools.AddPersistentListener(msgRouter.onPresentDocument, spatialMgr.OnPresentDocument);
            UnityEventTools.AddPersistentListener(msgRouter.onAskQuestion, spatialMgr.OnAskQuestion);
            UnityEventTools.AddPersistentListener(msgRouter.onSubAgentSpawn, spatialMgr.OnSubAgentSpawn);
            UnityEventTools.AddPersistentListener(msgRouter.onSubAgentUpdate, spatialMgr.OnSubAgentUpdate);
            UnityEventTools.AddPersistentListener(msgRouter.onSubAgentDismiss, spatialMgr.OnSubAgentDismiss);
            UnityEventTools.AddPersistentListener(msgRouter.onLogStream, handMenu.OnLogStream);
            UnityEventTools.AddPersistentListener(msgRouter.onLogStream, terminalPanel.OnLogStream);
            UnityEventTools.AddPersistentListener(msgRouter.onSettingsAck, handMenu.OnSettingsAck);

            // 8. Save Scene and configure EditorBuildSettings
            EditorSceneManager.SaveScene(scene, ScenePath);
            EditorBuildSettings.scenes = new[] { new EditorBuildSettingsScene(ScenePath, true) };

            Debug.Log($"=== Skoven Main Scene Successfully Built and Saved to {ScenePath} ===");
        }

        // ── Central 3D Agent Orb Builder ───────────────────────────────────

        private static AgentOrb CreateAgentOrbEntity(Camera worldCam)
        {
            GameObject orbRoot = new GameObject("AgentOrb");
            orbRoot.transform.position = new Vector3(0f, 1.35f, 1.50f);
            // Orb faces the player at origin (0, 1.35, 0)
            orbRoot.transform.rotation = Quaternion.Euler(0f, 180f, 0f);

            AgentOrb orb = orbRoot.AddComponent<AgentOrb>();

            Shader litShader = Shader.Find("Universal Render Pipeline/Lit") ?? Shader.Find("Standard");
            Shader spriteShader = Shader.Find("Sprites/Default") ?? Shader.Find("UI/Default");

            // 1. Core Sphere
            GameObject core = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            core.name = "CoreSphere";
            core.transform.SetParent(orbRoot.transform, false);
            core.transform.localScale = new Vector3(0.22f, 0.22f, 0.22f);
            Object.DestroyImmediate(core.GetComponent<Collider>());
            Material coreMat = new Material(litShader);
            coreMat.color = new Color(0.22f, 0.85f, 0.96f, 1f);
            coreMat.EnableKeyword("_EMISSION");
            core.GetComponent<Renderer>().sharedMaterial = coreMat;
            orb.coreSphere = core.transform;
            orb.coreRenderer = core.GetComponent<Renderer>();

            // 2. Outer Glow Halo Sphere
            GameObject halo = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            halo.name = "OuterHalo";
            halo.transform.SetParent(orbRoot.transform, false);
            halo.transform.localScale = new Vector3(0.32f, 0.32f, 0.32f);
            Object.DestroyImmediate(halo.GetComponent<Collider>());
            Material haloMat = new Material(spriteShader);
            haloMat.color = new Color(0.22f, 0.85f, 0.96f, 0.26f);
            halo.GetComponent<Renderer>().sharedMaterial = haloMat;
            orb.outerHalo = halo.transform;
            orb.haloRenderer = halo.GetComponent<Renderer>();

            // 3. Expanding Sound Ring (Listening / Executing Tools)
            GameObject expandRing = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
            expandRing.name = "ExpandingRing";
            expandRing.transform.SetParent(orbRoot.transform, false);
            expandRing.transform.localScale = new Vector3(0.36f, 0.006f, 0.36f);
            expandRing.transform.localRotation = Quaternion.Euler(90f, 0f, 0f);
            Object.DestroyImmediate(expandRing.GetComponent<Collider>());
            Material expandMat = new Material(spriteShader);
            expandMat.color = new Color(0.12f, 0.96f, 0.48f, 0.7f);
            expandRing.GetComponent<Renderer>().sharedMaterial = expandMat;
            orb.expandingRing = expandRing.transform;
            orb.expandingRingRenderer = expandRing.GetComponent<Renderer>();

            // 4. Three Orbit Rings
            orb.orbitRing1 = CreateOrbitRing(orbRoot.transform, "OrbitRing1", new Vector3(0.31f, 0.005f, 0.31f), new Vector3(35f, 15f, 0f), spriteShader, out orb.orbitRing1Renderer);
            orb.orbitRing2 = CreateOrbitRing(orbRoot.transform, "OrbitRing2", new Vector3(0.35f, 0.004f, 0.35f), new Vector3(-40f, 60f, 25f), spriteShader, out orb.orbitRing2Renderer);
            orb.orbitRing3 = CreateOrbitRing(orbRoot.transform, "OrbitRing3", new Vector3(0.39f, 0.004f, 0.39f), new Vector3(15f, -45f, 70f), spriteShader, out orb.orbitRing3Renderer);

            // 5. Subtitle Card positioned beneath the Orb
            // Child of camera-facing AgentOrb -> localRotation = Quaternion.Euler(0, 180, 0) so text is un-mirrored!
            GameObject subCanvasGO = new GameObject("SubtitleCanvas");
            subCanvasGO.transform.SetParent(orbRoot.transform, false);
            subCanvasGO.transform.localPosition = new Vector3(0f, -0.26f, 0f);
            subCanvasGO.transform.localRotation = Quaternion.Euler(0f, 180f, 0f);
            subCanvasGO.layer = LayerMask.NameToLayer("UI");

            Canvas subCanvas = subCanvasGO.AddComponent<Canvas>();
            subCanvas.renderMode = RenderMode.WorldSpace;
            if (worldCam != null) subCanvas.worldCamera = worldCam;
            subCanvasGO.AddComponent<GraphicRaycaster>();

            RectTransform subRect = subCanvasGO.GetComponent<RectTransform>();
            subRect.sizeDelta = new Vector2(760f, 150f);
            subRect.localScale = new Vector3(0.0012f, 0.0012f, 0.0012f);
            orb.subtitleCanvas = subCanvas;

            GameObject subBg = new GameObject("SubtitleBg");
            subBg.transform.SetParent(subCanvasGO.transform, false);
            subBg.layer = LayerMask.NameToLayer("UI");
            Image subBgImg = subBg.AddComponent<Image>();
            subBgImg.color = new Color(0.06f, 0.08f, 0.14f, 0.92f);
            RectTransform subBgRt = subBg.GetComponent<RectTransform>();
            subBgRt.anchorMin = Vector2.zero;
            subBgRt.anchorMax = Vector2.one;
            subBgRt.offsetMin = Vector2.zero;
            subBgRt.offsetMax = Vector2.zero;
            subBgRt.localScale = Vector3.one;

            orb.stateBadgeText = CreateTMP(subCanvasGO.transform, "StateBadgeText", "<color=#38D8F5>● IDLE</color>  ·  Hold <b>'A'</b> Button on Right Controller to Talk", 16f, new Vector2(720f, 32f), new Vector2(0f, 46f), s_InterBold);
            orb.stateBadgeText.alignment = TextAlignmentOptions.Center;

            orb.subtitleText = CreateTMP(subCanvasGO.transform, "SubtitleText", "<color=#A5B4FC><b>[Skoven]:</b></color> Ready. Hold <b>'A'</b> and speak — your words will stream here live.", 19f, new Vector2(720f, 92f), new Vector2(0f, -16f), s_InterRegular);
            orb.subtitleText.alignment = TextAlignmentOptions.Center;

            return orb;
        }

        private static Transform CreateOrbitRing(Transform parent, string name, Vector3 scale, Vector3 euler, Shader shader, out Renderer rend)
        {
            GameObject ring = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
            ring.name = name;
            ring.transform.SetParent(parent, false);
            ring.transform.localScale = scale;
            ring.transform.localRotation = Quaternion.Euler(euler);
            Object.DestroyImmediate(ring.GetComponent<Collider>());
            rend = ring.GetComponent<Renderer>();
            Material mat = new Material(shader);
            mat.color = new Color(0.22f, 0.85f, 0.96f, 0.78f);
            rend.sharedMaterial = mat;
            return ring.transform;
        }

        // ── Persistent Wrist / Hand Menu Builder ───────────────────────────

        private static HandMenu CreateWristHandMenu(Camera worldCam, WebSocketClient wsClient, Transform leftHand)
        {
            GameObject menuRoot = new GameObject("WristHandMenu");
            menuRoot.transform.position = new Vector3(-0.72f, 1.18f, 1.15f);
            // Rotate camera-facing reference by Euler(0, 180, 0) so world-space UI text is never horizontally mirrored
            menuRoot.transform.rotation = Quaternion.Euler(8f, 152f, 0f) * Quaternion.Euler(0f, 180f, 0f);
            menuRoot.layer = LayerMask.NameToLayer("UI");

            Canvas canvas = menuRoot.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.WorldSpace;
            if (worldCam != null) canvas.worldCamera = worldCam;
            menuRoot.AddComponent<GraphicRaycaster>();

            RectTransform rect = menuRoot.GetComponent<RectTransform>();
            Vector2 menuSize = new Vector2(640f, 480f);
            rect.sizeDelta = menuSize;
            rect.localScale = new Vector3(0.0012f, 0.0012f, 0.0012f);

            var col = menuRoot.AddComponent<BoxCollider>();
            col.size = new Vector3(menuSize.x, menuSize.y, 10f);

            var grab = menuRoot.AddComponent<XRGrabInteractable>();
            grab.movementType = XRBaseInteractable.MovementType.Instantaneous;
            var rb = menuRoot.GetComponent<Rigidbody>();
            if (rb != null)
            {
                rb.useGravity = false;
                rb.isKinematic = true;
            }

            FloatingPanel fp = menuRoot.AddComponent<FloatingPanel>();
            fp.defaultLocalPosition = menuRoot.transform.localPosition;
            fp.defaultLocalEuler = menuRoot.transform.localEulerAngles;
            fp.defaultScale = rect.localScale;

            HandMenu hm = menuRoot.AddComponent<HandMenu>();
            hm.wsClient = wsClient;
            hm.leftHandAnchor = leftHand;

            // Menu Background
            GameObject bgGO = new GameObject("Background");
            bgGO.transform.SetParent(menuRoot.transform, false);
            bgGO.layer = LayerMask.NameToLayer("UI");
            Image bg = bgGO.AddComponent<Image>();
            bg.color = new Color(0.07f, 0.09f, 0.14f, 0.96f);
            RectTransform bgRt = bgGO.GetComponent<RectTransform>();
            bgRt.anchorMin = Vector2.zero;
            bgRt.anchorMax = Vector2.one;
            bgRt.offsetMin = Vector2.zero;
            bgRt.offsetMax = Vector2.zero;
            bgRt.localScale = Vector3.one;

            // Header Title
            var title = CreateTMP(menuRoot.transform, "MenuTitle", "<b>SKOVEN WRIST / HAND MENU</b>", 18f, new Vector2(600f, 32f), new Vector2(0f, 212f), s_InterBold);
            title.alignment = TextAlignmentOptions.Center;

            // 3 Submenu Tab Buttons
            hm.settingsTabButton = CreateButton(menuRoot.transform, "SettingsTabBtn", "⚙️ Settings", new Vector2(186f, 42f), new Vector2(-196f, 166f), new Color(0.18f, 0.42f, 0.78f, 0.95f), out _, out _);
            hm.controlsTabButton = CreateButton(menuRoot.transform, "ControlsTabBtn", "🎮 Controls", new Vector2(186f, 42f), new Vector2(0f, 166f), new Color(0.18f, 0.42f, 0.78f, 0.95f), out _, out _);
            hm.terminalTabButton = CreateButton(menuRoot.transform, "TerminalTabBtn", "💻 Terminal Logs", new Vector2(186f, 42f), new Vector2(196f, 166f), new Color(0.18f, 0.42f, 0.78f, 0.95f), out _, out _);

            // ── Submenu 1: Settings ────────────────────────────────────────
            GameObject settingsGO = CreateSubmenuContainer(menuRoot.transform, "SettingsSubmenu");
            hm.settingsSubmenu = settingsGO;

            hm.providerValueText = CreateTMP(settingsGO.transform, "ProviderLabel", "<b>Provider:</b> <color=#38BDF8>Ollama (Local)</color>", 17f, new Vector2(360f, 36f), new Vector2(-100f, 95f), s_InterRegular);
            hm.providerCycleButton = CreateButton(settingsGO.transform, "SwitchProviderBtn", "Switch Provider", new Vector2(190f, 40f), new Vector2(190f, 95f), new Color(0.22f, 0.52f, 0.85f, 0.95f), out _, out _);

            hm.modelValueText = CreateTMP(settingsGO.transform, "ModelLabel", "<b>Model:</b> <color=#A5B4FC>qwen2.5-coder:7b</color>", 17f, new Vector2(360f, 36f), new Vector2(-100f, 35f), s_InterRegular);
            hm.modelCycleButton = CreateButton(settingsGO.transform, "SwitchModelBtn", "Switch Model", new Vector2(190f, 40f), new Vector2(190f, 35f), new Color(0.22f, 0.52f, 0.85f, 0.95f), out _, out _);

            hm.thinkingEffortValueText = CreateTMP(settingsGO.transform, "EffortLabel", "<b>Thinking Effort:</b> <color=#FBBF24>50%</color>", 17f, new Vector2(360f, 36f), new Vector2(-100f, -25f), s_InterRegular);
            hm.effortMinusButton = CreateButton(settingsGO.transform, "EffortMinusBtn", "<b>-</b>", new Vector2(85f, 40f), new Vector2(140f, -25f), new Color(0.25f, 0.32f, 0.45f, 0.95f), out _, out _);
            hm.effortPlusButton = CreateButton(settingsGO.transform, "EffortPlusBtn", "<b>+</b>", new Vector2(85f, 40f), new Vector2(240f, -25f), new Color(0.25f, 0.32f, 0.45f, 0.95f), out _, out _);

            hm.voiceSpeedValueText = CreateTMP(settingsGO.transform, "VoiceSpeedLabel", "<b>Voice Speed:</b> <color=#34D399>1.0x</color>", 17f, new Vector2(360f, 36f), new Vector2(-100f, -85f), s_InterRegular);
            hm.speedMinusButton = CreateButton(settingsGO.transform, "SpeedMinusBtn", "<b>-</b>", new Vector2(85f, 40f), new Vector2(140f, -85f), new Color(0.25f, 0.32f, 0.45f, 0.95f), out _, out _);
            hm.speedPlusButton = CreateButton(settingsGO.transform, "SpeedPlusBtn", "<b>+</b>", new Vector2(85f, 40f), new Vector2(240f, -85f), new Color(0.25f, 0.32f, 0.45f, 0.95f), out _, out _);

            var settingsFooter = CreateTMP(settingsGO.transform, "SettingsNote", "<color=#94A3B8>Changes sync immediately with the Mac Companion on Port 8765</color>", 14f, new Vector2(580f, 28f), new Vector2(0f, -155f), s_InterRegular);
            settingsFooter.alignment = TextAlignmentOptions.Center;

            // ── Submenu 2: Controls ────────────────────────────────────────
            GameObject controlsGO = CreateSubmenuContainer(menuRoot.transform, "ControlsSubmenu");
            hm.controlsSubmenu = controlsGO;

            string controlsGuide =
                "<b><color=#38F594>🎙️ Push-to-Talk (Voice):</color></b>\n" +
                "  Hold <b>'A' Button</b> on Right Controller to speak.\n" +
                "  Words stream live to subtitles; release 'A' to send.\n\n" +
                "<b><color=#38BDF8>✋ Grab & Move 3D Cards:</color></b>\n" +
                "  Point laser ray at any card/panel and hold <b>Left Grip</b>\n" +
                "  to reposition and rotate in 3D AR/VR space.\n\n" +
                "<b><color=#FBBF24>⚡ Click Buttons & Prompts:</color></b>\n" +
                "  Point laser ray and pull <b>Index Trigger</b> (or tap <b>'X'</b>).";

            var controlsTmp = CreateTMP(controlsGO.transform, "ControlsGuideText", controlsGuide, 16.5f, new Vector2(580f, 300f), new Vector2(0f, -15f), s_InterRegular);
            controlsTmp.alignment = TextAlignmentOptions.TopLeft;
            controlsGO.SetActive(false);

            // ── Submenu 3: Terminal Log Forwarding ─────────────────────────
            GameObject terminalGO = CreateSubmenuContainer(menuRoot.transform, "TerminalLogSubmenu");
            hm.terminalLogSubmenu = terminalGO;

            hm.terminalLogText = CreateTMP(
                terminalGO.transform,
                "TerminalStreamText",
                "<color=#38BDF8>$ skoven companion --port 8765</color>\n<color=#D1FAE5>[Ready] Live stdout/stderr forwarding active.</color>",
                14f,
                new Vector2(590f, 250f),
                new Vector2(0f, 10f),
                s_JetBrainsMono
            );
            hm.terminalLogText.alignment = TextAlignmentOptions.TopLeft;
            hm.terminalLogText.overflowMode = TextOverflowModes.Truncate;

            hm.runGitStatusButton = CreateButton(terminalGO.transform, "RunGitStatusBtn", "▶ Run git status", new Vector2(220f, 38f), new Vector2(-120f, -150f), new Color(0.16f, 0.62f, 0.38f, 0.95f), out _, out _);
            hm.clearTerminalButton = CreateButton(terminalGO.transform, "ClearLogsBtn", "Clear Logs", new Vector2(160f, 38f), new Vector2(120f, -150f), new Color(0.35f, 0.38f, 0.48f, 0.95f), out _, out _);
            terminalGO.SetActive(false);

            return hm;
        }

        private static GameObject CreateSubmenuContainer(Transform parent, string name)
        {
            GameObject go = new GameObject(name);
            go.transform.SetParent(parent, false);
            go.layer = LayerMask.NameToLayer("UI");
            RectTransform rt = go.AddComponent<RectTransform>();
            rt.localScale = Vector3.one;
            rt.sizeDelta = new Vector2(600f, 340f);
            rt.anchoredPosition = new Vector2(0f, -35f);
            return go;
        }

        private static GameObject CreatePanelRoot<T>(Transform parent, string name, Vector3 localPos, Vector2 canvasSize, FloatingPanel.PanelId panelId, Camera worldCam = null, Vector3? localEuler = null) where T : FloatingPanel
        {
            GameObject root = new GameObject(name);
            root.transform.SetParent(parent, false);
            root.transform.localPosition = localPos;
            Vector3 euler = localEuler ?? Vector3.zero;
            // Apply camera-facing 180 flip * Quaternion.Euler(0, 180, 0) so world-space canvas text is never horizontally mirrored
            root.transform.localRotation = Quaternion.Euler(euler.x, euler.y + 180f, euler.z) * Quaternion.Euler(0f, 180f, 0f);
            root.layer = LayerMask.NameToLayer("UI");

            Canvas canvas = root.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.WorldSpace;
            if (worldCam != null)
                canvas.worldCamera = worldCam;
            root.AddComponent<GraphicRaycaster>();

            RectTransform rect = root.GetComponent<RectTransform>();
            rect.sizeDelta = canvasSize;
            rect.localScale = new Vector3(0.0014f, 0.0014f, 0.0014f);

            var col = root.AddComponent<BoxCollider>();
            col.size = new Vector3(canvasSize.x, canvasSize.y, 10f);

            var grab = root.AddComponent<XRGrabInteractable>();
            grab.movementType = XRBaseInteractable.MovementType.Instantaneous;

            var rb = root.GetComponent<Rigidbody>();
            if (rb != null)
            {
                rb.useGravity = false;
                rb.isKinematic = true;
            }

            T panel = root.AddComponent<T>();
            panel.panelId = panelId;
            panel.defaultLocalPosition = localPos;
            panel.defaultLocalEuler = euler;
            panel.defaultScale = rect.localScale;

            // Background panel graphic
            GameObject bgGO = new GameObject("Background");
            bgGO.transform.SetParent(root.transform, false);
            bgGO.layer = LayerMask.NameToLayer("UI");
            Image bg = bgGO.AddComponent<Image>();
            bg.color = new Color(0.08f, 0.09f, 0.12f, 0.94f);
            RectTransform bgRect = bgGO.GetComponent<RectTransform>();
            bgRect.localScale = Vector3.one;
            bgRect.anchorMin = Vector2.zero;
            bgRect.anchorMax = Vector2.one;
            bgRect.offsetMin = Vector2.zero;
            bgRect.offsetMax = Vector2.zero;
            bgRect.sizeDelta = Vector2.zero;
            bgRect.anchoredPosition = Vector2.zero;
            bgRect.localPosition = Vector3.zero;

            return root;
        }

        private static TMP_FontAsset s_InterRegular;
        private static TMP_FontAsset s_InterBold;
        private static TMP_FontAsset s_JetBrainsMono;

        private static void LoadFonts()
        {
            s_InterRegular = AssetDatabase.LoadAssetAtPath<TMP_FontAsset>("Assets/Skoven/Fonts/Inter-Regular SDF.asset");
            s_InterBold = AssetDatabase.LoadAssetAtPath<TMP_FontAsset>("Assets/Skoven/Fonts/Inter-Bold SDF.asset");
            s_JetBrainsMono = AssetDatabase.LoadAssetAtPath<TMP_FontAsset>("Assets/Skoven/Fonts/JetBrainsMono-Regular SDF.asset");
        }

        private static GameObject CreateController(Transform parent, string name, SkovenPointer.HandType hand)
        {
            GameObject ctrlGO = new GameObject(name);
            ctrlGO.transform.SetParent(parent, false);
            ctrlGO.transform.localPosition = (hand == SkovenPointer.HandType.Left) ? new Vector3(-0.25f, 1.25f, 0.35f) : new Vector3(0.25f, 1.25f, 0.35f);

            SkovenPointer pointer = ctrlGO.AddComponent<SkovenPointer>();
            pointer.hand = hand;

            LineRenderer line = ctrlGO.AddComponent<LineRenderer>();
            line.startWidth = 0.005f;
            line.endWidth = 0.002f;
            line.useWorldSpace = true;
            line.positionCount = 2;

            Material lineMat = new Material(Shader.Find("Sprites/Default"));
            lineMat.color = new Color(0.25f, 0.75f, 1.0f, 0.65f);
            line.material = lineMat;
            pointer.lineRenderer = line;

            GameObject reticleGO = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            reticleGO.name = "Reticle";
            reticleGO.transform.SetParent(ctrlGO.transform, false);
            reticleGO.transform.localScale = new Vector3(0.015f, 0.015f, 0.015f);
            Object.DestroyImmediate(reticleGO.GetComponent<Collider>());
            reticleGO.GetComponent<Renderer>().material = lineMat;
            reticleGO.SetActive(false);
            pointer.reticle = reticleGO.transform;

            return ctrlGO;
        }

        private static Button CreateButton(Transform parent, string name, string label, Vector2 size, Vector2 anchoredPos, Color bgColor, out TextMeshProUGUI btnText, out Image btnImg)
        {
            GameObject go = new GameObject(name);
            go.transform.SetParent(parent, false);
            go.layer = LayerMask.NameToLayer("UI");

            RectTransform rect = go.AddComponent<RectTransform>();
            rect.localScale = Vector3.one;
            rect.sizeDelta = size;
            rect.anchoredPosition = anchoredPos;
            rect.localPosition = new Vector3(anchoredPos.x, anchoredPos.y, -1f);

            btnImg = go.AddComponent<Image>();
            btnImg.color = bgColor;

            Button btn = go.AddComponent<Button>();
            var colors = btn.colors;
            colors.highlightedColor = bgColor * 1.25f;
            colors.pressedColor = bgColor * 0.8f;
            btn.colors = colors;

            BoxCollider col = go.AddComponent<BoxCollider>();
            col.size = new Vector3(size.x, size.y, 15f);

            btnText = CreateTMP(go.transform, "Label", label, 17, size, Vector2.zero, s_InterBold);
            btnText.alignment = TextAlignmentOptions.Center;

            return btn;
        }

        private static ChatPanel CreateChatPanel(Transform parent, Camera worldCam)
        {
            // Positioned cleanly below the central Orb & Subtitle Box
            GameObject root = CreatePanelRoot<ChatPanel>(parent, "ChatPanel", new Vector3(0f, -0.58f, 1.55f), new Vector2(760, 420), FloatingPanel.PanelId.Chat, worldCam, new Vector3(12f, 0f, 0f));
            ChatPanel panel = root.GetComponent<ChatPanel>();

            panel.statusTextMesh = CreateTMP(root.transform, "StatusText", "<b>Skoven Orchestrator</b>  ·  <color=#88FF88>Online</color>", 18, new Vector2(640, 34), new Vector2(-30, 175), s_InterBold);

            GameObject voiceInd = new GameObject("VoiceIndicator");
            voiceInd.transform.SetParent(root.transform, false);
            voiceInd.transform.localPosition = new Vector3(330, 175, 0);
            voiceInd.layer = LayerMask.NameToLayer("UI");
            Image indImg = voiceInd.AddComponent<Image>();
            indImg.color = new Color(0.2f, 0.9f, 0.4f, 1f);
            RectTransform indRect = voiceInd.GetComponent<RectTransform>();
            indRect.localScale = Vector3.one;
            indRect.sizeDelta = new Vector2(20, 20);
            panel.voiceIndicator = voiceInd;

            panel.instructionsText = CreateTMP(root.transform, "Instructions", "<color=#70B5FF><b>Controls:</b></color> Hold <b>['A' Button]</b> to talk  ·  Hold <b>[Left Grip]</b> to move cards  ·  <b>[Trigger]</b> click", 14, new Vector2(710, 28), new Vector2(0, 140), s_InterRegular);

            panel.chatTextMesh = CreateTMP(root.transform, "ChatText", "Ready. Hold 'A' on your right controller to speak.", 17, new Vector2(710, 210), new Vector2(0, 10), s_InterRegular, isContentText: true);

            Button talkBtn = CreateButton(root.transform, "TalkButton", "<b>Push to Talk</b> (Hold 'A' Button on Right Controller)", new Vector2(480, 48), new Vector2(0, -135), new Color(0.18f, 0.52f, 0.88f, 0.95f), out panel.talkButtonText, out panel.talkButtonImage);
            panel.talkButton = talkBtn;

            GameObject approvalBar = new GameObject("ApprovalBar");
            approvalBar.transform.SetParent(root.transform, false);
            approvalBar.layer = LayerMask.NameToLayer("UI");
            RectTransform appRect = approvalBar.AddComponent<RectTransform>();
            appRect.localScale = Vector3.one;
            appRect.sizeDelta = new Vector2(710, 50);
            appRect.anchoredPosition = new Vector2(0, -182);

            panel.approvalPromptText = CreateTMP(approvalBar.transform, "PromptText", "Approve proposed action?", 17, new Vector2(340, 36), new Vector2(-160, 0), s_InterBold);
            panel.approveButton = CreateButton(approvalBar.transform, "ApproveBtn", "Approve", new Vector2(150, 42), new Vector2(95, 0), new Color(0.2f, 0.75f, 0.35f, 0.95f), out _, out _);
            panel.rejectButton = CreateButton(approvalBar.transform, "RejectBtn", "Reject", new Vector2(150, 42), new Vector2(260, 0), new Color(0.85f, 0.25f, 0.25f, 0.95f), out _, out _);

            approvalBar.SetActive(false);
            panel.approvalBar = approvalBar;

            return panel;
        }

        private static DiffPanel CreateDiffPanel(Transform parent, Camera worldCam)
        {
            GameObject root = CreatePanelRoot<DiffPanel>(parent, "DiffPanel", new Vector3(-1.25f, 0.05f, 1.35f), new Vector2(820, 520), FloatingPanel.PanelId.Diff, worldCam, new Vector3(0f, 28f, 0f));
            DiffPanel panel = root.GetComponent<DiffPanel>();

            panel.summaryTextMesh = CreateTMP(root.transform, "SummaryText", "Diff Viewer - No active diffs", 19, new Vector2(760, 36), new Vector2(0, 220), s_InterBold);
            panel.diffTextMesh = CreateTMP(root.transform, "DiffText", "No diff loaded.", 16, new Vector2(760, 420), new Vector2(0, -20), s_JetBrainsMono, isContentText: true);

            return panel;
        }

        private static TaskBoardPanel CreateTaskBoardPanel(Transform parent, Camera worldCam)
        {
            GameObject root = CreatePanelRoot<TaskBoardPanel>(parent, "TaskBoardPanel", new Vector3(0f, 0.62f, 1.55f), new Vector2(720, 260), FloatingPanel.PanelId.TaskBoard, worldCam, Vector3.zero);
            TaskBoardPanel panel = root.GetComponent<TaskBoardPanel>();

            panel.taskTitleText = CreateTMP(root.transform, "TaskTitle", "Task Board", 21, new Vector2(660, 40), new Vector2(0, 90), s_InterBold);
            panel.currentStageText = CreateTMP(root.transform, "CurrentStage", "Stage: Idle", 18, new Vector2(660, 34), new Vector2(0, 40), s_InterRegular);
            panel.stepsText = CreateTMP(root.transform, "StepsText", "Awaiting voice command...", 16, new Vector2(660, 100), new Vector2(0, -40), s_InterRegular, isContentText: true);

            return panel;
        }

        private static AgentLogPanel CreateAgentLogPanel(Transform parent, Camera worldCam)
        {
            GameObject root = CreatePanelRoot<AgentLogPanel>(parent, "AgentLogPanel", new Vector3(1.25f, 0.05f, 1.35f), new Vector2(760, 500), FloatingPanel.PanelId.AgentLog, worldCam, new Vector3(0f, -28f, 0f));
            AgentLogPanel panel = root.GetComponent<AgentLogPanel>();

            panel.logTextMesh = CreateTMP(root.transform, "LogText", "Agent Log - Waiting for activity...", 16, new Vector2(700, 440), new Vector2(0, 0), s_JetBrainsMono, isContentText: true);

            return panel;
        }

        private static TerminalPanel CreateTerminalPanel(Transform parent, Camera worldCam)
        {
            GameObject root = CreatePanelRoot<TerminalPanel>(parent, "TerminalPanel", new Vector3(0.75f, -0.35f, 1.25f), new Vector2(720, 320), FloatingPanel.PanelId.Terminal, worldCam, new Vector3(8f, -22f, 0f));
            TerminalPanel panel = root.GetComponent<TerminalPanel>();

            panel.outputTextMesh = CreateTMP(root.transform, "OutputText", "$ skoven companion --port 8765\nTerminal Log Forwarding Ready.", 15, new Vector2(670, 260), new Vector2(0, 0), s_JetBrainsMono, isContentText: true);

            return panel;
        }

        private static TextMeshProUGUI CreateTMP(Transform parent, string name, string text, float fontSize, Vector2 size, Vector2 anchoredPos, TMP_FontAsset font = null, bool isContentText = false)
        {
            GameObject go = new GameObject(name);
            go.transform.SetParent(parent, false);
            go.layer = LayerMask.NameToLayer("UI");
            if (isContentText)
            {
                go.tag = "PanelContentText";
            }

            TextMeshProUGUI tmp = go.AddComponent<TextMeshProUGUI>();
            if (font != null)
                tmp.font = font;

            tmp.text = text;
            tmp.fontSize = fontSize;
            tmp.color = Color.white;
            tmp.richText = true;

            RectTransform rect = go.GetComponent<RectTransform>();
            rect.localScale = Vector3.one;
            rect.sizeDelta = size;
            rect.anchoredPosition = anchoredPos;
            rect.localPosition = new Vector3(anchoredPos.x, anchoredPos.y, 0f);

            return tmp;
        }
    }
}
#endif
