using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using Unity.XR.CoreUtils;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using UnityEngine.Video;
using UnityEngine.XR;
using UnityEngine.XR.Interaction.Toolkit.Interactors;
using UnityEngine.XR.OpenXR.Features.Extensions.PerformanceSettings;

#if UNITY_ANDROID && !UNITY_EDITOR
using UnityEngine.Android;
#endif

namespace QuestVideo
{
    public enum VideoPlaybackLayout
    {
        Flat = 0,
        Equirect360 = 1,
    }

    public static class QuestVideoLayout
    {
        static readonly string[] Markers360 =
        {
            "360", "equirect", "eqr", "spherical", "vr180", "vr_180",
            "vr360", "vr_360", "_vr", "-vr", "insta360",
        };

        public static VideoPlaybackLayout DetectFromFileName(string path)
        {
            var name = Path.GetFileNameWithoutExtension(path).ToLowerInvariant();
            if (string.IsNullOrEmpty(name))
                return VideoPlaybackLayout.Flat;

            foreach (var marker in Markers360)
            {
                if (name.Contains(marker))
                    return VideoPlaybackLayout.Equirect360;
            }

            return VideoPlaybackLayout.Flat;
        }
    }

    public static class QuestDownloadsPath
    {
        static readonly string[] AndroidFallbacks =
        {
            "/storage/emulated/0/Download",
            "/sdcard/Download",
            "/storage/emulated/0/Downloads",
            "/storage/emulated/0/Movies",
            "/storage/emulated/0/DCIM",
        };

        public static string GetDownloadsFolder()
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            try
            {
                using var env = new AndroidJavaClass("android.os.Environment");
                using var downloads = env.CallStatic<AndroidJavaObject>(
                    "getExternalStoragePublicDirectory",
                    env.GetStatic<string>("DIRECTORY_DOWNLOADS"));
                var path = downloads.Call<string>("getAbsolutePath");
                if (!string.IsNullOrWhiteSpace(path))
                    return path;
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"QuestDownloadsPath: JNI failed — {ex.Message}");
            }

            foreach (var candidate in AndroidFallbacks)
            {
                if (Directory.Exists(candidate))
                    return candidate;
            }

            return AndroidFallbacks[0];
#else
            var downloads = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "Downloads");
            return Directory.Exists(downloads) ? downloads : Application.persistentDataPath;
#endif
        }

        public static IReadOnlyList<string> GetSearchFolders()
        {
            var folders = new List<string> { GetDownloadsFolder() };
#if UNITY_ANDROID && !UNITY_EDITOR
            foreach (var candidate in AndroidFallbacks)
            {
                if (!folders.Contains(candidate))
                    folders.Add(candidate);
            }
#endif
            return folders;
        }

        public static string ToVideoPlayerUrl(string absolutePath)
        {
            if (string.IsNullOrWhiteSpace(absolutePath))
                return string.Empty;

            var normalized = absolutePath.Replace('\\', '/');
            if (normalized.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
                return normalized;

#if UNITY_STANDALONE_WIN || UNITY_EDITOR_WIN
            if (normalized.Length >= 2 && normalized[1] == ':')
                return "file:///" + normalized;
#endif
            return "file://" + normalized;
        }
    }

    public static class QuestVideoLibrary
    {
        static readonly HashSet<string> VideoExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".mp4", ".mov", ".mkv", ".webm", ".m4v", ".3gp", ".avi",
        };

        public static List<string> ScanDevice()
        {
            var results = new List<string>();

            foreach (var folder in QuestDownloadsPath.GetSearchFolders())
            {
                if (string.IsNullOrWhiteSpace(folder))
                    continue;

                try
                {
                    if (!Directory.Exists(folder))
                        continue;

                    foreach (var file in Directory.EnumerateFiles(folder))
                    {
                        if (IsVideoFile(file))
                            results.Add(file.Replace('\\', '/'));
                    }
                }
                catch (Exception ex)
                {
                    Debug.LogWarning($"QuestVideoLibrary: scan failed for {folder} — {ex.Message}");
                }
            }

#if UNITY_ANDROID && !UNITY_EDITOR
            if (results.Count == 0)
                results.AddRange(ScanViaMediaStore());
#endif

            var unique = new List<string>(new HashSet<string>(results, StringComparer.OrdinalIgnoreCase));
            unique.Sort(StringComparer.OrdinalIgnoreCase);
            return unique;
        }

#if UNITY_ANDROID && !UNITY_EDITOR
        static List<string> ScanViaMediaStore()
        {
            var results = new List<string>();
            AndroidJavaObject cursor = null;

            try
            {
                using var unityPlayer = new AndroidJavaClass("com.unity3d.player.UnityPlayer");
                using var activity = unityPlayer.GetStatic<AndroidJavaObject>("currentActivity");
                using var resolver = activity.Call<AndroidJavaObject>("getContentResolver");
                using var mediaClass = new AndroidJavaClass("android.provider.MediaStore$Video$Media");
                var externalUri = mediaClass.GetStatic<AndroidJavaObject>("EXTERNAL_CONTENT_URI");

                cursor = resolver.Call<AndroidJavaObject>(
                    "query", externalUri, new[] { "_data" }, null, null, "date_added DESC");
                if (cursor == null)
                    return results;

                var dataIndex = cursor.Call<int>("getColumnIndex", "_data");
                if (dataIndex < 0)
                    return results;

                var count = cursor.Call<int>("getCount");
                for (var i = 0; i < count; i++)
                {
                    if (!cursor.Call<bool>("moveToPosition", i))
                        continue;

                    var path = cursor.Call<string>("getString", dataIndex);
                    if (!string.IsNullOrWhiteSpace(path) && IsVideoFile(path))
                        results.Add(path.Replace('\\', '/'));
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"QuestVideoLibrary: MediaStore scan failed — {ex.Message}");
            }
            finally
            {
                cursor?.Call("close");
                cursor?.Dispose();
            }

            return results;
        }
#endif

        public static bool IsVideoFile(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return false;

            return VideoExtensions.Contains(Path.GetExtension(path));
        }

        public static string GetDisplayName(string path) =>
            string.IsNullOrWhiteSpace(path) ? "(none)" : Path.GetFileNameWithoutExtension(path);
    }

    public static class QuestKeepAwake
    {
        const int AndroidFlagKeepScreenOn = 128;

        // PowerManager wake lock levels.
        const int ScreenBrightWakeLock = 0x0000000a;
        const int PartialWakeLock = 0x00000001;
        const string WakeLockTag = "VideoVR:playback";

        // Horizon OS power service: "headset is on a face" / "stop the simulation".
        const string ProximityCloseAction = "com.oculus.vrpowermanager.prox_close";
        const string AutomationDisableAction = "com.oculus.vrpowermanager.automation_disable";

        static bool _windowFlagRequested;

#if UNITY_ANDROID && !UNITY_EDITOR
        static AndroidJavaObject _wakeLock;
        static bool _wakeLockUnavailable;
        static AndroidJavaObject _activity;
        static AndroidJavaObject _proxCloseIntent;
        static int _pokeFailStreak;
#endif

        /// <summary>
        /// Called repeatedly, including while a video plays. Touches the Unity-side
        /// timeout and the wake lock only — neither one relayouts the window, which
        /// is why this is safe at any moment.
        /// </summary>
        public static void KeepAlive()
        {
            // Only on change: every write goes to the Android window on the UI thread.
            if (Screen.sleepTimeout != SleepTimeout.NeverSleep)
                Screen.sleepTimeout = SleepTimeout.NeverSleep;
            AcquireWakeLock();
            PokeVrPowerManager();
        }

        /// <summary>
        /// Quest 3S has no proximity sensor and no wear detection, so Horizon OS
        /// decides the headset is idle from near-zero IMU motion and occluded
        /// tracking cameras — exactly what happens when it is taken off and put down.
        /// VrPowerManagerService owns that timer and ignores Android wake locks and
        /// screen_off_timeout, but the on-face broadcast it listens for resets it.
        /// Meta documents the action for automated testing; it is undocumented API,
        /// so a firmware change can silence it.
        /// https://developers.meta.com/horizon/documentation/unity/ts-scriptable-testing/
        /// </summary>
        public static void PokeVrPowerManager()
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            // Never permanently disable. One early failure used to set
            // _vrPowerPokeUnavailable forever, after which Quest 3S slept again.
            if (!SendVrPowerBroadcast(ProximityCloseAction))
            {
                _pokeFailStreak++;
                if (_pokeFailStreak >= 3)
                    ClearActivityCache();
            }
            else
            {
                _pokeFailStreak = 0;
            }
#endif
        }

        /// <summary>
        /// Hands the idle timer back to the OS. Without this the headset would stay
        /// awake after the app is gone, burning battery and risking screen burn-in.
        /// </summary>
        public static void RestoreAutoSleep()
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            SendVrPowerBroadcast(AutomationDisableAction);
#endif
        }

#if UNITY_ANDROID && !UNITY_EDITOR
        static void ClearActivityCache()
        {
            try { _proxCloseIntent?.Dispose(); } catch { /* ignore */ }
            _proxCloseIntent = null;
            try { _activity?.Dispose(); } catch { /* ignore */ }
            _activity = null;
        }
#endif

#if UNITY_ANDROID && !UNITY_EDITOR
        // activity / intent fields live with the other Android statics above.

        static bool SendVrPowerBroadcast(string action)
        {
            try
            {
                if (!EnsureActivity())
                    return false;

                if (action == ProximityCloseAction)
                {
                    _proxCloseIntent ??= new AndroidJavaObject("android.content.Intent", action);
                    _activity.Call("sendBroadcast", _proxCloseIntent);
                    return true;
                }

                using var intent = new AndroidJavaObject("android.content.Intent", action);
                _activity.Call("sendBroadcast", intent);
                return true;
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"QuestKeepAwake: {action} failed — {ex.Message}");
                return false;
            }
        }

        static bool EnsureActivity()
        {
            if (_activity != null)
                return true;

            using var unityPlayer = new AndroidJavaClass("com.unity3d.player.UnityPlayer");
            _activity = unityPlayer.GetStatic<AndroidJavaObject>("currentActivity");
            return _activity != null;
        }
