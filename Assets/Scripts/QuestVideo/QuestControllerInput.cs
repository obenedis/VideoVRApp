using System.Collections.Generic;
using Unity.XR.CoreUtils;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.Controls;
using UnityEngine.XR.Interaction.Toolkit.Interactors.Casters;
using XRDevice = UnityEngine.XR.InputDevice;
using XRDevices = UnityEngine.XR.InputDevices;
using XRNode = UnityEngine.XR.XRNode;
using XRCharacteristics = UnityEngine.XR.InputDeviceCharacteristics;
using XRCommonUsages = UnityEngine.XR.CommonUsages;
using InputDevice = UnityEngine.InputSystem.InputDevice;

namespace QuestVideo
{
    /// <summary>
    /// Minimal Quest input for the video player.
    /// Controllers: A / X (or Menu) toggles the panel, trigger clicks the button under the ray.
    /// Hands: fist toggles the panel, pinch / pointer-activate clicks.
    /// The trigger must never toggle the panel: XRI binds "Activate" to the trigger too.
    /// </summary>
    public enum PointerSource
    {
        None = 0,
        TrackedPose = 1,
        Controller = 2,
        Gaze = 3,
        Hand = 4,
    }

    public static class QuestControllerInput
    {
        static int _polledFrame = -1;

        static bool _toggleHeld;
        static bool _clickHeld;
        static bool _prevToggleHeld;
        static bool _prevClickHeld;
        static bool _toggleEdge;
        static bool _clickEdge;
        static bool _clickFromHand;
        static bool _initialized;

        static Vector3 _pointerOrigin;
        static Vector3 _pointerDirection;
        static bool _pointerValid;
        static PointerSource _pointerSource;
        static int _controllerCount;
        static int _handCount;
        static XROrigin _cachedOrigin;
        static bool _controllersTracked;
        static bool _handsTracked;
        static int _pointerRayFrame = -1;
        static Transform _cachedXriAim;
        static Transform _cachedControllerTransform;
        static float _nextAimCacheTime;

        static readonly List<XRDevice> DeviceBuffer = new List<XRDevice>();
        static readonly XRNode[] HandNodes = { XRNode.RightHand, XRNode.LeftHand };

        static readonly string[] HandPaths =
        {
            "<HandInteraction>{RightHand}",
            "<HandInteraction>{LeftHand}",
            "<XRController>{RightHand}",
            "<XRController>{LeftHand}",
        };

        static readonly string[] HandOnlyPaths =
        {
            "<HandInteraction>{RightHand}",
            "<HandInteraction>{LeftHand}",
        };

        /// <summary>
        /// OpenXR "aim" pose. Unlike devicePosition/deviceRotation, which describe the
        /// grip, this is the pose the system pointer uses, so the ray goes where the
        /// controller is actually pointed instead of along the handle.
        /// </summary>
        static readonly UnityEngine.XR.InputFeatureUsage<Vector3> AimPositionUsage =
            new UnityEngine.XR.InputFeatureUsage<Vector3>("PointerPosition");

        static readonly UnityEngine.XR.InputFeatureUsage<Quaternion> AimRotationUsage =
            new UnityEngine.XR.InputFeatureUsage<Quaternion>("PointerRotation");

        public static bool TogglePressedThisFrame()
        {
            Poll();
            return _toggleEdge;
        }

        public static bool ClickPressedThisFrame()
        {
            Poll();
            return _clickEdge;
        }

        /// <summary>
        /// True when this frame's click came from a pinch, so empty-space pinches
        /// can show the hidden panel without also making the controller trigger do that.
        /// </summary>
        public static bool ClickCameFromHand()
        {
            Poll();
            return _clickFromHand;
        }

        public static bool TryGetPointerRay(out Ray ray)
        {
            Poll();
            UpdatePointerRay();
            ray = new Ray(_pointerOrigin, _pointerDirection);
            return _pointerValid;
        }

        /// <summary>Where the aiming ray comes from, so the UI can report it.</summary>
        public static PointerSource GetPointerSource()
        {
            Poll();
            UpdatePointerRay();
            return _pointerSource;
        }

        /// <summary>Number of XR controller devices the runtime currently reports.</summary>
        public static int GetControllerCount()
        {
            Poll();
            return _controllerCount;
        }

