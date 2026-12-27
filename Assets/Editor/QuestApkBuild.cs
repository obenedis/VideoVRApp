#if UNITY_EDITOR
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEditor.XR.Management;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.XR.OpenXR;
using UnityEngine.XR.OpenXR.Features;
using UnityEngine.XR.OpenXR.Features.Interactions;
using UnityEngine.XR.OpenXR.Features.MetaQuestSupport;

namespace QuestVideo.Editor
{
    public static class QuestApkBuild
    {
        const string PackageName = "com.videovr.player";
        const string ProductName = "VideoVR";
        const string ScenePath = "Assets/Scenes/BasicScene.unity";
        const string ApkRelativePath = "Builds/VideoVR.apk";

        [MenuItem("VideoVR/Apply Quest 3S Settings")]
        public static void ApplyQuest3SSettings()
        {
            PlayerSettings.companyName = "VideoVR";
            PlayerSettings.productName = ProductName;
            PlayerSettings.bundleVersion = "5.4";
            PlayerSettings.SetApplicationIdentifier(NamedBuildTarget.Android, PackageName);
            PlayerSettings.Android.bundleVersionCode = 78;
            PlayerSettings.SetScriptingBackend(NamedBuildTarget.Android, ScriptingImplementation.IL2CPP);
            PlayerSettings.SetIl2CppCompilerConfiguration(NamedBuildTarget.Android, Il2CppCompilerConfiguration.Release);
            PlayerSettings.Android.targetArchitectures = AndroidArchitecture.ARM64;
            PlayerSettings.Android.minSdkVersion = AndroidSdkVersions.AndroidApiLevel32;
            PlayerSettings.Android.targetSdkVersion = AndroidSdkVersions.AndroidApiLevel33;
            PlayerSettings.Android.preferredInstallLocation = AndroidPreferredInstallLocation.ForceInternal;
            PlayerSettings.Android.forceInternetPermission = false;
            PlayerSettings.Android.forceSDCardPermission = true;
            PlayerSettings.Android.androidIsGame = true;
            PlayerSettings.Android.androidTVCompatibility = false;
            PlayerSettings.Android.blitType = AndroidBlitType.Never;
            PlayerSettings.Android.useCustomKeystore = false;
            PlayerSettings.Android.fullscreenMode = FullScreenMode.FullScreenWindow;
            PlayerSettings.SetMobileMTRendering(NamedBuildTarget.Android, true);
            // Meta Project Setup Tool rule for Quest: Graphics Jobs off. With Vulkan +
            // OpenXR they break frame pacing, the compositor reuses stale frames and
            // the whole view judders with black edges.
            PlayerSettings.graphicsJobs = false;
            // Vulkan, not OpenGLES3. On GLES the Android VideoPlayer blit goes black
            // after the first frame; the GfxDevice fix only landed in 2022.3.69f1 and
            // Unity's own advice for 2022.3.62f3 is to switch to Vulkan.
            // https://discussions.unity.com/t/videoplayer-glitches-on-some-android-devices/1650604
            PlayerSettings.SetGraphicsAPIs(BuildTarget.Android, new[] { GraphicsDeviceType.Vulkan });
            PlayerSettings.stereoRenderingPath = StereoRenderingPath.Instancing;
            PlayerSettings.defaultInterfaceOrientation = UIOrientation.LandscapeLeft;
            PlayerSettings.gpuSkinning = true;

            EditorUserBuildSettings.buildAppBundle = false;
            EditorUserBuildSettings.androidBuildSystem = AndroidBuildSystem.Gradle;
            EditorUserBuildSettings.androidBuildType = AndroidBuildType.Release;
            EditorUserBuildSettings.exportAsGoogleAndroidProject = false;
            EditorUserBuildSettings.development = false;
            EditorUserBuildSettings.connectProfiler = false;
            EditorUserBuildSettings.allowDebugging = false;
            EditorUserBuildSettings.androidCreateSymbols = AndroidCreateSymbols.Disabled;

            EnableCustomMainManifest();
            EnsureBuildScene();
            AssetDatabase.Refresh();
            EnsureVideoShaders();
            EnableOpenXrForAndroid();
            AssetDatabase.SaveAssets();
        }