#endif

        /// <summary>
        /// FLAG_KEEP_SCREEN_ON alone does not stop the Quest from sleeping while the
        /// user sits still watching a video: the OS also watches its own idle timer.
        /// A held wake lock is what keeps the display and CPU up across that timer.
        /// </summary>
        public static void AcquireWakeLock()
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            if (_wakeLockUnavailable)
                return;

            try
            {
                if (_wakeLock == null)
                    _wakeLock = CreateWakeLock();

                if (_wakeLock == null)
                {
                    _wakeLockUnavailable = true;
                    return;
                }

                // Always re-acquire. After pause/resume isHeld can lie and the lock
                // is quietly gone — that is how sleep returned mid-film.
                _wakeLock.Call("acquire");
            }
            catch (Exception ex)
            {
                _wakeLockUnavailable = true;
                Debug.LogWarning($"QuestKeepAwake: wake lock failed — {ex.Message}");
            }
#endif
        }

        public static void ReleaseWakeLock()
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            try
            {
                if (_wakeLock != null && _wakeLock.Call<bool>("isHeld"))
                    _wakeLock.Call("release");
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"QuestKeepAwake: wake lock release failed — {ex.Message}");
            }
#endif
        }

#if UNITY_ANDROID && !UNITY_EDITOR
        static AndroidJavaObject CreateWakeLock()
        {
            using var unityPlayer = new AndroidJavaClass("com.unity3d.player.UnityPlayer");
            using var activity = unityPlayer.GetStatic<AndroidJavaObject>("currentActivity");
            using var power = activity.Call<AndroidJavaObject>("getSystemService", "power");
            if (power == null)
                return null;

            // The screen-level lock is deprecated and some builds reject it, so the
            // CPU-only level is kept as a fallback: together with FLAG_KEEP_SCREEN_ON
            // it still holds the headset awake.
            var wakeLock = TryNewWakeLock(power, ScreenBrightWakeLock)
                           ?? TryNewWakeLock(power, PartialWakeLock);
            wakeLock?.Call("setReferenceCounted", false);
            return wakeLock;
        }

        static AndroidJavaObject TryNewWakeLock(AndroidJavaObject power, int level)
        {
            try
            {
                return power.Call<AndroidJavaObject>("newWakeLock", level, WakeLockTag);
            }
            catch (Exception)
            {
                return null;
            }
        }
#endif

        /// <summary>
        /// Adds the Android keep-screen-on flag once per activity.
        /// FLAG_KEEP_SCREEN_ON is sticky, so re-adding it buys nothing and costs a lot:
        /// addFlags must run on the Android UI thread, and calling it from Unity's
        /// thread triggers a window relayout that destroys the video output surface —
        /// the audio keeps playing while the picture dies.
        /// </summary>
        public static void ApplyWindowFlag()
        {
            KeepAlive();

            if (_windowFlagRequested)
                return;

            _windowFlagRequested = true;

#if UNITY_ANDROID && !UNITY_EDITOR
            try
            {
                using var unityPlayer = new AndroidJavaClass("com.unity3d.player.UnityPlayer");
                using var activity = unityPlayer.GetStatic<AndroidJavaObject>("currentActivity");
                activity.Call("runOnUiThread", new AndroidJavaRunnable(AddKeepScreenOnFlag));
            }
            catch (Exception ex)
            {
                _windowFlagRequested = false;
                Debug.LogWarning($"QuestKeepAwake: {ex.Message}");
            }
#endif
        }

        /// <summary>
        /// Re-arms the flag after the activity may have been recreated, for example
        /// on the way back from the Android settings screen.
        /// </summary>
        public static void Invalidate()
        {
            _windowFlagRequested = false;
#if UNITY_ANDROID && !UNITY_EDITOR
            ClearActivityCache();
            _pokeFailStreak = 0;
            // Allow a fresh wake-lock create if the previous one died with the activity.
            _wakeLockUnavailable = false;
            try { _wakeLock?.Dispose(); } catch { /* ignore */ }
            _wakeLock = null;
#endif
        }

#if UNITY_ANDROID && !UNITY_EDITOR
        static void AddKeepScreenOnFlag()
        {
            try
            {
                using var unityPlayer = new AndroidJavaClass("com.unity3d.player.UnityPlayer");
                using var activity = unityPlayer.GetStatic<AndroidJavaObject>("currentActivity");
                using var window = activity.Call<AndroidJavaObject>("getWindow");
                window.Call("addFlags", AndroidFlagKeepScreenOn);
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"QuestKeepAwake: addFlags failed — {ex.Message}");
            }
        }
#endif
    }

    /// <summary>
    /// Keeps the Quest compositor's eye buffers still. Changing URP renderScale
    /// after startup reallocates those buffers; TimeWarp then smears the whole
    /// view — video and menu together — which looks like blur and floating.
    /// The decoder keeps playing, so the film itself does not freeze.
    /// Foveation stays OFF: on video it shimmered and looked like shake.
    /// </summary>
    public static class QuestThermalGuard
    {
        const float TargetRenderScale = 1f;
        // URP assets are already 2x. Forcing 4x here heated the 3S: video 1 held
        // 72 Hz, then halfway through video 2 TimeWarp latched on and video 3
        // inherited it. 2x still hides the crawling edges that MSAA 1 caused.
        const int TargetMsaa = 2;

        static bool _camerasConfigured;
        static bool _perfHintsSent;
        static bool _applied;

        /// <summary>
        /// GPU stays sustained-high so fill rate holds 72 Hz. CPU stays low:
        /// decode is hardware, and boosting CPU is what cooked the 3S by the
        /// middle of the second clip.
        /// </summary>
        public static void ApplySustainedPerformance()
        {
            if (_perfHintsSent)
                return;

            var cpu = XrPerformanceSettingsFeature.SetPerformanceLevelHint(
                PerformanceDomain.Cpu, PerformanceLevelHint.SustainedLow);
            var gpu = XrPerformanceSettingsFeature.SetPerformanceLevelHint(
                PerformanceDomain.Gpu, PerformanceLevelHint.SustainedHigh);
            _perfHintsSent = cpu || gpu;
            Debug.Log($"[QuestVideo] Performance hints: CPU sustained-low {cpu}, GPU sustained-high {gpu}");
        }

        public static void Apply()
        {
            // Once. Apply() also runs on every focus return (system overlay, hand
            // gesture menu). Re-writing MSAA / render scale mid-film rebuilds the XR
            // eye buffers and the picture starts floating for the rest of the session.
            if (!_applied)
            {
                _applied = true;
                QualitySettings.vSyncCount = 0;
                QualitySettings.antiAliasing = TargetMsaa;
                QualitySettings.shadows = UnityEngine.ShadowQuality.Disable;
                QualitySettings.realtimeReflectionProbes = false;
                QualitySettings.anisotropicFiltering = AnisotropicFiltering.Disable;

                var urp = GraphicsSettings.currentRenderPipeline as UniversalRenderPipelineAsset;
                if (urp != null)
                {
                    urp.renderScale = TargetRenderScale;
                    urp.msaaSampleCount = TargetMsaa;
                    urp.supportsHDR = false;
                    urp.useAdaptivePerformance = false;
                }

                XRSettings.eyeTextureResolutionScale = TargetRenderScale;
            }

            ApplySustainedPerformance();

            var displays = new List<UnityEngine.XR.XRDisplaySubsystem>();
            SubsystemManager.GetInstances(displays);
            foreach (var display in displays)
            {
                if (display == null || !display.running || display.foveatedRenderingLevel == 0f)
                    continue;
                display.foveatedRenderingLevel = 0f;
            }

            if (!_camerasConfigured)
            {
                _camerasConfigured = true;
                foreach (var cam in UnityEngine.Object.FindObjectsOfType<Camera>(true))
                {
                    if (cam == null)
                        continue;
                    cam.allowMSAA = true;
                    cam.allowHDR = false;
                }

                Debug.Log($"[QuestVideo] Thermal guard: MSAA {TargetMsaa}, scale {TargetRenderScale}, foveation off, scale locked");
            }
        }
    }

    public static class QuestAndroidPermissions
    {
        const string HandTrackingPermission = "com.oculus.permission.HAND_TRACKING";

        public static void RequestHandTracking()
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            if (!Permission.HasUserAuthorizedPermission(HandTrackingPermission))
                Permission.RequestUserPermission(HandTrackingPermission);
#endif
        }

        public static bool HasVideoReadAccess()
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            if (Permission.HasUserAuthorizedPermission("android.permission.READ_MEDIA_VIDEO"))
                return true;

            if (GetApiLevel() < 33
                && Permission.HasUserAuthorizedPermission(Permission.ExternalStorageRead))
                return true;

            return false;
#else
            return true;
#endif
        }

        public static void RequestVideoReadAccess()
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            foreach (var permission in BuildRequiredPermissions())
                Permission.RequestUserPermission(permission);
#endif
        }

        public static void OpenAppSettings()
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            try
            {
                using var unityPlayer = new AndroidJavaClass("com.unity3d.player.UnityPlayer");
                using var activity = unityPlayer.GetStatic<AndroidJavaObject>("currentActivity");
                var packageName = activity.Call<string>("getPackageName");
                using var uriClass = new AndroidJavaClass("android.net.Uri");
                using var uri = uriClass.CallStatic<AndroidJavaObject>("fromParts", "package", packageName, null);
                using var intent = new AndroidJavaObject(
                    "android.content.Intent",
                    "android.settings.APPLICATION_DETAILS_SETTINGS",
                    uri);
                intent.Call<AndroidJavaObject>("addFlags", 0x10000000);
                activity.Call("startActivity", intent);
                ScheduleRelaunch(18000);
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"QuestAndroidPermissions: OpenAppSettings failed — {ex.Message}");
            }
#endif
        }

