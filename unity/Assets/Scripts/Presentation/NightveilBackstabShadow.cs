using System.Collections;
using UnityEngine;

namespace Kingdom.Presentation
{
    /// <summary>Backstab's shadow strike on the enemy hero and violet sweep over buffed minions.</summary>
    internal static class NightveilBackstabShadow
    {
        public const string SpriteKey = "effect_hero_power_nightveil";
        public const float PortraitWipeSeconds = 0.55f * SpellSchoolEffects.Tempo;
        public const float RiseSeconds = 0.55f * SpellSchoolEffects.Tempo;
        // The shadow sits behind the hero's frame (8) and portrait (9).
        private const int SortOrder = 7;
        private const float PortraitScale = 0.62f * SpellSchoolEffects.Size;
        private const float Opacity = 0.72f;
        private const float FadeSeconds = 1.0f;
        public const float SweepStaggerSeconds = 0.08f;
        public const float SweepLeadSeconds = 0.34f;
        private const float SweepSeconds = 0.58f;

        public static IEnumerator Play(Transform parent, Sprite sprite, Transform enemyHero,
                                       float strikeInSeconds)
        {
            float wait = strikeInSeconds - RiseSeconds;
            if (wait > 0f) yield return new WaitForSeconds(wait);
            if (parent == null || enemyHero == null || sprite == null) yield break;

            Transform portrait = enemyHero.Find("Portrait");
            Renderer portraitRenderer = portrait != null ? portrait.GetComponent<Renderer>() : null;
            Bounds bounds = portraitRenderer != null
                ? portraitRenderer.bounds
                : new Bounds(enemyHero.position, new Vector3(1.5f, 2f, 0.1f));

            Camera camera = Camera.main;
            Vector3 right = camera != null ? camera.transform.right : Vector3.right;
            float height = bounds.size.y * PortraitScale;
            float scale = height / sprite.bounds.size.y;
            float width = sprite.bounds.size.x * scale;
            Vector3 floor = bounds.center;
            floor.y = bounds.min.y + 0.04f;
            floor += right * (bounds.extents.x + width * 0.30f);
            // Behind even the tilted portrait's far edge, in front of the board backdrop.
            floor.z = bounds.max.z + 0.025f;
            Vector3 landed = floor + Vector3.up * (height * 0.5f);
            Vector3 below = landed - Vector3.up * (height * 0.58f);
            Vector3 emerged = landed + Vector3.up * (height * 0.08f);

            var go = new GameObject("NightveilBackstabShadow");
            go.transform.SetParent(parent, true);
            go.transform.position = below;
            go.transform.localScale = Vector3.one * scale;

            var renderer = go.AddComponent<SpriteRenderer>();
            SpriteMaterials.Set(renderer, sprite);
            renderer.sortingOrder = SortOrder;
            Color shadowColor = new Color(0.10f, 0.085f, 0.12f, 0f);
            renderer.color = shadowColor;

            try
            {
                float elapsed = 0f;
                while (elapsed < RiseSeconds)
                {
                    if (parent == null || go == null) yield break;
                    elapsed += Time.deltaTime;
                    float t = Mathf.Clamp01(elapsed / RiseSeconds);
                    go.transform.position = Vector3.Lerp(below, emerged, Mathf.SmoothStep(0f, 1f, t));
                    shadowColor.a = Opacity * Mathf.SmoothStep(0f, 1f, Mathf.Clamp01(t / 0.4f));
                    renderer.color = shadowColor;
                    yield return null;
                }

                // Damage lands at full visibility. The figure then continues to drift upward
                // throughout a full second of fading, rather than vanishing on the strike.
                float fade = 0f;
                while (fade < FadeSeconds)
                {
                    if (parent == null || go == null) yield break;
                    fade += Time.deltaTime;
                    float t = Mathf.Clamp01(fade / FadeSeconds);
                    go.transform.position = emerged + Vector3.up * (height * 0.18f * t);
                    shadowColor.a = Opacity * (1f - Mathf.SmoothStep(0f, 1f, t));
                    renderer.color = shadowColor;
                    yield return null;
                }
            }
            finally
            {
                if (go != null) Object.Destroy(go);
            }
        }

        /// <summary>Lift the existing Shroud smoke across the illustration and let it trail off
        /// as the power lands. This is a separate cue, not a restart of the ongoing Shroud aura.</summary>
        public static IEnumerator SweepMinion(Sprite smoke, Transform minion, float delay)
        {
            if (delay > 0f) yield return new WaitForSeconds(delay);
            if (minion == null || smoke == null) yield break;
            // BoardController wraps all moving card art in Visual; the root is the hitbox.
            Transform art = minion.Find("Visual/Art");
            if (art == null) yield break;

            var root = new GameObject("BackstabShroudSweep");
            root.transform.SetParent(art.parent, false);
            float width = art.localScale.x;
            float height = art.localScale.y;
            Vector3 center = art.localPosition;
            // In front of the painted frame and the ordinary Shroud smoke, behind the stat labels.
            center.z = -0.0085f;

            try
            {
                SpriteRenderer wake = MakeSweepLayer(root.transform, smoke, "Wake", width * 0.93f, height * 0.52f);
                SpriteRenderer crest = MakeSweepLayer(root.transform, smoke, "Crest", width * 1.08f, height * 0.62f);
                float elapsed = 0f;
                while (elapsed < SweepSeconds)
                {
                    if (root == null) yield break;
                    float t = elapsed / SweepSeconds;
                    PlaceSweepLayer(wake, center, width, height, t, 0.15f, new Color(0.54f, 0.36f, 0.78f, 0.56f));
                    PlaceSweepLayer(crest, center, width, height, t, 0f, Color.white);
                    yield return null;
                    elapsed += Time.deltaTime;
                }
            }
            finally
            {
                if (root != null) Object.Destroy(root);
            }
        }

        private static SpriteRenderer MakeSweepLayer(Transform parent, Sprite sprite, string name,
                                                    float width, float height)
        {
            var layer = new GameObject(name);
            layer.transform.SetParent(parent, false);
            layer.transform.localRotation = Quaternion.Euler(0f, 0f, 12f);
            var renderer = layer.AddComponent<SpriteRenderer>();
            SpriteMaterials.Set(renderer, sprite);
            renderer.drawMode = SpriteDrawMode.Sliced;
            renderer.size = new Vector2(width, height);
            renderer.sortingOrder = FrameRarityCatalog.FrameOrder + 1;
            return renderer;
        }

        private static void PlaceSweepLayer(SpriteRenderer renderer, Vector3 center, float width,
                                            float height, float t, float lag, Color tint)
        {
            float progress = Mathf.Clamp01((t - lag) / (1f - lag));
            renderer.transform.localPosition = center + new Vector3(
                Mathf.Lerp(-0.18f, 0.16f, progress) * width,
                Mathf.Lerp(-0.54f, 0.64f, progress) * height, 0f);
            tint.a *= Mathf.SmoothStep(0f, 1f, progress / 0.22f)
                    * (1f - Mathf.SmoothStep(0f, 1f, (progress - 0.54f) / 0.46f));
            renderer.color = tint;
        }
    }
}