        /// <summary>
        /// Quest URP builds strip Hidden/VideoDecode. The first RGB frame still
        /// appears, then YCbCr_To_RGB1 is missing and the picture dies while audio
        /// continues. Same report: discussions.unity.com/t/933902
        /// </summary>
        static void EnsureVideoShaders()
        {
            var graphics = new SerializedObject(
                Unsupported.GetSerializedAssetInterfaceSingleton("GraphicsSettings"));

            var includeMode = graphics.FindProperty("m_VideoShadersIncludeMode");
            if (includeMode != null)
                includeMode.intValue = 2; // VideoShadersIncludeMode.Always

            var required = new List<Shader>
            {
                AssetDatabase.LoadAssetAtPath<Shader>("Assets/Resources/QuestVideoUiUnlit.shader"),
                AssetDatabase.LoadAssetAtPath<Shader>("Assets/Resources/QuestVideoUnlit.shader"),
            };

            var list = graphics.FindProperty("m_AlwaysIncludedShaders");
            if (list != null)
            {
                foreach (var shader in required)
                {
                    if (shader == null)
                    {
                        Debug.LogWarning("QuestApkBuild: a required shader is missing.");
                        continue;
                    }

                    var alreadyListed = false;
                    for (var i = 0; i < list.arraySize; i++)
                    {
                        if (list.GetArrayElementAtIndex(i).objectReferenceValue == shader)
                        {
                            alreadyListed = true;
                            break;
                        }
                    }

                    if (alreadyListed)
                        continue;

                    list.InsertArrayElementAtIndex(list.arraySize);
                    list.GetArrayElementAtIndex(list.arraySize - 1).objectReferenceValue = shader;
                }
            }

            graphics.ApplyModifiedPropertiesWithoutUndo();
        }

        static void EnableCustomMainManifest()
        {
            var settings = new SerializedObject(Unsupported.GetSerializedAssetInterfaceSingleton("PlayerSettings"));
            var useCustomMainManifest = settings.FindProperty("useCustomMainManifest");
            if (useCustomMainManifest != null)
            {
                useCustomMainManifest.boolValue = true;
                settings.ApplyModifiedPropertiesWithoutUndo();
            }
        }

        const string PendingBuildKey = "VideoVR.PendingBuild";

        /// <summary>
        /// Batch-mode entry: apply settings and build in the same editor session.
        /// The menu path cannot do this — it queues until idle, which never comes with -quit.
        /// </summary>
        public static void BuildApkBatch()
        {
            ApplyQuest3SSettings();
            RunBuild();
            if (!File.Exists(Path.GetFullPath(Path.Combine(
                    Directory.GetParent(Application.dataPath).FullName, ApkRelativePath))))
                EditorApplication.Exit(1);
        }

        [MenuItem("VideoVR/Build APK for Quest 3S")]
        public static void BuildApk()
        {
            CloseBuildSettingsWindow();
            ApplyQuest3SSettings();

            // Applying settings reimports assets, which starts a script compile.
            // BuildPipeline.BuildPlayer throws while that runs, so queue the build
            // and let it start once the editor is idle again.
            SessionState.SetBool(PendingBuildKey, true);
            EditorApplication.update -= BuildWhenEditorIsIdle;
            EditorApplication.update += BuildWhenEditorIsIdle;
        }

        /// <summary>
        /// A compile triggers a domain reload that drops the update subscription,
        /// so the pending build is re-armed from SessionState after every reload.
        /// </summary>
        [InitializeOnLoadMethod]
        static void ResumePendingBuild()
        {
            if (!SessionState.GetBool(PendingBuildKey, false))
                return;

            EditorApplication.update -= BuildWhenEditorIsIdle;
            EditorApplication.update += BuildWhenEditorIsIdle;
        }

        static void BuildWhenEditorIsIdle()
        {
            if (EditorApplication.isCompiling || EditorApplication.isUpdating)
                return;

            EditorApplication.update -= BuildWhenEditorIsIdle;
            SessionState.SetBool(PendingBuildKey, false);
            RunBuild();
        }

        static void RunBuild()
        {
            CleanAndroidBuildCache();

            if (EditorUserBuildSettings.activeBuildTarget != BuildTarget.Android)
            {
                if (Application.isBatchMode)
                {
                    var switched = EditorUserBuildSettings.SwitchActiveBuildTarget(
                        NamedBuildTarget.Android, BuildTarget.Android);
                    if (!switched)
                    {
                        Debug.LogError("VideoVR: could not switch to Android.");
                        EditorApplication.Exit(1);
                        return;
                    }
                }
                else
                {
                    EditorApplication.delayCall += () =>
                    {
                        CloseBuildSettingsWindow();
                        var switched = EditorUserBuildSettings.SwitchActiveBuildTarget(
                            NamedBuildTarget.Android, BuildTarget.Android);
                        EditorUtility.DisplayDialog(
                            "VideoVR",
                            switched
                                ? "Unity is switching to Android. Wait until it finishes, then click VideoVR → Build APK for Quest 3S again."
                                : "Could not switch to Android.\n\nIn Unity Hub, install Android Build Support (SDK + NDK + OpenJDK) for Unity 2022.3.62f3, then try again.",
                            "OK");
                    };
                    return;
                }
            }

            var output = Path.GetFullPath(Path.Combine(Directory.GetParent(Application.dataPath).FullName, ApkRelativePath));
            Directory.CreateDirectory(Path.GetDirectoryName(output));

            var options = new BuildPlayerOptions
            {
                scenes = new[] { ScenePath },
                locationPathName = output,
                target = BuildTarget.Android,
                targetGroup = BuildTargetGroup.Android,
                options = BuildOptions.None,
            };

            var report = BuildPipeline.BuildPlayer(options);
            if (report.summary.result != BuildResult.Succeeded)
            {
                if (!Application.isBatchMode)
                {
                    EditorUtility.DisplayDialog(
                        "VideoVR",
                        "APK build failed. Open the Console for errors.\n\nTypical cause: Android Build Support is not installed in Unity Hub.",
                        "OK");
                }

                Debug.LogError("VideoVR APK build failed: " + report.summary.result);
                if (Application.isBatchMode)
                    EditorApplication.Exit(1);
                return;
            }

            EditorUtility.RevealInFinder(output);
            if (Application.isBatchMode)
            {
                Debug.Log("VideoVR APK ready: " + output);
                return;
            }

            EditorUtility.DisplayDialog(
                "VideoVR",
                "APK v5.4 ready:\n" + output
                + "\n\n1. Uninstall the old VideoVR from Quest first."
                + "\n2. Install this APK via MQDH."
                + "\n3. Permissions are requested automatically on first launch."
                + "\n4. Pick a video with the ray + trigger. A toggles the panel.",
                "OK");
        }