#if UNITY_ANDROID && !UNITY_EDITOR
        /// <summary>
        /// Quest gives no reliable way back from the Android settings screen,
        /// so schedule a relaunch on the Android main thread while Unity is paused.
        /// </summary>
        static void ScheduleRelaunch(int delayMs)
        {
            try
            {
                using var looper = new AndroidJavaClass("android.os.Looper");
                using var mainLooper = looper.CallStatic<AndroidJavaObject>("getMainLooper");
                using var handler = new AndroidJavaObject("android.os.Handler", mainLooper);
                handler.Call("postDelayed", new RelaunchAppRunnable(), (long)delayMs);
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"QuestAndroidPermissions: ScheduleRelaunch failed — {ex.Message}");
            }
        }

        sealed class RelaunchAppRunnable : AndroidJavaProxy
        {
            public RelaunchAppRunnable() : base("java.lang.Runnable") { }

            public void run()
            {
                try
                {
                    using var unityPlayer = new AndroidJavaClass("com.unity3d.player.UnityPlayer");
                    using var activity = unityPlayer.GetStatic<AndroidJavaObject>("currentActivity");
                    using var context = activity.Call<AndroidJavaObject>("getApplicationContext");
                    var packageName = activity.Call<string>("getPackageName");
                    using var pm = context.Call<AndroidJavaObject>("getPackageManager");
                    using var launchIntent = pm.Call<AndroidJavaObject>("getLaunchIntentForPackage", packageName);
                    if (launchIntent == null)
                        return;

                    launchIntent.Call<AndroidJavaObject>("addFlags", 0x10200000);
                    launchIntent.Call<AndroidJavaObject>("addFlags", 0x20000000);
                    context.Call("startActivity", launchIntent);
                }
                catch (Exception ex)
                {
                    Debug.LogWarning($"QuestAndroidPermissions: relaunch failed — {ex.Message}");
                }
            }
        }

        static string[] BuildRequiredPermissions()
        {
            var needed = new List<string>();
            if (!Permission.HasUserAuthorizedPermission("android.permission.READ_MEDIA_VIDEO"))
                needed.Add("android.permission.READ_MEDIA_VIDEO");

            if (GetApiLevel() < 33
                && !Permission.HasUserAuthorizedPermission(Permission.ExternalStorageRead))
                needed.Add(Permission.ExternalStorageRead);

            return needed.ToArray();
        }

        static int GetApiLevel()
        {
            using var version = new AndroidJavaClass("android.os.Build$VERSION");
            return version.GetStatic<int>("SDK_INT");
        }
