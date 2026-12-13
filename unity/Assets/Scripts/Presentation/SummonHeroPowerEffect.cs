using System.Collections;
using UnityEngine;

namespace Kingdom.Presentation
{
    /// <summary>Plays a 4x4 authored sheet at the already-resolved summon slot. The playback entry
    /// releases while the effect is still visible, so the new minion appears through its settling tail.</summary>
    internal static class SummonHeroPowerEffect
    {
        private const int Columns = 4;
        private const int Rows = 4;
        private const int SortOrder = 82;
        public const float LeadSeconds = 1.14f * SpellSchoolEffects.Tempo;
        private const float TailSeconds = 0.30f * SpellSchoolEffects.Tempo;

        public static IEnumerator Play(Transform parent, Sprite sheet, Transform slot,
                                       float releaseInSeconds, Color light)
        {
            float wait = Mathf.Max(0f, releaseInSeconds - LeadSeconds);
            float lead = Mathf.Clamp(releaseInSeconds, 0f, LeadSeconds);
            float duration = lead + TailSeconds;
            if (wait > 0f) yield return new WaitForSeconds(wait);
            if (parent == null || sheet == null || slot == null) yield break;

            Texture2D texture = sheet.texture;
            Rect full = sheet.textureRect;
            var frames = new Sprite[Columns * Rows];
            for (int frame = 0; frame < frames.Length; frame++)
            {
                int col = frame % Columns;
                int row = Rows - 1 - frame / Columns;
                // Boundaries, rather than rounded cell sizes, also work for sheets such as
                // 1254x1254: no final row/column extends outside the texture.
                var rect = Rect.MinMaxRect(
                    full.x + Mathf.Floor(col * full.width / Columns),
                    full.y + Mathf.Floor(row * full.height / Rows),
                    full.x + Mathf.Floor((col + 1) * full.width / Columns),
                    full.y + Mathf.Floor((row + 1) * full.height / Rows));
                frames[frame] = Sprite.Create(texture, rect, new Vector2(0.5f, 0.5f), 100f);
            }
            var go = new GameObject("HeroPowerSummonEffect");
            go.transform.SetParent(parent, true);
            go.transform.position = slot.position + Vector3.back * 0.06f;
            var renderer = go.AddComponent<SpriteRenderer>();
            renderer.sortingOrder = SortOrder;
            SpriteRenderer halo = HeroPowerHalo.Make(go.transform, SortOrder - 1);
            float frameSeconds = duration / (Columns * Rows);
            float elapsed = 0f;
            while (elapsed < duration)
            {
                if (parent == null || go == null || slot == null) break;
                elapsed += Time.deltaTime;
                int frame = Mathf.Min(Columns * Rows - 1, Mathf.FloorToInt(elapsed / frameSeconds));
                SpriteMaterials.Set(renderer, frames[frame]);
                float scale = 3.55f * SpellSchoolEffects.Size / Mathf.Max(renderer.sprite.bounds.size.x, renderer.sprite.bounds.size.y);
                renderer.transform.localScale = Vector3.one * scale;
                Vector3 at = slot.position + Vector3.back * 0.06f;
                go.transform.position = at;
                float fade = Mathf.InverseLerp(lead, duration, elapsed);
                renderer.color = new Color(1f, 1f, 1f, 1f - fade * fade);
                float rise = lead > 0f ? Mathf.Clamp01(elapsed / lead) : 1f;
                HeroPowerHalo.Pose(halo, at, (3.1f + 1.5f * rise) / scale, light,
                    Mathf.SmoothStep(0.2f, 0.95f, rise) * (1f - fade));
                yield return null;
            }
            foreach (Sprite sprite in frames) Object.Destroy(sprite);
            if (go != null) Object.Destroy(go);
        }
    }
}