        static void CloseBuildSettingsWindow()
        {
            foreach (var window in Resources.FindObjectsOfTypeAll<EditorWindow>())
            {
                if (window != null && window.GetType().Name == "BuildPlayerWindow")
                    window.Close();
            }
        }

        static void CleanAndroidBuildCache()
        {
            var beeAndroid = Path.Combine(Directory.GetParent(Application.dataPath).FullName, "Library", "Bee", "Android");
            if (!Directory.Exists(beeAndroid))
                return;

            try
            {
                Directory.Delete(beeAndroid, true);
                Debug.Log("VideoVR: cleared Android build cache.");
            }
            catch (IOException ex)
            {
                Debug.LogWarning($"VideoVR: could not clear Android build cache: {ex.Message}");
            }
        }

        static void EnsureBuildScene()
        {
            EditorBuildSettings.scenes = new[]
            {
                new EditorBuildSettingsScene(ScenePath, true),
            };
        }

        static void EnableOpenXrForAndroid()
        {
            var xr = XRGeneralSettingsPerBuildTarget.XRGeneralSettingsForBuildTarget(BuildTargetGroup.Android);
            if (xr != null)
                xr.InitManagerOnStart = true;

            var openXr = OpenXRSettings.GetSettingsForBuildTargetGroup(BuildTargetGroup.Android);
            if (openXr == null)
                return;

            openXr.renderMode = OpenXRSettings.RenderMode.SinglePassInstanced;
            openXr.symmetricProjection = false;

            EnableFeature<MetaQuestFeature>(openXr, true);
            ConfigureMetaQuestFeature(openXr.GetFeature<MetaQuestFeature>());
            EnableFeature<OculusTouchControllerProfile>(openXr, true);

            // Quest 3 / 3S ships Touch Plus controllers. Enabling their profile as well
            // gives the runtime the native bindings, including the aim pose.
            EnableFeature<MetaQuestTouchPlusControllerProfile>(openXr, true);
            EnableFeature<MetaQuestTouchProControllerProfile>(openXr, false);

            // Pinch / aim when controllers are off. required=false in the manifest so
            // the app still runs with sticks; this profile is what OpenXR binds to.
            EnableFeature<HandInteractionProfile>(openXr, true);
            EnableFeature<FoveatedRenderingFeature>(openXr, true);
        }

        static void ConfigureMetaQuestFeature(MetaQuestFeature feature)
        {
            if (feature == null)
                return;

            var featureSettings = new SerializedObject(feature);
            var symmetricProjection = featureSettings.FindProperty("symmetricProjection");
            if (symmetricProjection != null)
                symmetricProjection.boolValue = false;

            // URP: Meta recommends SRP foveation so more textures get the density map.
            var foveatedApi = featureSettings.FindProperty("foveatedRenderingApi");
            if (foveatedApi != null)
                foveatedApi.enumValueIndex = (int)OpenXRSettings.BackendFovationApi.SRPFoveation;

            var optimizeDiscards = featureSettings.FindProperty("optimizeBufferDiscards");
            if (optimizeDiscards != null)
                optimizeDiscards.boolValue = true;

            var targetDevices = featureSettings.FindProperty("targetDevices");
            if (targetDevices != null)
            {
                for (var i = 0; i < targetDevices.arraySize; i++)
                {
                    var device = targetDevices.GetArrayElementAtIndex(i);
                    var manifestName = device.FindPropertyRelative("manifestName").stringValue;
                    if (manifestName is "quest" or "cambria")
                        device.FindPropertyRelative("enabled").boolValue = false;
                }
            }

            featureSettings.ApplyModifiedPropertiesWithoutUndo();
        }

        static void EnableFeature<T>(OpenXRSettings settings, bool enabled) where T : OpenXRFeature
        {
            var feature = settings.GetFeature<T>();
            if (feature != null)
                feature.enabled = enabled;
        }
    }
}
#endif
