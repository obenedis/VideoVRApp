using UnityEngine;
using UnityEngine.Rendering;

namespace QuestVideo
{
    /// <summary>
    /// Head-locked UI drawn with plain quads and TextMesh.
    /// uGUI does not render reliably on Quest, so everything here is world geometry.
    /// Draw order comes from the render queue only: background, then button face,
    /// then the caption, which keeps its shared dynamic-font material at queue 3000.
    /// </summary>
    static class QuestVideoRenderUtil
    {
        public const int QueueBackground = 2900;
        public const int QueueButton = 2950;

        /// <summary>Above the caption font material (queue 3000) so the ray stays visible.</summary>
        public const int QueuePointer = 3300;

        static Shader _shader;

        /// <summary>
        /// The shader lives in Resources: Shader.Find returns null for shaders that
        /// no scene material references, which silently makes every quad invisible.
        /// </summary>
        static Shader ResolveShader()
        {
            if (_shader != null)
                return _shader;

            _shader = Resources.Load<Shader>("QuestVideoUiUnlit");
            if (_shader != null)
                return _shader;

            // "GUI/Text Shader" is last because TextMesh already proves it survives
            // stripping on device; tinted with a white texture it draws flat colour.
            _shader = Shader.Find("QuestVideo/UIUnlit")
                      ?? Shader.Find("Unlit/Color")
                      ?? Shader.Find("Universal Render Pipeline/Unlit")
                      ?? Shader.Find("Sprites/Default")
                      ?? Shader.Find("GUI/Text Shader");

            if (_shader == null)
                Debug.LogError("[QuestVideo] No usable UI shader found.");

            return _shader;
        }

        /// <summary>
        /// Opaque, writes depth. The 200 m head dome must use this: the transparent
        /// UI shader has ZWrite Off, so TimeWarp treats the whole view as a photo
        /// and smears video and menu together.
        /// </summary>
        public static Material OpaqueUnlitMaterial(Color color, int renderQueue)
        {
            var shader = Resources.Load<Shader>("QuestVideoUnlit")
                         ?? Shader.Find("QuestVideo/UnlitVideo")
                         ?? Shader.Find("Unlit/Color")
                         ?? ResolveShader();
            var material = new Material(shader);
            if (material.HasProperty("_MainTex"))
                material.SetTexture("_MainTex", Texture2D.blackTexture);
            material.mainTexture = Texture2D.blackTexture;
            SetMaterialColor(material, color);
            if (material.HasProperty("_Cull"))
                material.SetFloat("_Cull", (float)CullMode.Off);
            material.renderQueue = renderQueue;
            return material;
        }

        public static Material UiMaterial(Color color, int renderQueue)
        {
            var material = new Material(ResolveShader());
            SetMaterialColor(material, color);

            if (material.HasProperty("_MainTex"))
                material.SetTexture("_MainTex", Texture2D.whiteTexture);
            if (material.HasProperty("_Cull"))
                material.SetFloat("_Cull", (float)CullMode.Off);

            material.renderQueue = renderQueue;
            return material;
        }

        public static void SetMaterialColor(Material material, Color color)
        {
            if (material == null)
                return;

            if (material.HasProperty("_BaseColor"))
                material.SetColor("_BaseColor", color);
            if (material.HasProperty("_Color"))
                material.SetColor("_Color", color);
            material.color = color;
        }

        public static GameObject CreateQuad(
            Transform parent,
            string name,
            Vector3 localPosition,
            Vector2 size,
            Color color,
            int renderQueue)
        {
            var quad = GameObject.CreatePrimitive(PrimitiveType.Quad);
            quad.name = name;
            quad.transform.SetParent(parent, false);
            quad.transform.localPosition = localPosition;
            quad.transform.localScale = new Vector3(size.x, size.y, 1f);
            quad.transform.localRotation = Quaternion.identity;

            var renderer = quad.GetComponent<MeshRenderer>();
            var material = UiMaterial(color, renderQueue);
            renderer.sharedMaterial = material;
            renderer.shadowCastingMode = ShadowCastingMode.Off;
            renderer.receiveShadows = false;
            renderer.lightProbeUsage = LightProbeUsage.Off;

            return quad;
        }

        public static TextMesh CreateLegacyText(
            Transform parent,
            string name,
            string text,
            float characterSize,
            Color color,
            Vector3 localPosition)
        {
            var go = new GameObject(name);
            go.transform.SetParent(parent, false);
            go.transform.localPosition = localPosition;
            go.transform.localRotation = Quaternion.identity;
            go.transform.localScale = Vector3.one;

            var label = go.AddComponent<TextMesh>();
            label.font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
            label.text = text;
            label.characterSize = characterSize;
            label.anchor = TextAnchor.MiddleCenter;
            label.alignment = TextAlignment.Center;
            label.color = color;
            label.richText = false;

            // Keep the shared font material: a copy would freeze the glyph atlas
            // and blank the text the first time the dynamic font rebuilds.
            var renderer = go.GetComponent<MeshRenderer>();
            if (renderer != null)
            {
                renderer.shadowCastingMode = ShadowCastingMode.Off;
                renderer.receiveShadows = false;
                renderer.lightProbeUsage = LightProbeUsage.Off;
            }

            return label;
        }

        /// <summary>
        /// Plane intersection instead of Physics.Raycast: head-locked colliders move
        /// every frame and the physics scene lags a frame behind.
        /// </summary>
        public static bool RayHitsQuad(Transform quad, Ray ray, float maxDistance, out float distance)
        {
            distance = float.MaxValue;
            if (quad == null)
                return false;

            var plane = new Plane(-quad.forward, quad.position);
            if (!plane.Raycast(ray, out distance) || distance > maxDistance)
                return false;

            var local = quad.InverseTransformPoint(ray.GetPoint(distance));
            return Mathf.Abs(local.x) <= 0.5f && Mathf.Abs(local.y) <= 0.5f;
        }
    }
}
