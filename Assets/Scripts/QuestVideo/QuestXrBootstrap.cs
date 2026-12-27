using System;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.XR.Interaction.Toolkit;
using UnityEngine.XR.Interaction.Toolkit.Inputs;
using UnityEngine.XR.Interaction.Toolkit.Interactables;
using UnityEngine.XR.Interaction.Toolkit.Interactors;
using UnityEngine.XR.Interaction.Toolkit.Interactors.Visuals;
using Unity.XR.CoreUtils;

namespace QuestVideo
{
    /// <summary>
    /// Quest 3/3S: enable UI rays, disable teleport/locomotion only.
    /// Scene-wide scans run only until the rig is ready. Doing them every frame
    /// allocates enough garbage that after a long session Space Warp starts to
    /// shake the whole view.
    /// </summary>
    [DefaultExecutionOrder(-500)]
    public sealed class QuestXrBootstrap : MonoBehaviour
    {
        static bool _locomotionDisabled;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Create()
        {
            if (FindObjectOfType<QuestXrBootstrap>() != null)
                return;

            var go = new GameObject("Quest XR Bootstrap");
            go.AddComponent<QuestXrBootstrap>();
        }

        bool _loggedReady;
        bool _settled;
        int _settleFrames;

        void Awake()
        {
            DontDestroyOnLoad(gameObject);
            WireInteractionSystem();
            DisableLocomotionAndTeleport();
            SuppressXriPointers();
        }

        void Update()
        {
            if (_settled)
                return;

            WireInteractionSystem();
            if (!_locomotionDisabled)
                DisableLocomotionAndTeleport();

            SuppressXriPointers();

            if (!IsXrReady())
                return;

            if (!_loggedReady)
            {
                _loggedReady = true;
                Debug.Log("[QuestVideo] XR input ready (teleport and XRI pointers off).");
            }

            _settleFrames++;
            if (_settleFrames >= 30)
                _settled = true;
        }

        static bool IsXrReady()
        {
            var origin = FindObjectOfType<XROrigin>();
            return origin != null && origin.Camera != null;
        }

        static void WireInteractionSystem()
        {
            EnsureInteractionManager();
            EnableInputActions();
            AssignInteractionManagerToInteractors();
            EnsureUiCameras();
        }

        static void DisableLocomotionAndTeleport()
        {
            foreach (var behaviour in FindObjectsOfType<MonoBehaviour>(true))
            {
                if (behaviour == null)
                    continue;

                var typeName = behaviour.GetType().Name;
                if (typeName is "ControllerInputActionManager"
                    or "ContinuousMoveProvider"
                    or "ActionBasedContinuousMoveProvider"
                    or "TeleportationProvider"
                    or "ActionBasedSnapTurnProvider"
                    or "ActionBasedContinuousTurnProvider")
                {
                    behaviour.enabled = false;
                }
            }

            foreach (var transform in FindObjectsOfType<Transform>(true))
            {
                if (transform == null)
                    continue;

                var name = transform.name;
                if (name is "Teleport Interactor" or "Climb Teleport")
                    transform.gameObject.SetActive(false);
            }

            DisableLocomotionActionMaps();
            _locomotionDisabled = true;
        }

        /// <summary>
        /// The XRI pointer ignores plain colliders and draws straight through the video
        /// panel, so QuestVideoCinemaApp renders its own ray and hit-tests it itself.
        /// Only visuals under the XR Origin are touched, never the app's own pointer.
        /// </summary>
        static void SuppressXriPointers()
        {
            var origin = FindObjectOfType<XROrigin>();
            if (origin == null)
                return;

            // Only the visuals are switched off. The interactors themselves stay
            // enabled: disabling them can take the controller models down with them.
            foreach (var curve in origin.GetComponentsInChildren<CurveVisualController>(true))
                curve.enabled = false;

            foreach (var line in origin.GetComponentsInChildren<LineRenderer>(true))
                line.enabled = false;

            foreach (var behaviour in origin.GetComponentsInChildren<MonoBehaviour>(true))
            {
                if (behaviour == null)
                    continue;

                var typeName = behaviour.GetType().Name;
                if (typeName.Contains("LineVisual", StringComparison.Ordinal)
                    || typeName.Contains("CurveReticle", StringComparison.Ordinal)
                    || typeName.Contains("InteractorLine", StringComparison.Ordinal))
                {
                    behaviour.enabled = false;
                }
            }
        }

        static void DisableLocomotionActionMaps()
        {
            foreach (var asset in Resources.FindObjectsOfTypeAll<InputActionAsset>())
            {
                if (asset == null || asset.name != "XRI Default Input Actions")
                    continue;

                asset.FindActionMap("XRI Left Locomotion", false)?.Disable();
                asset.FindActionMap("XRI Right Locomotion", false)?.Disable();
            }
        }

        static void EnsureInteractionManager()
        {
            if (FindObjectOfType<XRInteractionManager>(true) != null)
                return;

            var go = new GameObject("XR Interaction Manager");
            go.AddComponent<XRInteractionManager>();
            Debug.Log("[QuestVideo] Created XR Interaction Manager.");
        }

        static void EnableInputActions()
        {
            foreach (var manager in FindObjectsOfType<InputActionManager>(true))
                manager.EnableInput();

            foreach (var asset in Resources.FindObjectsOfTypeAll<InputActionAsset>())
            {
                if (asset == null || asset.name != "XRI Default Input Actions")
                    continue;

                if (!asset.enabled)
                    asset.Enable();

                asset.FindActionMap("XRI Left Locomotion", false)?.Disable();
                asset.FindActionMap("XRI Right Locomotion", false)?.Disable();
            }
        }

        static void AssignInteractionManagerToInteractors()
        {
            var manager = FindObjectOfType<XRInteractionManager>(true);
            if (manager == null)
                return;

            foreach (var interactor in FindObjectsOfType<XRBaseInteractor>(true))
            {
                if (interactor.interactionManager == null)
                    interactor.interactionManager = manager;
            }

            foreach (var interactable in FindObjectsOfType<XRBaseInteractable>(true))
            {
                if (interactable.interactionManager == null)
                    interactable.interactionManager = manager;
            }
        }

        static void EnsureUiCameras()
        {
            var origin = FindObjectOfType<XROrigin>();
            if (origin?.Camera == null)
                return;

            var cam = origin.Camera;
            var uiLayer = LayerMask.NameToLayer("UI");
            if (uiLayer >= 0)
                cam.cullingMask |= 1 << uiLayer;

            foreach (var canvas in FindObjectsOfType<Canvas>(true))
            {
                if (canvas.renderMode != RenderMode.WorldSpace)
                    continue;

                if (canvas.worldCamera == null)
                    canvas.worldCamera = cam;
            }
        }
    }
}