        public static int GetHandCount()
        {
            Poll();
            return _handCount;
        }

        /// <summary>True while a hand is actually in the cameras, not merely a device entry.</summary>
        public static bool HandsAreTracked()
        {
            Poll();
            return _handsTracked;
        }

        static void Poll()
        {
            if (_polledFrame == Time.frameCount)
                return;

            _polledFrame = Time.frameCount;

            var toggle = false;
            var click = false;
            var clickHand = false;
            var controllersTracked = false;
            var handsTracked = false;
            _controllerCount = 0;
            _handCount = 0;

            DeviceBuffer.Clear();
            XRDevices.GetDevices(DeviceBuffer);
            foreach (var device in DeviceBuffer)
            {
                if (!device.isValid)
                    continue;

                var hand = IsXrHandDevice(device);
                if (hand)
                {
                    _handCount++;
                    if (device.TryGetFeatureValue(XRCommonUsages.isTracked, out bool handTracked) && handTracked)
                        handsTracked = true;
                    if (ReadXrClick(device))
                    {
                        click = true;
                        clickHand = true;
                    }
                }
                else if (IsXrControllerDevice(device))
                {
                    _controllerCount++;
                    if (device.TryGetFeatureValue(XRCommonUsages.isTracked, out bool ctrlTracked) && ctrlTracked)
                        controllersTracked = true;
                    if (device.TryGetFeatureValue(XRCommonUsages.primaryButton, out bool primary) && primary)
                        toggle = true;
                    if (device.TryGetFeatureValue(XRCommonUsages.menuButton, out bool menu) && menu)
                        toggle = true;
                    if (ReadXrClick(device))
                        click = true;
                }
            }

            foreach (var device in InputSystem.devices)
            {
                if (IsHeadDevice(device))
                    continue;

                if (ReadPinchClick(device))
                {
                    click = true;
                    clickHand = true;
                    _handCount = Mathf.Max(_handCount, 1);
                    handsTracked = true;
                }

                if (IsHandInputDevice(device))
                {
                    _handCount = Mathf.Max(_handCount, 1);
                    if (ReadPressed(device, "isTracked"))
                        handsTracked = true;
                    if (ReadPressed(device, "triggerButton") || ReadPressed(device, "triggerPressed"))
                    {
                        click = true;
                        clickHand = true;
                    }

                    continue;
                }

                if (!IsLikelyController(device))
                    continue;

                if (ReadPressed(device, "isTracked"))
                    controllersTracked = true;
                if (ReadPressed(device, "primaryButton") || ReadPressed(device, "menuButton"))
                    toggle = true;
                if (ReadPressed(device, "triggerButton") || ReadPressed(device, "triggerPressed"))
                    click = true;
            }

            if (ReadGlobalPinch())
            {
                click = true;
                clickHand = true;
                handsTracked = true;
            }

            // Quest often maps a hand pinch onto a leftover controller trigger.
            if (click && handsTracked)
                clickHand = true;

            _controllersTracked = controllersTracked;
            _handsTracked = handsTracked;
            _toggleHeld = toggle;
            _clickHeld = click;
            _clickFromHand = clickHand;

            if (!_initialized)
            {
                // Swallow the state of the very first frame so a held button cannot fire on start.
                _initialized = true;
                _prevToggleHeld = toggle;
                _prevClickHeld = click;
            }

            _toggleEdge = _toggleHeld && !_prevToggleHeld;
            _clickEdge = _clickHeld && !_prevClickHeld;
            _prevToggleHeld = _toggleHeld;
            _prevClickHeld = _clickHeld;

            // Pointer ray is computed lazily in TryGetPointerRay / GetPointerSource.
            // Rebuilding it every frame while the panel is hidden is wasted work and
            // allocates (GetComponentsInChildren) for the entire playback session.
        }