#endif
    }

    /// <summary>
    /// VR player for flat and 360° videos stored on the headset.
    /// Head-locked panel; pinch clicks buttons and toggles the panel.
    /// Flat video is a cinema screen in the room. 360 is a world around the head.
    /// </summary>
    public class QuestVideoCinemaApp : MonoBehaviour
    {
        enum AppState
        {
            Loading = 0,
            Browse = 1,
            Playing = 2,
        }

        enum LayoutChoice
        {
            Auto = 0,
            Sphere360 = 1,
            Flat = 2,
        }

        sealed class PanelButton
        {
            public GameObject Root;
            public Transform Face;
            public MeshRenderer FaceRenderer;
            public TextMesh Caption;
            public Color BaseColor;
            public Color HighlightColor;
            public Action OnClick;

            public bool IsVisible => Root != null && Root.activeInHierarchy;

            public void SetVisible(bool visible)
            {
                if (Root != null)
                    Root.SetActive(visible);
            }

            public void SetHighlight(bool highlighted)
            {
                if (FaceRenderer == null)
                    return;

                QuestVideoRenderUtil.SetMaterialColor(
                    FaceRenderer.sharedMaterial, highlighted ? HighlightColor : BaseColor);
            }
        }

        const string Version = "v5.28";
        const int PageSize = 6;
        // QuestNavKeepAwake and Meta testing docs poke every 2s. The 3S IMU idle
        // timer is only a few seconds — 4s was long enough for sleep to win again.
        const float KeepAwakeInterval = 2f;
        // Lower than 1080p: stereo URP + full HD blit tips Quest 3S under 72 Hz.
        const int VideoRenderWidth = 1280;
        const int VideoRenderHeight = 720;
        // 360 wraps the frame around the whole head, so 720p there is ~3.5 px per
        // degree — pure blur. The sphere gets its own target at the video's size.
        const int Max360Width = 3840;
        // Squared metres. ~5 cm: after heat, SLAM noise is a few cm; rewriting the
        // sphere every LateUpdate is what TimeWarp turns into late-session shake.
        const float SphereFollowDeadzoneSqr = 0.0025f;

        [Header("Flat screen")]
        [SerializeField] float screenDistance = 2.8f;
        [SerializeField] float screenWidth = 4.4f;
        [SerializeField] float screenHeight = 2.475f;

        [Header("360 sphere")]
        [SerializeField] float sphereRadius = 48f;

        [Header("Panel placement")]
        [SerializeField] float panelDistance = 0.78f;

        GameObject _playerHost;
        VideoPlayer _player;
        RenderTexture _renderTexture;
        AudioSource _audioSource;
        Material _videoMaterial360;
        Material _flatVideoMaterial;
        Material _backdropMaterial;
        GameObject _flatRoot;
        GameObject _sphere360Root;
        MeshRenderer _flatVideoRenderer;
        MeshRenderer _sphereVideoRenderer;
        Transform _headAnchor;
        XROrigin _xrOrigin;

        GameObject _backdropRoot;
        GameObject _pointerRoot;
        LineRenderer _pointerLine;
        Transform _pointerDot;
        Transform _pointerHandle;
        PanelButton _hovered;

        GameObject _panelRoot;
        GameObject _panelContent;
        GameObject _browseGroup;
        GameObject _playGroup;
        TextMesh _browseTitle;
        TextMesh _browseMessage;
        TextMesh _browseHint;
        TextMesh _playTitle;
        TextMesh _playMessage;

        readonly List<PanelButton> _buttons = new List<PanelButton>();
        readonly List<PanelButton> _videoButtons = new List<PanelButton>();
        PanelButton _btnRefresh;
        PanelButton _btnSettings;
        PanelButton _btnPrevPage;
        PanelButton _btnNextPage;
        PanelButton _btnPlayPause;
        PanelButton _btnChooseVideo;
        PanelButton _btnMode;
        PanelButton _btnLayout;
        VideoPlaybackLayout _layout = VideoPlaybackLayout.Flat;
        LayoutChoice _layoutChoice = LayoutChoice.Auto;
        RenderTexture _sphereTexture;
        MeshFilter _flatScreenFilter;
        Mesh _flatScreenMesh;

        readonly List<string> _videos = new List<string>();
        AppState _state = AppState.Loading;
        bool _panelVisible = true;
        bool _ready;
        int _page;
        int _index = -1;
        bool _isPlaying;
        float _nextKeepAwakeTime;
        float _blackoutUntil;
        float _nextBlackoutTime;
        float _nextHintTime;
        Coroutine _playPrepareRoutine;
        bool _silentPrepare;

        void Awake()
        {
            _blackoutUntil = Time.unscaledTime + 12f;
            BuildBlackBackdrop();
            ApplyCinemaEnvironment();
        }

        void Start() => StartCoroutine(Boot());

        IEnumerator Boot()
        {
            yield return WaitForXrOrigin(6f);

            _headAnchor = ResolveHeadAnchor();
            BuildVideoPlayer();
            BuildFlatScreen();
            Build360Sphere();
            BuildPanel();
            BuildPointer();

            HideScreens();
            RestoreXrVisuals();
            HideForeignRenderers();
            StopUnusedHandCasts();
            ApplyCinemaEnvironment();
            FollowHead();
            QuestThermalGuard.Apply();
            Application.targetFrameRate = (int)QuestMediaRefreshRateFeature.MediaRefreshRateHz;
            QuestMediaRefreshRateFeature.TryRequestMediaRate();
            QuestHandTrackingFeature.TryRequestDefaultRate();

            // Done here, once, so no JNI window call ever lands on the playback path.
            QuestKeepAwake.ApplyWindowFlag();

            SetState(AppState.Loading);
            SetBrowseMessage("Запит дозволу…");
            _ready = true;

            yield return RequestPermissions();

            RescanLibrary();
            SetState(AppState.Browse);
        }

        IEnumerator RequestPermissions()
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            QuestAndroidPermissions.RequestHandTracking();

            for (var attempt = 0; attempt < 2; attempt++)
            {
                if (QuestAndroidPermissions.HasVideoReadAccess())
                    break;

                QuestAndroidPermissions.RequestVideoReadAccess();

                var timeout = 25f;
                while (timeout > 0f && !QuestAndroidPermissions.HasVideoReadAccess())
                {
                    timeout -= Time.unscaledDeltaTime;
                    yield return null;
                }
            }

            QuestAndroidPermissions.RequestHandTracking();
#else
            yield break;
#endif
        }

        IEnumerator WaitForXrOrigin(float timeoutSeconds)
        {
            var elapsed = 0f;
            while (elapsed < timeoutSeconds)
            {
                var origin = FindObjectOfType<XROrigin>();
                if (origin != null && origin.Camera != null)
                    yield break;

                elapsed += Time.unscaledDeltaTime;
                yield return null;
            }
        }

        void Update()
        {
            KeepAwakeTick();

            if (!_ready)
            {
                EnforceBlackEnvironment();
                return;
            }

            // While the panel is hidden the only input that matters is A / empty pinch.
            // Skip ray casting, hint string rebuilds and blackout scans — they allocate
            // and write transforms for no user-visible change during a long film.
            if (!_panelVisible && _state == AppState.Playing)
            {
                TryRestartFinishedClip();
                if (QuestControllerInput.TogglePressedThisFrame())
                    OnTogglePanel();
                else if (QuestControllerInput.ClickPressedThisFrame())
                    ClickHovered();
                return;
            }

            TryRestartFinishedClip();
            EnforceBlackEnvironment();
            UpdatePointer();
            UpdatePointerHint();

            if (QuestControllerInput.TogglePressedThisFrame())
                OnTogglePanel();

            if (QuestControllerInput.ClickPressedThisFrame())
                ClickHovered();
        }

        /// <summary>
        /// After the XR pose driver. Once the panel/backdrop are parented to the
        /// camera, skip further writes — rewriting every LateUpdate still dirties
        /// the transform hierarchy and TimeWarp turns that into shake.
        /// </summary>
        void LateUpdate()
        {
            var needHeadFollow = _panelRoot == null
                || _panelRoot.transform.parent == null
                || (_backdropRoot != null && _backdropRoot.transform.parent == null)
                || (_headAnchor == null);

            if (needHeadFollow)
                FollowHead();

            KeepOriginAtZero();
            FollowSphereToHead();
        }

        // ---------------------------------------------------------------- input

        void OnTogglePanel()
        {
            // Only playback may hide the panel: otherwise there is no way back.
            if (_state != AppState.Playing)
            {
                SetPanelVisible(true);
                return;
            }

            SetPanelVisible(!_panelVisible);
        }

        /// <summary>
        /// Draws our own ray and reticle: the XRI line visual ignores plain colliders
        /// and shoots straight through the panel, so it cannot be used for aiming.
        /// </summary>
        void UpdatePointer()
        {
            if (_pointerRoot == null)
                return;

            if (!_panelVisible || !QuestControllerInput.TryGetPointerRay(out var ray))
            {
                SetHovered(null);
                _pointerRoot.SetActive(false);
                return;
            }

            _pointerRoot.SetActive(true);

            PanelButton hit = null;
            var hitDistance = float.MaxValue;

            foreach (var button in _buttons)
            {
                if (!button.IsVisible)
                    continue;

                if (!QuestVideoRenderUtil.RayHitsQuad(button.Face, ray, 5f, out var distance))
                    continue;

                if (distance >= hitDistance)
                    continue;

                hitDistance = distance;
                hit = button;
            }

            SetHovered(hit);

            var direction = ray.direction.normalized;
            var end = ray.origin + direction * (hit != null ? hitDistance : 1.5f);

            // With the gaze fallback the ray starts inside the head and would be
            // invisible, so it is pushed out in front of the camera.
            var gaze = QuestControllerInput.GetPointerSource() == PointerSource.Gaze;
            var start = gaze ? ray.origin + direction * 0.3f : ray.origin;

            _pointerLine.SetPosition(0, start);
            _pointerLine.SetPosition(1, end);

            _pointerHandle.gameObject.SetActive(!gaze);
            if (!gaze)
            {
                _pointerHandle.position = ray.origin;
                _pointerHandle.rotation = Quaternion.LookRotation(direction);
            }

            _pointerDot.gameObject.SetActive(hit != null);
            if (hit != null)
            {
                _pointerDot.position = end - direction * 0.006f;
                _pointerDot.rotation = Quaternion.LookRotation(direction);
            }
        }

        /// <summary>
        /// Reports where the ray comes from, so a missing controller is visible on the
        /// panel instead of looking like the app ignoring input.
        /// </summary>
        void UpdatePointerHint()
        {
            if (_browseHint == null || Time.unscaledTime < _nextHintTime)
                return;

            _nextHintTime = Time.unscaledTime + 0.25f;

            string source;
            switch (QuestControllerInput.GetPointerSource())
            {
                case PointerSource.Hand:
                    source = $"рука ({QuestControllerInput.GetHandCount()})";
                    break;
                case PointerSource.TrackedPose:
                case PointerSource.Controller:
                    source = $"контролер ({QuestControllerInput.GetControllerCount()})";
                    break;
                case PointerSource.Gaze:
                    source = "погляд, контролер не знайдено";
                    break;
                default:
                    source = "немає";
                    break;
            }

            var line = "Щипок — вибрати · щипок вбік — панель · луч: " + source;
            if (_browseHint.text != line)
                _browseHint.text = line;
        }

        void SetHovered(PanelButton button)
        {
            if (_hovered == button)
                return;

            _hovered?.SetHighlight(false);
            _hovered = button;
            _hovered?.SetHighlight(true);
        }

        void ClickHovered()
        {
            var button = _hovered;
            if (button != null && button.IsVisible)
            {
                SetHovered(null);
                button.OnClick?.Invoke();
                return;
            }

            // Hands have no A button. Pinch into empty space shows and hides the
            // panel during playback; controller trigger must not do this.
            if (_state == AppState.Playing && QuestControllerInput.ClickCameFromHand())
                OnTogglePanel();
        }

        // ---------------------------------------------------------------- state

        void SetState(AppState state)
        {
            _state = state;

            if (state != AppState.Playing)
                _panelVisible = true;

            RefreshPanel();
        }

        void SetPanelVisible(bool visible)
        {
            _panelVisible = visible;
            if (_panelContent != null)
                _panelContent.SetActive(visible);
        }

        void RescanLibrary()
        {
            _videos.Clear();
            _videos.AddRange(QuestVideoLibrary.ScanDevice());
            _page = 0;
        }

        void OnRefreshClicked()
        {
            RescanLibrary();
            SetState(AppState.Browse);
        }

        void OnSettingsClicked()
        {
            SetBrowseMessage("Відкриваю налаштування…");
            QuestAndroidPermissions.OpenAppSettings();
        }

        void OnChooseVideoClicked()
        {
            Pause();
            RescanLibrary();
            SetState(AppState.Browse);
        }

        void OnPlayPauseClicked()
        {
            if (_isPlaying)
                Pause();
            else
                Play();

            RefreshPanel();
        }

        void OnVideoRowClicked(int slot)
        {
            var videoIndex = _page * PageSize + slot;
            if (videoIndex < 0 || videoIndex >= _videos.Count)
                return;

            LoadVideo(videoIndex);
        }

        void ChangePage(int delta)
        {
            _page = Mathf.Clamp(_page + delta, 0, PageCount - 1);
            RefreshPanel();
        }

        int PageCount => Mathf.Max(1, Mathf.CeilToInt(_videos.Count / (float)PageSize));

        // ---------------------------------------------------------------- playback

        void LoadVideo(int index)
        {
            if (index < 0 || index >= _videos.Count || _playerHost == null)
                return;

            StopPlaybackRoutines();
            _index = index;
            _playPrepareRoutine = StartCoroutine(LoadAndPlay(_videos[index], seamless: false));
        }

        /// <summary>
        /// One VideoPlayer and one RenderTexture for the whole session.
        /// DestroyImmediate of the texture that the cinema is sampling is what
        /// started the swim on video 2: Vulkan/OpenXR kept presenting a dead
        /// image and TimeWarp smeared video and menu together.
        /// Idle restart is Stop + empty url + Prepare on the same component.
        /// </summary>
        IEnumerator LoadAndPlay(string path, bool seamless)
        {
            var url = QuestDownloadsPath.ToVideoPlayerUrl(path);

            if (!seamless)
            {
                ApplyLayout(ResolveLayout(path));
                ClearVideoTexture();
                _state = AppState.Playing;
                SetPlayMessage("Завантаження…");
                RefreshPanel();
            }

            yield return ReidleCurrentPlayer(url, newClip: !seamless);
            _playPrepareRoutine = null;

            if (_player == null)
                yield break;

            if (!_player.isPrepared)
            {
                SetPlayMessage("Не вдалось відкрити відео");
                SetPanelVisible(true);
                RefreshPanel();
                yield break;
            }

            BindVideoTarget();

            if (seamless)
            {
                ContinuePlayback();
                yield break;
            }

            PlaceCinemaForCurrentLayout();
            Play();
            SetPanelVisible(false);
        }

        IEnumerator ReidleCurrentPlayer(string url, bool newClip)
        {
            if (_player == null)
                CreatePlayerComponent();

            var busy = _player.isPlaying
                       || _player.isPrepared
                       || !string.IsNullOrEmpty(_player.url);
            if (busy)
            {
                _silentPrepare = true;
                _player.loopPointReached -= OnVideoLoopReached;
                _player.Stop();
                _player.url = string.Empty;
                if (_audioSource != null)
                    _audioSource.Stop();
                if (newClip)
                {
                    // MediaCodec.release is asynchronous. Two frames was not enough:
                    // clip 2 started clean, then leftover codec plus heat dropped
                    // XR frames halfway through.
                    var until = Time.unscaledTime + 0.25f;
                    while (Time.unscaledTime < until)
                        yield return null;
                    System.GC.Collect(0, System.GCCollectionMode.Optimized);
                    yield return null;
                }
                else
                {
                    yield return null;
                    yield return null;
                }

                _player.targetTexture = CurrentVideoTarget();
                _player.loopPointReached += OnVideoLoopReached;
            }

            ConfigurePlayer(url);
            _player.Prepare();
            yield return WaitUntilPrepared();
            _silentPrepare = false;
        }

        IEnumerator WaitUntilPrepared()
        {
            var timeout = 25f;
            while (_player != null && !_player.isPrepared && timeout > 0f)
            {
                timeout -= Time.unscaledDeltaTime;
                yield return null;
            }
        }

        void ConfigurePlayer(string url)
        {
            _player.source = VideoSource.Url;
            _player.url = url;
            _player.isLooping = false;
            // Decoder must not stall the XR thread. A skipped video frame is
            // cheaper than TimeWarp smearing video and menu together.
            _player.skipOnDrop = true;
            _player.timeUpdateMode = VideoTimeUpdateMode.UnscaledGameTime;
        }

        void OnVideoLoopReached(VideoPlayer source)
        {
            RestartCurrentClipIdle();
        }

        /// <summary>
        /// Backup if loopPointReached is skipped: a non-looping player simply
        /// stops, and we treat that as the end of a pass.
        /// </summary>
        void TryRestartFinishedClip()
        {
            if (_state != AppState.Playing || !_isPlaying || _playPrepareRoutine != null)
                return;
            if (_player == null || _player.isPlaying)
                return;
            if (_silentPrepare)
                return;
            if (!_player.isPrepared)
                return;

            RestartCurrentClipIdle();
        }

        void RestartCurrentClipIdle()
        {
            if (_state != AppState.Playing || _playPrepareRoutine != null)
                return;
            if (_index < 0 || _index >= _videos.Count)
                return;

            _playPrepareRoutine = StartCoroutine(LoadAndPlay(_videos[_index], seamless: true));
        }

        void StripLeftoverPlayers()
        {
            if (_playerHost == null)
            {
                _player = null;
                return;
            }

            var leftover = _playerHost.GetComponents<VideoPlayer>();
            for (var i = 0; i < leftover.Length; i++)
            {
                if (leftover[i] != null)
                    DestroyImmediate(leftover[i]);
            }

            _player = null;
        }

        void ReleasePlayer()
        {
            if (_player != null)
            {
                _player.prepareCompleted -= OnVideoPrepared;
                _player.errorReceived -= OnVideoError;
                _player.loopPointReached -= OnVideoLoopReached;
                _player.Stop();
                _player.url = string.Empty;
                _player.targetTexture = null;
            }

            if (_audioSource != null)
                _audioSource.Stop();

            StripLeftoverPlayers();
        }

        void StopPlaybackRoutines()
        {
            if (_playPrepareRoutine != null)
            {
                StopCoroutine(_playPrepareRoutine);
                _playPrepareRoutine = null;
            }
        }

        void Play()
        {
            if (_player == null)
                return;

            _player.isLooping = false;
            _player.skipOnDrop = true;
            _player.Play();
            _isPlaying = true;
            QuestMediaRefreshRateFeature.TryRequestMediaRate();
            QuestThermalGuard.ApplySustainedPerformance();
            QuestKeepAwake.KeepAlive();
            _nextKeepAwakeTime = Time.unscaledTime + KeepAwakeInterval;
            SetPlayMessage("Щипок по кнопці · щипок вбік — панель");
        }

        void ContinuePlayback()
        {
            if (_player == null)
                return;

            _player.isLooping = false;
            _player.skipOnDrop = true;
            _player.Play();
            _isPlaying = true;
        }

        void Pause()
        {
            if (_player == null)
                return;

            _player.Pause();
            _isPlaying = false;
        }

        void KeepAwakeTick()
        {
            if (Time.unscaledTime < _nextKeepAwakeTime)
                return;

            _nextKeepAwakeTime = Time.unscaledTime + KeepAwakeInterval;
            QuestKeepAwake.KeepAlive();
        }

        void OnVideoError(VideoPlayer source, string message)
        {
            Debug.LogError("[QuestVideo] " + message);
            SetPlayMessage("Помилка відео");
            SetPanelVisible(true);
            RefreshPanel();
        }

        void OnVideoPrepared(VideoPlayer source)
        {
            FitFlatScreenToVideo();
            if (!_silentPrepare)
                PlaceCinemaForCurrentLayout();
        }

        /// <summary>
        /// Without this the target keeps the last frame of the previous clip, which
        /// looks exactly like the new video failing to start.
        /// </summary>
        void ClearVideoTexture()
        {
            ClearTarget(_renderTexture);
            ClearTarget(_sphereTexture);
        }

        static void ClearTarget(RenderTexture target)
        {
            if (target == null)
                return;

            var previous = RenderTexture.active;
            RenderTexture.active = target;
            GL.Clear(true, true, Color.black);
            RenderTexture.active = previous;
        }

        VideoPlaybackLayout ResolveLayout(string path)
        {
            switch (_layoutChoice)
            {
                case LayoutChoice.Sphere360:
                    return VideoPlaybackLayout.Equirect360;
                case LayoutChoice.Flat:
                    return VideoPlaybackLayout.Flat;
                default:
                    return QuestVideoLayout.DetectFromFileName(path);
            }
        }

        RenderTexture CurrentVideoTarget()
        {
            return _layout == VideoPlaybackLayout.Equirect360 && _sphereTexture != null
                ? _sphereTexture
                : _renderTexture;
        }

        /// <summary>
        /// Flat keeps the 720p target it always had. 360 renders into a target
        /// sized to the video (capped at 4K) so the sphere is not a smear.
        /// </summary>
        void BindVideoTarget()
        {
            if (_player == null)
                return;

            var target = _renderTexture;
            if (_layout == VideoPlaybackLayout.Equirect360)
                target = EnsureSphereTexture((int)_player.width, (int)_player.height) ?? _renderTexture;

            if (_player.targetTexture != target)
                _player.targetTexture = target;

            BindVideoTexture(_videoMaterial360, target);
            BindVideoTexture(_flatVideoMaterial, target);
        }

        RenderTexture EnsureSphereTexture(int videoWidth, int videoHeight)
        {
            if (videoWidth < 2 || videoHeight < 2)
                return _sphereTexture;

            var width = Mathf.Min(videoWidth, Max360Width) & ~1;
            var height = Mathf.Max(2, Mathf.RoundToInt(width * (videoHeight / (float)videoWidth))) & ~1;
            if (_sphereTexture != null && _sphereTexture.width == width && _sphereTexture.height == height)
                return _sphereTexture;

            var old = _sphereTexture;
            _sphereTexture = CreateVideoTarget(width, height, "QuestVideoTexture360");
            if (old != null)
                StartCoroutine(ReleaseTextureLater(old));
            return _sphereTexture;
        }

        /// <summary>The compositor may still sample last frame's target; free it a few frames later.</summary>
        IEnumerator ReleaseTextureLater(RenderTexture texture)
        {
            for (var i = 0; i < 4; i++)
                yield return null;

            if (texture == null || texture == _sphereTexture || texture == _renderTexture)
                yield break;

            texture.Release();
            Destroy(texture);
        }

        static RenderTexture CreateVideoTarget(int width, int height, string name)
        {
            var texture = new RenderTexture(width, height, 0, RenderTextureFormat.ARGB32)
            {
                name = name,
                antiAliasing = 1,
                useMipMap = false,
                autoGenerateMips = false,
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear,
            };
            texture.Create();
            return texture;
        }

        void OnModeClicked()
        {
            _layoutChoice = _layoutChoice switch
            {
                LayoutChoice.Auto => LayoutChoice.Sphere360,
                LayoutChoice.Sphere360 => LayoutChoice.Flat,
                _ => LayoutChoice.Auto,
            };
            RefreshPanel();
        }

        void OnLayoutToggleClicked()
        {
            ApplyLayout(_layout == VideoPlaybackLayout.Equirect360
                ? VideoPlaybackLayout.Flat
                : VideoPlaybackLayout.Equirect360);
            BindVideoTarget();
            FitFlatScreenToVideo();
            RefreshPanel();
        }

        static string ModeCaption(LayoutChoice choice)
        {
            switch (choice)
            {
                case LayoutChoice.Sphere360:
                    return "Режим: 360°";
                case LayoutChoice.Flat:
                    return "Режим: плоске";
                default:
                    return "Режим: авто (за назвою)";
            }
        }

        void FitFlatScreenToVideo()
        {
            if (_flatVideoRenderer == null || _player == null)
                return;

            var width = (float)_player.width;
            var height = (float)_player.height;
            if (width < 1f || height < 1f)
                return;

            var videoAspect = width / height;
            var screenAspect = screenWidth / screenHeight;
            if (videoAspect > screenAspect)
                SetCurvedScreenSize(screenWidth, screenWidth / videoAspect);
            else
                SetCurvedScreenSize(screenHeight * videoAspect, screenHeight);
        }

        // ---------------------------------------------------------------- panel

        void BuildPanel()
        {
            _panelRoot = new GameObject("VideoVrPanel");
            _panelContent = new GameObject("Content");
            _panelContent.transform.SetParent(_panelRoot.transform, false);

            BuildBrowseGroup();
            BuildPlayGroup();

            SetPanelVisible(true);
        }

        void BuildPointer()
        {
            _pointerRoot = new GameObject("VideoVrPointer");

            var lineGo = new GameObject("Ray");
            lineGo.transform.SetParent(_pointerRoot.transform, false);

            _pointerLine = lineGo.AddComponent<LineRenderer>();
            _pointerLine.useWorldSpace = true;
            _pointerLine.positionCount = 2;
            _pointerLine.widthMultiplier = 0.008f;
            _pointerLine.numCapVertices = 0;
            _pointerLine.numCornerVertices = 0;
            _pointerLine.alignment = LineAlignment.View;
            _pointerLine.textureMode = LineTextureMode.Stretch;
            _pointerLine.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            _pointerLine.receiveShadows = false;
            _pointerLine.sharedMaterial = QuestVideoRenderUtil.UiMaterial(
                new Color(0.35f, 0.85f, 1f, 1f), QuestVideoRenderUtil.QueuePointer);

            var dot = QuestVideoRenderUtil.CreateQuad(
                _pointerRoot.transform, "Dot", Vector3.zero, new Vector2(0.02f, 0.02f),
                new Color(1f, 0.95f, 0.4f, 1f), QuestVideoRenderUtil.QueuePointer);

            // The reticle must never block the ray it belongs to.
            Destroy(dot.GetComponent<Collider>());
            _pointerDot = dot.transform;

            // Self-lit stand-in for the controller: the scene lights are all off, so
            // the rig's own controller models would render pitch black.
            var handle = GameObject.CreatePrimitive(PrimitiveType.Cube);
            handle.name = "Handle";
            handle.transform.SetParent(_pointerRoot.transform, false);
            handle.transform.localScale = Vector3.one * 0.03f;
            Destroy(handle.GetComponent<Collider>());

            var handleRenderer = handle.GetComponent<MeshRenderer>();
            handleRenderer.sharedMaterial = QuestVideoRenderUtil.UiMaterial(
                new Color(0.35f, 0.85f, 1f, 1f), QuestVideoRenderUtil.QueuePointer);
            handleRenderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            handleRenderer.receiveShadows = false;
            handleRenderer.lightProbeUsage = UnityEngine.Rendering.LightProbeUsage.Off;
            _pointerHandle = handle.transform;

            _pointerRoot.SetActive(false);
        }

        void BuildBrowseGroup()
        {
            _browseGroup = new GameObject("Browse");
            _browseGroup.transform.SetParent(_panelContent.transform, false);

            QuestVideoRenderUtil.CreateQuad(
                _browseGroup.transform, "Bg", Vector3.zero,
                new Vector2(1.66f, 1.26f), new Color(0.06f, 0.09f, 0.16f, 1f),
                QuestVideoRenderUtil.QueueBackground);

            _browseTitle = QuestVideoRenderUtil.CreateLegacyText(
                _browseGroup.transform, "Title", "Оберіть відео", 0.034f,
                Color.white, new Vector3(0f, 0.52f, -0.02f));

            _browseMessage = QuestVideoRenderUtil.CreateLegacyText(
                _browseGroup.transform, "Message", "", 0.022f,
                new Color(0.70f, 0.78f, 0.92f, 1f), new Vector3(0f, 0.44f, -0.02f));

            for (var i = 0; i < PageSize; i++)
            {
                var slot = i;
                var y = 0.30f - i * 0.105f;
                var button = CreateButton(
                    _browseGroup.transform, "Video" + i,
                    new Vector3(0f, y, -0.01f), new Vector2(1.50f, 0.092f),
                    new Color(0.20f, 0.28f, 0.44f, 1f), "-", 0.024f,
                    () => OnVideoRowClicked(slot));

                _videoButtons.Add(button);
            }

            _btnPrevPage = CreateButton(
                _browseGroup.transform, "PrevPage",
                new Vector3(-0.58f, -0.36f, -0.01f), new Vector2(0.34f, 0.10f),
                new Color(0.26f, 0.32f, 0.48f, 1f), "‹", 0.030f,
                () => ChangePage(-1));

            _btnRefresh = CreateButton(
                _browseGroup.transform, "Refresh",
                new Vector3(0f, -0.36f, -0.01f), new Vector2(0.70f, 0.10f),
                new Color(0.10f, 0.62f, 0.34f, 1f), "Оновити список", 0.024f,
                OnRefreshClicked);

            _btnNextPage = CreateButton(
                _browseGroup.transform, "NextPage",
                new Vector3(0.58f, -0.36f, -0.01f), new Vector2(0.34f, 0.10f),
                new Color(0.26f, 0.32f, 0.48f, 1f), "›", 0.030f,
                () => ChangePage(+1));

            _btnSettings = CreateButton(
                _browseGroup.transform, "Settings",
                new Vector3(0f, -0.49f, -0.01f), new Vector2(1.00f, 0.10f),
                new Color(0.16f, 0.38f, 0.80f, 1f), "Відкрити налаштування", 0.024f,
                OnSettingsClicked);

            // Same slot as Settings: that one only shows without permission.
            _btnMode = CreateButton(
                _browseGroup.transform, "Mode",
                new Vector3(0f, -0.49f, -0.01f), new Vector2(1.00f, 0.10f),
                new Color(0.55f, 0.30f, 0.75f, 1f), ModeCaption(_layoutChoice), 0.024f,
                OnModeClicked);

            _browseHint = QuestVideoRenderUtil.CreateLegacyText(
                _browseGroup.transform, "Hint", "Наведіть луч і натисніть тригер", 0.019f,
                new Color(0.52f, 0.60f, 0.74f, 1f), new Vector3(0f, -0.58f, -0.02f));
        }

        void BuildPlayGroup()
        {
            _playGroup = new GameObject("Playback");
            _playGroup.transform.SetParent(_panelContent.transform, false);

            // Kept low so the control bar covers as little of the screen as possible.
            QuestVideoRenderUtil.CreateQuad(
                _playGroup.transform, "Bg", new Vector3(0f, -0.42f, 0f),
                new Vector2(1.56f, 0.56f), new Color(0.06f, 0.09f, 0.16f, 1f),
                QuestVideoRenderUtil.QueueBackground);

            _playTitle = QuestVideoRenderUtil.CreateLegacyText(
                _playGroup.transform, "Title", "", 0.026f,
                Color.white, new Vector3(0f, -0.26f, -0.02f));

            _btnPlayPause = CreateButton(
                _playGroup.transform, "PlayPause",
                new Vector3(-0.50f, -0.43f, -0.01f), new Vector2(0.46f, 0.16f),
                new Color(0.10f, 0.62f, 0.34f, 1f), "Пауза", 0.026f,
                OnPlayPauseClicked);

            _btnLayout = CreateButton(
                _playGroup.transform, "Layout",
                new Vector3(0f, -0.43f, -0.01f), new Vector2(0.46f, 0.16f),
                new Color(0.55f, 0.30f, 0.75f, 1f), "360°", 0.026f,
                OnLayoutToggleClicked);

            _btnChooseVideo = CreateButton(
                _playGroup.transform, "ChooseVideo",
                new Vector3(0.50f, -0.43f, -0.01f), new Vector2(0.46f, 0.16f),
                new Color(0.16f, 0.38f, 0.80f, 1f), "Обрати відео", 0.024f,
                OnChooseVideoClicked);

            _playMessage = QuestVideoRenderUtil.CreateLegacyText(
                _playGroup.transform, "Message", "Щипок по кнопці · щипок вбік — панель", 0.019f,
                new Color(0.52f, 0.60f, 0.74f, 1f), new Vector3(0f, -0.59f, -0.02f));
        }

        PanelButton CreateButton(
            Transform parent,
            string name,
            Vector3 localPosition,
            Vector2 size,
            Color color,
            string caption,
            float characterSize,
            Action onClick)
        {
            var root = new GameObject("Btn_" + name);
            root.transform.SetParent(parent, false);
            root.transform.localPosition = localPosition;
            root.transform.localRotation = Quaternion.identity;

            var face = QuestVideoRenderUtil.CreateQuad(
                root.transform, "Face", Vector3.zero, size, color,
                QuestVideoRenderUtil.QueueButton);

            var label = QuestVideoRenderUtil.CreateLegacyText(
                root.transform, "Caption", caption, characterSize,
                Color.white, new Vector3(0f, 0f, -0.01f));

            var button = new PanelButton
            {
                Root = root,
                Face = face.transform,
                FaceRenderer = face.GetComponent<MeshRenderer>(),
                Caption = label,
                BaseColor = color,
                HighlightColor = Color.Lerp(color, Color.white, 0.5f),
                OnClick = onClick,
            };

            _buttons.Add(button);
            return button;
        }

        void RefreshPanel()
        {
            if (_panelRoot == null)
                return;

            var browsing = _state != AppState.Playing;
            _browseGroup.SetActive(browsing);
            _playGroup.SetActive(!browsing);

            if (browsing)
                RefreshBrowseGroup();
            else
                RefreshPlayGroup();

            SetPanelVisible(_panelVisible);
        }

        void RefreshBrowseGroup()
        {
            var hasPermission = QuestAndroidPermissions.HasVideoReadAccess();
            _page = Mathf.Clamp(_page, 0, PageCount - 1);

            if (_state == AppState.Loading)
            {
                _browseTitle.text = "VideoVR " + Version;
                foreach (var button in _videoButtons)
                    button.SetVisible(false);

                _btnRefresh.SetVisible(false);
                _btnPrevPage.SetVisible(false);
                _btnNextPage.SetVisible(false);
                _btnSettings.SetVisible(false);
                _btnMode.SetVisible(false);
                return;
            }

            _browseTitle.text = "Оберіть відео";

            if (!hasPermission)
            {
                SetBrowseMessage("Немає дозволу на читання відео");
            }
            else if (_videos.Count == 0)
            {
                SetBrowseMessage("Відео не знайдено. Покладіть .mp4 у Download");
            }
            else
            {
                SetBrowseMessage(PageCount > 1
                    ? $"Знайдено {_videos.Count} · сторінка {_page + 1}/{PageCount}"
                    : $"Знайдено {_videos.Count} відео");
            }

            for (var i = 0; i < _videoButtons.Count; i++)
            {
                var videoIndex = _page * PageSize + i;
                var visible = videoIndex < _videos.Count;
                _videoButtons[i].SetVisible(visible);

                if (visible)
                {
                    _videoButtons[i].Caption.text =
                        Shorten(QuestVideoLibrary.GetDisplayName(_videos[videoIndex]), 34);
                }
            }

            _btnRefresh.SetVisible(true);
            _btnPrevPage.SetVisible(PageCount > 1 && _page > 0);
            _btnNextPage.SetVisible(PageCount > 1 && _page < PageCount - 1);
            _btnSettings.SetVisible(!hasPermission);
            _btnMode.SetVisible(hasPermission);
            _btnMode.Caption.text = ModeCaption(_layoutChoice);
        }

        void RefreshPlayGroup()
        {
            if (_index >= 0 && _index < _videos.Count)
                _playTitle.text = Shorten(QuestVideoLibrary.GetDisplayName(_videos[_index]), 36);

            _btnPlayPause.Caption.text = _isPlaying ? "Пауза" : "Грати";
            _btnPlayPause.SetVisible(true);
            _btnLayout.Caption.text = _layout == VideoPlaybackLayout.Equirect360 ? "Плоске" : "360°";
            _btnLayout.SetVisible(true);
            _btnChooseVideo.SetVisible(true);
        }

        void SetBrowseMessage(string message)
        {
            if (_browseMessage != null)
                _browseMessage.text = message;
            Debug.Log("[QuestVideo] " + message);
        }

        void SetPlayMessage(string message)
        {
            if (_playMessage != null && _playMessage.text != message)
                _playMessage.text = message;
        }

        static string Shorten(string value, int maxLength)
        {
            if (string.IsNullOrEmpty(value))
                return "-";

            return value.Length <= maxLength ? value : value.Substring(0, maxLength - 1) + "…";
        }

        // ---------------------------------------------------------------- scene

        void BuildVideoPlayer()
        {
            _playerHost = new GameObject("QuestVideoPlayer");
            _playerHost.transform.SetParent(transform, false);

            _renderTexture = CreateVideoTarget(VideoRenderWidth, VideoRenderHeight, "QuestVideoTexture");

            _videoMaterial360 = CreateVideoMaterial(doubleSided: true);

            _audioSource = _playerHost.AddComponent<AudioSource>();
            _audioSource.playOnAwake = false;
            _audioSource.spatialBlend = 0f;

            CreatePlayerComponent();
        }

        void CreatePlayerComponent()
        {
            _player = _playerHost.AddComponent<VideoPlayer>();
            _player.playOnAwake = false;
            _player.isLooping = false;
            _player.renderMode = VideoRenderMode.RenderTexture;
            _player.targetTexture = _renderTexture;
            _player.audioOutputMode = VideoAudioOutputMode.AudioSource;
            _player.SetTargetAudioSource(0, _audioSource);
            _player.skipOnDrop = true;
            _player.timeUpdateMode = VideoTimeUpdateMode.UnscaledGameTime;
            _player.waitForFirstFrame = true;
            _player.prepareCompleted += OnVideoPrepared;
            _player.errorReceived += OnVideoError;
            _player.loopPointReached += OnVideoLoopReached;
        }

        void BuildFlatScreen()
        {
            _flatRoot = new GameObject("FlatScreen");

            var screen = new GameObject("VideoScreen");
            screen.transform.SetParent(_flatRoot.transform, false);
            _flatScreenFilter = screen.AddComponent<MeshFilter>();
            SetCurvedScreenSize(screenWidth, screenHeight);

            _flatVideoMaterial = CreateVideoMaterial(doubleSided: true);
            _flatVideoRenderer = screen.AddComponent<MeshRenderer>();
            _flatVideoRenderer.sharedMaterial = _flatVideoMaterial;
            _flatVideoRenderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            _flatVideoRenderer.receiveShadows = false;
            _flatVideoRenderer.lightProbeUsage = UnityEngine.Rendering.LightProbeUsage.Off;
        }

        /// <summary>
        /// IMAX-style arc centred on the viewer (radius = screenDistance), so every
        /// column of the picture is the same distance from the eyes. Width is the
        /// arc length; the viewer sits on local +Z.
        /// </summary>
        void SetCurvedScreenSize(float width, float height)
        {
            if (_flatScreenFilter == null)
                return;

            const int Columns = 64;
            var radius = Mathf.Max(0.5f, screenDistance);
            var halfAngle = width * 0.5f / radius;

            var vertices = new Vector3[(Columns + 1) * 2];
            var uvs = new Vector2[vertices.Length];
            var normals = new Vector3[vertices.Length];
            var triangles = new int[Columns * 6];

            for (var i = 0; i <= Columns; i++)
            {
                var u = i / (float)Columns;
                var angle = Mathf.Lerp(-halfAngle, halfAngle, u);
                var x = radius * Mathf.Sin(angle);
                var z = radius * (1f - Mathf.Cos(angle));
                var normal = new Vector3(-Mathf.Sin(angle), 0f, Mathf.Cos(angle));

                // The root faces the viewer with local +X on the viewer's left,
                // so u runs right-to-left in local space to read correctly.
                vertices[i * 2] = new Vector3(x, -height * 0.5f, z);
                vertices[i * 2 + 1] = new Vector3(x, height * 0.5f, z);
                uvs[i * 2] = new Vector2(1f - u, 0f);
                uvs[i * 2 + 1] = new Vector2(1f - u, 1f);
                normals[i * 2] = normal;
                normals[i * 2 + 1] = normal;
            }

            for (var i = 0; i < Columns; i++)
            {
                var v = i * 2;
                var t = i * 6;
                triangles[t] = v;
                triangles[t + 1] = v + 1;
                triangles[t + 2] = v + 2;
                triangles[t + 3] = v + 2;
                triangles[t + 4] = v + 1;
                triangles[t + 5] = v + 3;
            }

            if (_flatScreenMesh == null)
            {
                _flatScreenMesh = new Mesh { name = "CurvedVideoScreen" };
                _flatScreenMesh.MarkDynamic();
            }
            else
            {
                _flatScreenMesh.Clear();
            }

            _flatScreenMesh.vertices = vertices;
            _flatScreenMesh.uv = uvs;
            _flatScreenMesh.normals = normals;
            _flatScreenMesh.triangles = triangles;
            _flatScreenMesh.RecalculateBounds();
            _flatScreenFilter.sharedMesh = _flatScreenMesh;
        }

        void Build360Sphere()
        {
            _sphere360Root = new GameObject("Sphere360");

            var sphere = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            sphere.name = "SkySphere";
            sphere.transform.SetParent(_sphere360Root.transform, false);
            // Mirror X only. Unity's sphere reads correctly from outside; flipping
            // all three axes turned the 360 picture upside down when seen from inside.
            sphere.transform.localScale = new Vector3(-sphereRadius, sphereRadius, sphereRadius);
            Destroy(sphere.GetComponent<Collider>());
            _sphereVideoRenderer = sphere.GetComponent<MeshRenderer>();
            _sphereVideoRenderer.sharedMaterial = _videoMaterial360;

            _sphere360Root.SetActive(false);
        }

        void HideScreens()
        {
            if (_flatRoot != null) _flatRoot.SetActive(false);
            if (_sphere360Root != null) _sphere360Root.SetActive(false);
        }

        void ApplyLayout(VideoPlaybackLayout layout)
        {
            _layout = layout;
            var is360 = layout == VideoPlaybackLayout.Equirect360;
            if (_flatRoot != null) _flatRoot.SetActive(!is360);
            if (_sphere360Root != null) _sphere360Root.SetActive(is360);

            if (is360)
                Place360Sphere();
            else
                PlaceFlatCinema();
        }

        /// <summary>
        /// Loaded from Resources for the same reason as the UI shader: a shader that
        /// no scene material references is stripped, and Shader.Find then returns null.
        /// </summary>
        static Shader ResolveVideoShader()
        {
            var shader = Resources.Load<Shader>("QuestVideoUnlit")
                         ?? Shader.Find("QuestVideo/UnlitVideo");
            if (shader == null)
                Debug.LogError("[QuestVideo] Video shader is missing from Resources.");
            return shader;
        }

        Material CreateVideoMaterial(bool doubleSided)
        {
            var shader = ResolveVideoShader();
            var mat = shader != null
                ? new Material(shader)
                : new Material(Shader.Find("Unlit/Texture"));
            BindVideoTexture(mat, _renderTexture != null
                ? (Texture)_renderTexture
                : Texture2D.blackTexture);

            if (mat.HasProperty("_Cull"))
            {
                mat.SetFloat("_Cull", doubleSided
                    ? (float)UnityEngine.Rendering.CullMode.Off
                    : (float)UnityEngine.Rendering.CullMode.Back);
            }

            return mat;
        }

        static void BindVideoTexture(Material mat, Texture texture)
        {
            if (mat == null || texture == null)
                return;

            if (mat.HasProperty("_BaseMap"))
                mat.SetTexture("_BaseMap", texture);
            if (mat.HasProperty("_MainTex"))
                mat.SetTexture("_MainTex", texture);
            mat.mainTexture = texture;
        }

        // ---------------------------------------------------------------- placement

        void FollowHead()
        {
            var anchor = ResolveHeadAnchor();
            if (anchor == null)
                return;

            _headAnchor = anchor;

            // Head-lock the black dome once. Teleporting a 200 m mesh every frame
            // with no motion vectors is what Quest TimeWarp turns into whole-app shake
            // once the thermal throttle kicks in after a long session.
            if (_backdropRoot != null && _backdropRoot.transform.parent != anchor)
            {
                _backdropRoot.transform.SetParent(anchor, false);
                _backdropRoot.transform.localPosition = Vector3.zero;
                _backdropRoot.transform.localRotation = Quaternion.identity;
            }

            if (_panelRoot == null)
                return;

            if (_panelRoot.transform.parent != anchor)
            {
                _panelRoot.transform.SetParent(anchor, false);
                _panelRoot.transform.localPosition = new Vector3(0f, -0.02f, panelDistance);
                _panelRoot.transform.localRotation = Quaternion.identity;
            }
        }

        void FollowSphereToHead()
        {
            if (_sphere360Root == null || !_sphere360Root.activeSelf || _headAnchor == null)
                return;

            // Sitting still for a long film: skip the write. Moving an unwarped mesh
            // every frame is the other half of the late-session shake.
            var target = _headAnchor.position;
            if ((target - _sphere360Root.transform.position).sqrMagnitude < SphereFollowDeadzoneSqr)
                return;

            _sphere360Root.transform.position = target;
        }

        void PlaceCinemaForCurrentLayout()
        {
            if (_layout == VideoPlaybackLayout.Equirect360)
                Place360Sphere();
            else
                PlaceFlatCinema();
        }

        /// <summary>
        /// Cinema screen locked to the XR room, not the headset. Parenting to the
        /// tracking origin keeps it in front after Quest recenters; parenting to
        /// the world left it at (0,0,z) while the head jumped to the real pose.
        /// </summary>
        void PlaceFlatCinema()
        {
            if (_flatRoot == null)
                return;

            var head = _headAnchor != null ? _headAnchor : ResolveHeadAnchor();
            if (head == null)
                return;

            var space = TrackingSpace();
            var up = space != null ? space.up : Vector3.up;
            var forward = CinemaForward(head, up);
            var worldPos = head.position + forward * screenDistance;
            var worldRot = Quaternion.LookRotation(-forward, up);

            _flatRoot.transform.SetParent(space, true);
            _flatRoot.transform.position = worldPos;
            _flatRoot.transform.rotation = worldRot;
        }

        /// <summary>
        /// 360 stays around the user: the sphere moves with the head but does not
        /// rotate with it, so looking left/right shows the sides of the video.
        /// </summary>
        void Place360Sphere()
        {
            if (_sphere360Root == null)
                return;

            var head = _headAnchor != null ? _headAnchor : ResolveHeadAnchor();
            if (head == null)
                return;

            var space = TrackingSpace();
            var up = space != null ? space.up : Vector3.up;
            var forward = CinemaForward(head, up);

            _sphere360Root.transform.SetParent(space, true);
            _sphere360Root.transform.position = head.position;
            _sphere360Root.transform.rotation = Quaternion.LookRotation(forward, up);
        }

        static Vector3 CinemaForward(Transform head, Vector3 up)
        {
            var forward = Vector3.ProjectOnPlane(head.forward, up);
            if (forward.sqrMagnitude < 0.001f)
                forward = Vector3.ProjectOnPlane(head.forward, head.up);
            if (forward.sqrMagnitude < 0.001f)
                forward = head.forward;
            return forward.normalized;
        }

        XROrigin CachedOrigin()
        {
            if (_xrOrigin == null || _xrOrigin.Camera == null)
                _xrOrigin = FindObjectOfType<XROrigin>(true);
            return _xrOrigin;
        }

        Transform TrackingSpace()
        {
            var origin = CachedOrigin();
            return origin != null ? origin.transform : null;
        }

        Transform ResolveHeadAnchor()
        {
            var origin = CachedOrigin();
            if (origin != null && origin.Camera != null)
                return origin.Camera.transform;

            var cam = Camera.main;
            return cam != null ? cam.transform : null;
        }

        /// <summary>
        /// The XR template scene keeps a lit room around the player, and its camera
        /// is configured after our Awake, so the blackout is re-applied for a while.
        /// </summary>
        void EnforceBlackEnvironment()
        {
            if (Time.unscaledTime > _blackoutUntil || Time.unscaledTime < _nextBlackoutTime)
                return;

            _nextBlackoutTime = Time.unscaledTime + 0.1f;
            ApplyCinemaEnvironment();
        }

        void ApplyCinemaEnvironment()
        {
            RenderSettings.skybox = null;
            RenderSettings.sun = null;
            RenderSettings.ambientMode = UnityEngine.Rendering.AmbientMode.Flat;
            RenderSettings.ambientLight = Color.black;
            RenderSettings.fog = false;
            RenderSettings.defaultReflectionMode =
                UnityEngine.Rendering.DefaultReflectionMode.Custom;
            RenderSettings.customReflectionTexture = null;

            foreach (var cam in FindObjectsOfType<Camera>(true))
            {
                cam.clearFlags = CameraClearFlags.SolidColor;
                cam.backgroundColor = Color.black;

                var urp = cam.GetUniversalAdditionalCameraData();
                if (urp != null)
                    urp.renderPostProcessing = false;
            }

            foreach (var light in FindObjectsOfType<Light>(true))
                light.enabled = false;
        }

        /// <summary>
        /// An opaque black dome around the head. It replaces the skybox from the first
        /// frame and stops Quest passthrough from showing through empty pixels.
        /// It is larger than the 360° video sphere, so depth testing keeps video in
        /// front. This must not use the transparent UI shader.
        /// </summary>
        void BuildBlackBackdrop()
        {
            if (_backdropRoot != null)
                return;

            _backdropRoot = new GameObject("BlackBackdrop");
            _backdropRoot.transform.position = transform.position;

            var dome = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            dome.name = "Dome";
            dome.transform.SetParent(_backdropRoot.transform, false);
            dome.transform.localScale = Vector3.one * -200f;

            var collider = dome.GetComponent<Collider>();
            if (collider != null)
                Destroy(collider);

            // ZWrite Off on purpose. Opaque ZWrite + the 200 m head dome fights
            // the cinema quad and paints moving black bands across the picture,
            // even at boot, before any video has looped.
            _backdropMaterial = QuestVideoRenderUtil.UiMaterial(Color.black, 1000);
            _backdropMaterial.name = "BlackBackdropMaterial";
            if (_backdropMaterial.HasProperty("_Cull"))
                _backdropMaterial.SetFloat("_Cull", (float)UnityEngine.Rendering.CullMode.Off);

            var renderer = dome.GetComponent<MeshRenderer>();
            renderer.sharedMaterial = _backdropMaterial;
            renderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            renderer.receiveShadows = false;
            renderer.lightProbeUsage = UnityEngine.Rendering.LightProbeUsage.Off;
        }

        /// <summary>
        /// Makes sure nothing left the controller models switched off. Interactor line
        /// renderers stay disabled because the app draws its own aiming ray.
        /// </summary>
        /// <summary>
        /// The starter rig still sphere-casts from both hands every frame. That work
        /// starts exactly when the cameras see hands, and the cinema UI does not use
        /// those casters — pinch is read directly.
        /// </summary>
        void StopUnusedHandCasts()
        {
            var origin = FindObjectOfType<XROrigin>(true);
            if (origin == null)
                return;

            foreach (var interactor in origin.GetComponentsInChildren<NearFarInteractor>(true))
            {
                if (interactor != null)
                    interactor.enabled = false;
            }

            foreach (var interactor in origin.GetComponentsInChildren<XRRayInteractor>(true))
            {
                if (interactor != null)
                    interactor.enabled = false;
            }

            // The starter rig has Move + Gravity (terminal velocity 90 m/s) and this
            // scene has no floor, so the origin free-falls for the whole session.
            // Kilometres from zero, float precision turns every rendered pixel into
            // millimetre jitter that grows with time. The origin must never move.
            foreach (var provider in origin.GetComponentsInChildren<UnityEngine.XR.Interaction.Toolkit.Locomotion.LocomotionProvider>(true))
            {
                if (provider != null)
                    provider.enabled = false;
            }

            foreach (var body in origin.GetComponentsInChildren<UnityEngine.XR.Interaction.Toolkit.Locomotion.XRBodyTransformer>(true))
            {
                if (body != null)
                    body.enabled = false;
            }

            foreach (var controller in origin.GetComponentsInChildren<CharacterController>(true))
            {
                if (controller != null)
                    controller.enabled = false;
            }

            KeepOriginAtZero();
        }

        void KeepOriginAtZero()
        {
            var origin = CachedOrigin();
            if (origin == null || origin.transform.position.sqrMagnitude < 0.01f)
                return;

            Debug.LogWarning($"[QuestVideo] XR Origin drifted to {origin.transform.position}, reset to zero");
            origin.transform.position = Vector3.zero;
        }

        /// <summary>
        /// The XR template scene still draws floors and props into the eye buffer.
        /// Lights are off so it looks black, but the GPU is still filling those
        /// meshes. Hands and controllers on the XR Origin stay enabled.
        /// </summary>
        void HideForeignRenderers()
        {
            var origin = CachedOrigin();
            foreach (var renderer in FindObjectsOfType<Renderer>(true))
            {
                if (renderer == null || IsCinemaRenderer(renderer.transform))
                    continue;
                if (origin != null && renderer.transform.IsChildOf(origin.transform))
                    continue;
                renderer.enabled = false;
            }
        }

        bool IsCinemaRenderer(Transform t)
        {
            return IsUnder(_flatRoot, t)
                   || IsUnder(_sphere360Root, t)
                   || IsUnder(_panelRoot, t)
                   || IsUnder(_backdropRoot, t)
                   || IsUnder(_pointerRoot, t);
        }

        static bool IsUnder(GameObject root, Transform t)
        {
            return root != null && (t == root.transform || t.IsChildOf(root.transform));
        }

        void RestoreXrVisuals()
        {
            var origin = FindObjectOfType<XROrigin>(true);
            if (origin == null)
                return;

            foreach (var renderer in origin.GetComponentsInChildren<Renderer>(true))
            {
                if (renderer is LineRenderer)
                    continue;

                renderer.enabled = true;
            }
        }

        // ---------------------------------------------------------------- lifecycle

        void OnApplicationPause(bool paused)
        {
            if (paused)
            {
                // While a film is meant to keep running, never hand sleep back to the
                // OS on a brief pause (tracking blip / permission dialog). That call
                // was re-arming auto-sleep and beating our prox_close pokes.
                if (_state != AppState.Playing)
                {
                    QuestKeepAwake.ReleaseWakeLock();
                    QuestKeepAwake.RestoreAutoSleep();
                }

                return;
            }

            QuestKeepAwake.Invalidate();
            QuestKeepAwake.KeepAlive();
            OnReturnedToApp();
        }

        void OnApplicationFocus(bool hasFocus)
        {
            if (!hasFocus)
                return;

            QuestKeepAwake.Invalidate();
            QuestKeepAwake.KeepAlive();
            OnReturnedToApp();
        }

        void OnReturnedToApp()
        {
            if (!_ready)
                return;

            QuestKeepAwake.KeepAlive();

            QuestThermalGuard.Apply();

            // The permission dialog itself pauses the app; let Boot finish first.
            if (_state == AppState.Playing || _state == AppState.Loading)
                return;

            // The activity may have been recreated, so the window flag is re-armed —
            // but never while a video is on screen.
            QuestKeepAwake.Invalidate();
            QuestKeepAwake.ApplyWindowFlag();

            if (QuestAndroidPermissions.HasVideoReadAccess() && _videos.Count == 0)
                RescanLibrary();

            SetState(AppState.Browse);
        }

        void OnDestroy()
        {
            QuestKeepAwake.ReleaseWakeLock();
            QuestKeepAwake.RestoreAutoSleep();

            StopPlaybackRoutines();

            ReleasePlayer();

            if (_videoMaterial360 != null)
                Destroy(_videoMaterial360);
            if (_flatVideoMaterial != null)
                Destroy(_flatVideoMaterial);
            if (_backdropMaterial != null)
                Destroy(_backdropMaterial);

            if (_renderTexture != null)
            {
                _renderTexture.Release();
                Destroy(_renderTexture);
            }

            if (_sphereTexture != null)
            {
                _sphereTexture.Release();
                Destroy(_sphereTexture);
            }

            if (_flatScreenMesh != null)
                Destroy(_flatScreenMesh);
        }
    }
}

