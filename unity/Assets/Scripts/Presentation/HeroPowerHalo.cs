using System.Collections;
using UnityEngine;

namespace Kingdom.Presentation
{
    /// <summary>A soft ring with a pale rim, leaving the card or deck visible through its center.</summary>
    internal static class HeroPowerHalo
    {
        private static Sprite _sprite;

        public static SpriteRenderer Make(Transform parent, int sortingOrder)
        {
            if (_sprite == null)
            {
                const int size = 64;
                var texture = new Texture2D(size, size, TextureFormat.RGBA32, false)
                {
                    name = "HeroPowerHalo",
                    filterMode = FilterMode.Bilinear,
                    wrapMode = TextureWrapMode.Clamp,
                };
                var pixels = new Color[size * size];
                for (int y = 0; y < size; y++)
                for (int x = 0; x < size; x++)
                {
                    float dx = (x + 0.5f) / size * 2f - 1f;
                    float dy = (y + 0.5f) / size * 2f - 1f;
                    float distanceFromRim = Mathf.Abs(Mathf.Sqrt(dx * dx + dy * dy) - 0.60f);
                    float alpha = Mathf.SmoothStep(1f, 0f, distanceFromRim / 0.38f);
                    pixels[y * size + x] = new Color(1f, 1f, 1f, alpha);
                }
                texture.SetPixels(pixels);
                texture.Apply(false, true);
                _sprite = Sprite.Create(texture, new Rect(0, 0, size, size), Vector2.one * 0.5f, size);
            }

            var go = new GameObject("HeroPowerHalo");
            go.transform.SetParent(parent, true);
            var renderer = go.AddComponent<SpriteRenderer>();
            SpriteMaterials.Set(renderer, _sprite);
            renderer.sortingOrder = sortingOrder;
            renderer.color = Color.clear;
            return renderer;
        }

        public static void Pose(SpriteRenderer renderer, Vector3 at, float size, Color color, float alpha)
        {
            renderer.transform.position = at;
            renderer.transform.localScale = Vector3.one * size;
            color.a = alpha;
            renderer.color = color;
        }

        public static IEnumerator Bloom(Transform parent, Transform target, Vector3 fallback,
                                        Camera camera, float strikeInSeconds, Color color)
        {
            if (strikeInSeconds > 0f) yield return new WaitForSeconds(strikeInSeconds);
            if (parent == null || camera == null) yield break;

            const float duration = 0.5f * SpellSchoolEffects.Tempo;
            SpriteRenderer halo = Make(parent, 81);
            Object.Destroy(halo.gameObject, duration + 0.1f);
            Vector3 last = fallback;
            for (float elapsed = 0f; elapsed < duration && halo != null; elapsed += Time.deltaTime)
            {
                if (camera == null) break;
                if (target != null) last = target.position;
                float progress = elapsed / duration;
                Pose(halo, Vector3.Lerp(last, camera.transform.position, 0.06f),
                    BoardController.CardH * Mathf.Lerp(1.4f, 2.15f, Mathf.Sqrt(progress)),
                    color, 0.92f * (1f - progress * progress));
                yield return null;
            }
            if (halo != null) Object.Destroy(halo.gameObject);
        }
    }
}