        static void UpdatePointerRay()
        {
            if (_pointerRayFrame == Time.frameCount)
                return;
            _pointerRayFrame = Time.frameCount;

            _pointerValid = false;
            _pointerSource = PointerSource.None;

            var origin = CachedOrigin();
            var controllersTracked = _controllersTracked || ControllersTracked();

            // Hands first. Dead or emulated controllers still leave XRI aim
            // transforms in the rig, and that ray never hits the panel.
            if (TrySetPointerFromHands(origin))
                return;

            if (controllersTracked)
            {
                var xriAim = CachedXriAimTransform(origin);
                if (xriAim != null)
                {
                    _pointerOrigin = xriAim.position;
                    _pointerDirection = xriAim.forward;
                    _pointerValid = true;
                    _pointerSource = PointerSource.Controller;
                    return;
                }

                if (TrySetPointerFromDevice(origin, aimPoseOnly: true, PointerSource.TrackedPose))
                    return;

                var controller = CachedControllerTransform(origin);
                if (controller != null)
                {
                    _pointerOrigin = controller.position;
                    _pointerDirection = controller.forward;
                    _pointerValid = true;
                    _pointerSource = PointerSource.Controller;
                    return;
                }

                if (TrySetPointerFromDevice(origin, aimPoseOnly: false, PointerSource.TrackedPose))
                    return;
            }

            if (TrySetPointerFromDevice(origin, aimPoseOnly: true, PointerSource.TrackedPose))
                return;

            if (TrySetPointerFromDevice(origin, aimPoseOnly: false, PointerSource.TrackedPose))
                return;

            var camera = origin != null && origin.Camera != null ? origin.Camera : Camera.main;
            if (camera == null)
                return;

            _pointerOrigin = camera.transform.position;
            _pointerDirection = camera.transform.forward;
            _pointerValid = true;
            _pointerSource = PointerSource.Gaze;
        }

        static XROrigin CachedOrigin()
        {
            if (_cachedOrigin == null || !_cachedOrigin)
                _cachedOrigin = Object.FindObjectOfType<XROrigin>(true);
            return _cachedOrigin;
        }

        static bool TrySetPointerFromHands(XROrigin origin)
        {
            if (TrySetPointerFromDevice(origin, aimPoseOnly: true, PointerSource.Hand))
                return true;
            if (TrySetPointerFromDevice(origin, aimPoseOnly: false, PointerSource.Hand))
                return true;

            // Quest often exposes hands as an XR controller aim pose, not HandInteraction.
            if (!_controllersTracked
                && !ControllersTracked()
                && TrySetPointerFromDevice(origin, aimPoseOnly: true, PointerSource.TrackedPose))
            {
                _pointerSource = PointerSource.Hand;
                return true;
            }

            return false;
        }

        static Transform CachedXriAimTransform(XROrigin origin)
        {
            if (_cachedXriAim != null && Time.unscaledTime < _nextAimCacheTime)
                return _cachedXriAim;

            _cachedXriAim = FindXriAimTransform(origin);
            _nextAimCacheTime = Time.unscaledTime + 1f;
            return _cachedXriAim;
        }

        static Transform CachedControllerTransform(XROrigin origin)
        {
            if (_cachedControllerTransform != null && Time.unscaledTime < _nextAimCacheTime)
                return _cachedControllerTransform;

            _cachedControllerTransform = FindControllerTransform(origin);
            _nextAimCacheTime = Time.unscaledTime + 1f;
            return _cachedControllerTransform;
        }

        static Transform FindXriAimTransform(XROrigin origin)
        {
            if (origin == null)
                return null;

            CurveInteractionCaster fallback = null;
            foreach (var caster in origin.GetComponentsInChildren<CurveInteractionCaster>(true))
            {
                if (caster == null || !caster.gameObject.activeInHierarchy)
                    continue;

                var aim = caster.effectiveCastOrigin != null
                    ? caster.effectiveCastOrigin
                    : caster.castOrigin;
                if (aim == null)
                    continue;

                fallback ??= caster;
                if (IsRightHandHierarchy(caster.transform))
                    return aim;
            }

            if (fallback == null)
                return null;

            return fallback.effectiveCastOrigin != null
                ? fallback.effectiveCastOrigin
                : fallback.castOrigin;
        }

        static bool IsRightHandHierarchy(Transform node)
        {
            while (node != null)
            {
                if (node.name.Contains("right", System.StringComparison.OrdinalIgnoreCase))
                    return true;
                node = node.parent;
            }

            return false;
        }

