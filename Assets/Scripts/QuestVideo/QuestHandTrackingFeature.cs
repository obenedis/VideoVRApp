using System;
using System.Runtime.InteropServices;
using UnityEngine;
using UnityEngine.XR.OpenXR;
using UnityEngine.XR.OpenXR.Features;
#if UNITY_EDITOR
using UnityEditor;
using UnityEditor.XR.OpenXR.Features;
#endif

namespace QuestVideo
{
    /// <summary>
    /// Asks Quest to keep hand tracking on the default 30 Hz path.
    /// The manifest tag com.oculus.handtracking.frequency is ignored under OpenXR,
    /// and the high-rate path is what makes the whole view judder the moment the
    /// cameras see hands: less smoothing, more CPU, missed frames, TimeWarp.
    /// </summary>
#if UNITY_EDITOR
    [OpenXRFeature(
        UiName = "Quest Hand Tracking (default rate)",
        BuildTargetGroups = new[] { BuildTargetGroup.Android },
        Company = "VideoVR",
        Desc = "Requests the default hand-tracking rate so the view stays steady when hands are visible.",
        OpenxrExtensionStrings = ExtensionString,
        Version = "1.0.0",
        FeatureId = FeatureId)]
#endif
    public sealed class QuestHandTrackingFeature : OpenXRFeature
    {
        public const string FeatureId = "com.videovr.openxr.hand-tracking-rate";
        public const string ExtensionString = "XR_META_hand_tracking_frequency_hint";

        /// <summary>XR_HAND_TRACKING_FREQUENCY_HINT_DEFAULT_META. High (2) is the jittery path.</summary>
        const int DefaultFrequencyHint = 1;

        static ulong _session;
        static SetFrequencyHintDelegate _setHint;
        static bool _bindingsReady;

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate int GetInstanceProcAddrDelegate(ulong instance, string name, out IntPtr function);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate int SetFrequencyHintDelegate(ulong session, int frequencyHint);

        protected override bool OnInstanceCreate(ulong xrInstance)
        {
            _bindingsReady = false;
            _setHint = null;

            if (!OpenXRRuntime.IsExtensionEnabled(ExtensionString))
            {
                Debug.LogWarning("[QuestVideo] XR_META_hand_tracking_frequency_hint is not enabled");
                return true;
            }

            if (xrGetInstanceProcAddr == IntPtr.Zero)
                return true;

            var getProc = Marshal.GetDelegateForFunctionPointer<GetInstanceProcAddrDelegate>(
                xrGetInstanceProcAddr);

            if (TryLoad(getProc, xrInstance, "xrSetHandTrackingFrequencyHintMETA", out var ptr))
                _setHint = Marshal.GetDelegateForFunctionPointer<SetFrequencyHintDelegate>(ptr);

            _bindingsReady = _setHint != null;
            return true;
        }

        protected override void OnSessionCreate(ulong xrSession)
        {
            _session = xrSession;
        }

        protected override void OnSessionBegin(ulong xrSession)
        {
            _session = xrSession;
            TryRequestDefaultRate();
        }

        protected override void OnSessionDestroy(ulong xrSession)
        {
            if (_session == xrSession)
                _session = 0;
        }

        protected override void OnInstanceDestroy(ulong xrInstance)
        {
            _session = 0;
            _bindingsReady = false;
            _setHint = null;
        }

        public static bool TryRequestDefaultRate()
        {
            if (!_bindingsReady || _setHint == null || _session == 0)
                return false;

            var result = _setHint(_session, DefaultFrequencyHint);
            if (result != 0)
            {
                Debug.LogWarning($"[QuestVideo] Hand tracking default rate rejected ({result})");
                return false;
            }

            Debug.Log("[QuestVideo] Hand tracking frequency hint: default");
            return true;
        }

        static bool TryLoad(GetInstanceProcAddrDelegate getProc, ulong instance, string name, out IntPtr ptr)
        {
            ptr = IntPtr.Zero;
            return getProc(instance, name, out ptr) == 0 && ptr != IntPtr.Zero;
        }
    }
}
