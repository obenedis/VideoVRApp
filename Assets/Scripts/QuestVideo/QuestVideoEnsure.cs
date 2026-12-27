using UnityEngine;

namespace QuestVideo
{
    /// <summary>
    /// Guarantees the video app exists even if the scene reference is broken on device.
    /// </summary>
    public static class QuestVideoEnsure
    {
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void EnsureAppExists()
        {
            if (UnityEngine.Object.FindObjectOfType<QuestVideoCinemaApp>() != null)
                return;

            Debug.LogWarning("[QuestVideo] Scene app missing — creating runtime instance.");
            var go = new GameObject("Quest Video App (Runtime)");
            go.AddComponent<QuestVideoCinemaApp>();
        }
    }
}