        static bool TrySetPointerFromDevice(XROrigin origin, bool aimPoseOnly, PointerSource source)
        {
            if (origin == null)
                return false;

            var handOnly = source == PointerSource.Hand;
            if (!TryGetHandPose(aimPoseOnly, handOnly, out var localPosition, out var localRotation))
                return false;

            if (!TryMapTrackingToWorld(origin, localPosition, localRotation,
                    out var worldPosition, out var worldRotation))
                return false;

            _pointerOrigin = worldPosition;
            _pointerDirection = worldRotation * Vector3.forward;
            _pointerValid = true;
            _pointerSource = source;
            return true;
        }

        static bool TryGetHandPose(bool aimPoseOnly, bool handOnly, out Vector3 position, out Quaternion rotation)
        {
            position = Vector3.zero;
            rotation = Quaternion.identity;

            if (TryGetInputSystemAimPose(handOnly, out position, out rotation))
                return true;

            if (handOnly && TryGetInputSystemAimPose(handOnly: false, out position, out rotation)
                && HandsTracked())
                return true;

            foreach (var node in HandNodes)
            {
                DeviceBuffer.Clear();
                XRDevices.GetDevicesAtXRNode(node, DeviceBuffer);

                foreach (var device in DeviceBuffer)
                {
                    if (!device.isValid)
                        continue;
                    if (handOnly && !IsXrHandDevice(device))
                        continue;
                    if (device.TryGetFeatureValue(XRCommonUsages.isTracked, out bool tracked) && !tracked)
                        continue;

                    if (device.TryGetFeatureValue(AimPositionUsage, out position)
                        && device.TryGetFeatureValue(AimRotationUsage, out rotation))
                        return true;

                    if (aimPoseOnly)
                        continue;

                    if (device.TryGetFeatureValue(XRCommonUsages.devicePosition, out position)
                        && device.TryGetFeatureValue(XRCommonUsages.deviceRotation, out rotation))
                        return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Second route to the aim pose. The legacy feature names and the Input System
        /// controls are populated by different layers of the OpenXR plugin, and which
        /// one is present depends on the interaction profile the runtime picks.
        /// </summary>
        static bool TryGetInputSystemAimPose(bool handOnly, out Vector3 position, out Quaternion rotation)
        {
            position = Vector3.zero;
            rotation = Quaternion.identity;

            var paths = handOnly ? HandOnlyPaths : HandPaths;
            foreach (var hand in paths)
            {
                if (TryReadPose(hand, "pointer", out position, out rotation)
                    || TryReadPose(hand, "pinch", out position, out rotation)
                    || TryReadPose(hand, "device", out position, out rotation))
                    return true;
            }

            return false;
        }

        static bool TryReadPose(string hand, string pose, out Vector3 position, out Quaternion rotation)
        {
            position = Vector3.zero;
            rotation = Quaternion.identity;

            var positionControl = InputSystem.FindControl(hand + "/" + pose + "Position") as Vector3Control;
            var rotationControl = InputSystem.FindControl(hand + "/" + pose + "Rotation") as QuaternionControl;
            if (positionControl == null || rotationControl == null)
                return false;

            var tracked = InputSystem.FindControl(hand + "/isTracked") as ButtonControl
                          ?? InputSystem.FindControl(hand + "/" + pose + "Pose/isTracked") as ButtonControl;
            if (tracked != null && !tracked.isPressed)
                return false;

            var candidate = rotationControl.ReadValue();
            if (Mathf.Abs(candidate.x) + Mathf.Abs(candidate.y)
                + Mathf.Abs(candidate.z) + Mathf.Abs(candidate.w) < 0.001f)
                return false;

            position = positionControl.ReadValue();
            rotation = candidate;
            return true;
        }

        /// <summary>
        /// Converts a tracking-space pose to world space by measuring how the rig maps
        /// the head: the camera's world pose against its own tracking pose. This avoids
        /// guessing which GameObject in the rig represents the tracking origin.
        /// </summary>
        static bool TryMapTrackingToWorld(
            XROrigin origin,
            Vector3 localPosition,
            Quaternion localRotation,
            out Vector3 worldPosition,
            out Quaternion worldRotation)
        {
            worldPosition = Vector3.zero;
            worldRotation = Quaternion.identity;

            var camera = origin.Camera;
            if (camera == null)
                return false;

            // The camera's parent is the tracking origin the pose driver writes into, so
            // it is preferred: it is stable, while deriving the mapping from the head
            // pose picks up a frame of pose prediction and makes the ray jitter.
            var space = camera.transform.parent != null ? camera.transform.parent : null;
            if (space != null)
            {
                worldPosition = space.TransformPoint(localPosition);
                worldRotation = space.rotation * localRotation;
                return true;
            }

            if (TryGetHeadTrackingPose(out var headPosition, out var headRotation))
            {
                var toWorld = camera.transform.rotation * Quaternion.Inverse(headRotation);
                worldPosition = camera.transform.position + toWorld * (localPosition - headPosition);
                worldRotation = toWorld * localRotation;
                return true;
            }

            worldPosition = origin.transform.TransformPoint(localPosition);
            worldRotation = origin.transform.rotation * localRotation;
            return true;
        }

        static bool TryGetHeadTrackingPose(out Vector3 position, out Quaternion rotation)
        {
            position = Vector3.zero;
            rotation = Quaternion.identity;

            DeviceBuffer.Clear();
            XRDevices.GetDevicesAtXRNode(XRNode.CenterEye, DeviceBuffer);

            foreach (var device in DeviceBuffer)
            {
                if (!device.isValid)
                    continue;

                if (device.TryGetFeatureValue(XRCommonUsages.centerEyePosition, out position)
                    && device.TryGetFeatureValue(XRCommonUsages.centerEyeRotation, out rotation))
                    return true;

                if (device.TryGetFeatureValue(XRCommonUsages.devicePosition, out position)
                    && device.TryGetFeatureValue(XRCommonUsages.deviceRotation, out rotation))
                    return true;
            }

            return false;
        }

        static Transform FindControllerTransform(XROrigin origin)
        {
            if (origin == null)
                return null;

            Transform right = null;
            Transform left = null;

            foreach (var t in origin.GetComponentsInChildren<Transform>(true))
            {
                if (!t.gameObject.activeInHierarchy)
                    continue;

                var name = t.name.ToLowerInvariant();
                if (!name.Contains("controller"))
                    continue;

                if (name.Contains("right"))
                    right = t;
                else if (name.Contains("left"))
                    left = t;
            }

            return right != null ? right : left;
        }

        static bool ControllersTracked()
        {
            if (_polledFrame == Time.frameCount)
                return _controllersTracked;

            DeviceBuffer.Clear();
            XRDevices.GetDevices(DeviceBuffer);
            foreach (var device in DeviceBuffer)
            {
                if (!device.isValid || IsXrHandDevice(device) || !IsXrControllerDevice(device))
                    continue;
                if (device.TryGetFeatureValue(XRCommonUsages.isTracked, out bool tracked) && tracked)
                    return true;
            }

            foreach (var device in InputSystem.devices)
            {
                if (!IsLikelyController(device) || IsHandInputDevice(device))
                    continue;
                if (ReadPressed(device, "isTracked"))
                    return true;
            }

            return false;
        }

        static bool HandsTracked()
        {
            if (_polledFrame == Time.frameCount)
                return _handsTracked;

            DeviceBuffer.Clear();
            XRDevices.GetDevices(DeviceBuffer);
            foreach (var device in DeviceBuffer)
            {
                if (!device.isValid || !IsXrHandDevice(device))
                    continue;
                if (device.TryGetFeatureValue(XRCommonUsages.isTracked, out bool tracked) && tracked)
                    return true;
            }

            foreach (var path in HandOnlyPaths)
            {
                var tracked = InputSystem.FindControl(path + "/isTracked") as ButtonControl;
                if (tracked != null && tracked.isPressed)
                    return true;
            }

            return false;
        }

        static bool ReadXrClick(XRDevice device)
        {
            if (device.TryGetFeatureValue(XRCommonUsages.triggerButton, out bool trigger) && trigger)
                return true;
            if (device.TryGetFeatureValue(XRCommonUsages.trigger, out float triggerAxis) && triggerAxis > 0.4f)
                return true;
            return false;
        }

        static bool ReadPinchClick(InputDevice device)
        {
            if (ReadPressed(device, "pinchTouched")
                || ReadPressed(device, "pointerActivated")
                || ReadPressed(device, "pinchReady")
                || ReadPressed(device, "pointerActivateReady"))
                return true;

            return ReadAxis(device, "pinchValue") > 0.4f
                   || ReadAxis(device, "pointerActivateValue") > 0.4f;
        }

        static bool ReadGlobalPinch()
        {
            foreach (var path in HandOnlyPaths)
            {
                if (ReadPathPressed(path + "/pinchTouched")
                    || ReadPathPressed(path + "/pointerActivated")
                    || ReadPathAxis(path + "/pinchValue") > 0.4f
                    || ReadPathAxis(path + "/pointerActivateValue") > 0.4f)
                    return true;
            }

            return false;
        }

        static readonly System.Collections.Generic.Dictionary<string, ButtonControl> ButtonCache =
            new System.Collections.Generic.Dictionary<string, ButtonControl>();

        static readonly System.Collections.Generic.Dictionary<string, AxisControl> AxisCache =
            new System.Collections.Generic.Dictionary<string, AxisControl>();

        static bool ReadPathPressed(string path)
        {
            if (!ButtonCache.TryGetValue(path, out var button) || button == null)
            {
                button = InputSystem.FindControl(path) as ButtonControl;
                if (button == null)
                    return false;
                ButtonCache[path] = button;
            }

            return button.isPressed;
        }

        static float ReadPathAxis(string path)
        {
            if (!AxisCache.TryGetValue(path, out var axis) || axis == null)
            {
                axis = InputSystem.FindControl(path) as AxisControl;
                if (axis == null)
                    return 0f;
                AxisCache[path] = axis;
            }

            return axis.ReadValue();
        }

        static bool ReadPressed(InputDevice device, string controlName)
        {
            var button = device.TryGetChildControl<ButtonControl>(controlName);
            return button != null && button.isPressed;
        }

        static float ReadAxis(InputDevice device, string controlName)
        {
            var axis = device.TryGetChildControl<AxisControl>(controlName);
            return axis != null ? axis.ReadValue() : 0f;
        }

        static bool IsXrHandDevice(XRDevice device)
        {
            if ((device.characteristics & XRCharacteristics.HandTracking) != 0)
                return true;

            var name = device.name ?? string.Empty;
            return name.IndexOf("Hand Interaction", System.StringComparison.OrdinalIgnoreCase) >= 0
                   || name.IndexOf("HandInteraction", System.StringComparison.OrdinalIgnoreCase) >= 0;
        }

        static bool IsXrControllerDevice(XRDevice device)
        {
            if (IsXrHandDevice(device))
                return false;

            var chars = device.characteristics;
            return (chars & XRCharacteristics.Controller) != 0
                   || (chars & XRCharacteristics.HeldInHand) != 0;
        }

        static bool IsHeadDevice(InputDevice device)
        {
            if (device == null)
                return false;

            var name = device.name ?? string.Empty;
            return name.Contains("Head", System.StringComparison.OrdinalIgnoreCase)
                   || name.Contains("HMD", System.StringComparison.OrdinalIgnoreCase);
        }

        static bool IsHandInputDevice(InputDevice device)
        {
            if (device == null)
                return false;

            var layout = device.layout ?? string.Empty;
            if (layout.IndexOf("HandInteraction", System.StringComparison.OrdinalIgnoreCase) >= 0)
                return true;

            var name = device.name ?? string.Empty;
            return name.IndexOf("Hand", System.StringComparison.OrdinalIgnoreCase) >= 0;
        }

        static bool IsLikelyController(InputDevice device)
        {
            if (device == null)
                return false;

            var name = device.name ?? string.Empty;
            if (name.Contains("Head", System.StringComparison.OrdinalIgnoreCase)
                || name.Contains("HMD", System.StringComparison.OrdinalIgnoreCase))
                return false;

            return name.Contains("Controller", System.StringComparison.OrdinalIgnoreCase)
                   || name.Contains("Touch", System.StringComparison.OrdinalIgnoreCase)
                   || name.Contains("Oculus", System.StringComparison.OrdinalIgnoreCase)
                   || name.Contains("XR", System.StringComparison.OrdinalIgnoreCase);
        }
    }
}
