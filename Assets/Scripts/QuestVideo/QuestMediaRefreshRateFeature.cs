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
    /// Locks Quest display to 72 Hz for media. Meta docs: Quest 3S has no 60 Hz;
    /// 90 Hz + thermal throttle → ASW half-rate judder after a long film.
    /// Uses XR_FB_display_refresh_rate (same path as Meta Display Utilities).
    /// </summary>
#if UNITY_EDITOR
    [OpenXRFeature(
        UiName = "Quest Media Refresh Rate (72 Hz)",
        BuildTargetGroups = new[] { BuildTargetGroup.Android },
        Company = "VideoVR",
        Desc = "Requests 72 Hz via XR_FB_display_refresh_rate for smooth video on Quest 3S.",
        OpenxrExtensionStrings = ExtensionString,
        Version = "1.0.0",
        FeatureId = FeatureId)]
#endif
    public sealed class QuestMediaRefreshRateFeature : OpenXRFeature
    {
        public const string FeatureId = "com.videovr.openxr.media-refresh-rate";
        public const string ExtensionString = "XR_FB_display_refresh_rate";

        /// <summary>Meta default / media-safe rate on Quest 3S (60 Hz not supported).</summary>
        public const float MediaRefreshRateHz = 72f;

        static ulong _session;
        static RequestRefreshRateDelegate _requestRefreshRate;
        static GetRefreshRateDelegate _getRefreshRate;
        static bool _bindingsReady;
        static bool _appliedThisSession;

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate int GetInstanceProcAddrDelegate(ulong instance, string name, out IntPtr function);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate int RequestRefreshRateDelegate(ulong session, float displayRefreshRate);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate int GetRefreshRateDelegate(ulong session, out float displayRefreshRate);

        protected override bool OnInstanceCreate(ulong xrInstance)
        {
            _bindingsReady = false;
            _requestRefreshRate = null;
            _getRefreshRate = null;

            if (!OpenXRRuntime.IsExtensionEnabled(ExtensionString))
            {
                Debug.LogWarning("[QuestVideo] XR_FB_display_refresh_rate not enabled by runtime");
                return true;
            }

            if (xrGetInstanceProcAddr == IntPtr.Zero)
                return true;

            var getProc = Marshal.GetDelegateForFunctionPointer<GetInstanceProcAddrDelegate>(
                xrGetInstanceProcAddr);

            if (TryLoad(getProc, xrInstance, "xrRequestDisplayRefreshRateFB", out var requestPtr))
                _requestRefreshRate = Marshal.GetDelegateForFunctionPointer<RequestRefreshRateDelegate>(requestPtr);

            if (TryLoad(getProc, xrInstance, "xrGetDisplayRefreshRateFB", out var getPtr))
                _getRefreshRate = Marshal.GetDelegateForFunctionPointer<GetRefreshRateDelegate>(getPtr);

            _bindingsReady = _requestRefreshRate != null;
            return true;
        }

        protected override void OnSessionCreate(ulong xrSession)
        {
            _session = xrSession;
        }

        protected override void OnSessionBegin(ulong xrSession)
        {
            _session = xrSession;
            TryRequestMediaRate();
        }

        protected override void OnSessionDestroy(ulong xrSession)
        {
            if (_session == xrSession)
                _session = 0;
            _appliedThisSession = false;
        }

        protected override void OnInstanceDestroy(ulong xrInstance)
        {
            _session = 0;
            _bindingsReady = false;
            _appliedThisSession = false;
            _requestRefreshRate = null;
            _getRefreshRate = null;
        }

        /// <summary>
        /// Once per session. A second xrRequestDisplayRefreshRateFB while already
        /// at 72 Hz kicks TimeWarp for the rest of the run — video and menu smear
        /// together until the headset sleeps. That is the “second video” swim.
        /// </summary>
        public static bool TryRequestMediaRate()
        {
            Application.targetFrameRate = (int)MediaRefreshRateHz;

            if (_appliedThisSession)
                return true;

            if (!_bindingsReady || _requestRefreshRate == null || _session == 0)
                return false;

            var current = TryGetCurrentRate();
            if (current > 71f && current < 73f)
            {
                _appliedThisSession = true;
                return true;
            }

            var result = _requestRefreshRate(_session, MediaRefreshRateHz);
            _appliedThisSession = true;
            if (result != 0)
            {
                Debug.LogWarning($"[QuestVideo] Request {MediaRefreshRateHz} Hz failed: {result}");
                return false;
            }

            Debug.Log($"[QuestVideo] Display refresh → {MediaRefreshRateHz} Hz (media)");
            return true;
        }

        public static float TryGetCurrentRate()
        {
            if (_getRefreshRate == null || _session == 0)
                return 0f;

            return _getRefreshRate(_session, out var rate) == 0 ? rate : 0f;
        }

        static bool TryLoad(
            GetInstanceProcAddrDelegate getProc,
            ulong instance,
            string name,
            out IntPtr ptr)
        {
            ptr = IntPtr.Zero;
            try
            {
                var result = getProc(instance, name, out ptr);
                if (result != 0 || ptr == IntPtr.Zero)
                {
                    Debug.LogWarning($"[QuestVideo] Missing OpenXR fn {name} ({result})");
                    ptr = IntPtr.Zero;
                    return false;
                }

                return true;
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[QuestVideo] Load {name} failed — {ex.Message}");
                ptr = IntPtr.Zero;
                return false;
            }
        }
    }
}
