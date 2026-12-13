using System.Collections;
using UnityEngine;

namespace Kingdom.Presentation
{
    /// <summary>Gravekeep's Weaken: a narrow green siphon from the power socket, ending in a
    /// contracting emerald flash over the minion as its stats change.</summary>
    internal static class GravekeepSappingStrike
    {
        private const int Segments = 7;
        private const int SortOrder = 82;
        private static readonly Color Green = new Color(0.28f, 1f, 0.40f, 1f);
        private static readonly Color Rim = new Color(0.76f, 1f, 0.67f);
        private static Material _lineMaterial;

        public static IEnumerator Play(Transform parent, Vector3 from, Vector3 to,
                                       float strikeInSeconds, float leadSeconds)
        {
            float wait = strikeInSeconds - leadSeconds;
            if (wait > 0f) yield return new WaitForSeconds(wait);
            if (parent == null) yield break;

            Camera camera = Camera.main;
            if (camera != null)
            {
                Vector3 eye = camera.transform.position;
                from = Vector3.Lerp(from, eye, 0.07f);
                to = Vector3.Lerp(to, eye, 0.07f);
            }

            var root = new GameObject("GravekeepSappingStrike").transform;
            root.SetParent(parent, true);
            var bolt = MakeLine(root, "SappingBolt", 0.24f, Green);
            var core = MakeLine(root, "SappingCore", 0.10f, Rim);
            core.sortingOrder = SortOrder + 1;
            Vector3[] points = BuildBolt(from, to);
            SpriteRenderer flash = HeroPowerHalo.Make(root, SortOrder);

            float elapsed = 0f;
            while (elapsed < leadSeconds)
            {
                if (parent == null) break;
                elapsed += Time.deltaTime;
                float t = Mathf.Clamp01(elapsed / Mathf.Max(0.01f, leadSeconds));
                for (int i = 0; i <= Segments; i++)
                {
                    Vector3 point = Vector3.Lerp(from, points[i], t);
                    bolt.SetPosition(i, point);
                    core.SetPosition(i, point);
                }
                yield return null;
            }

            bolt.enabled = false;
            core.enabled = false;
            const float flashSeconds = 0.32f * SpellSchoolEffects.Tempo;
            for (float time = 0f; time < flashSeconds; time += Time.deltaTime)
            {
                if (parent == null) break;
                float progress = time / flashSeconds;
                HeroPowerHalo.Pose(flash, to, BoardController.CardH * Mathf.Lerp(2.05f, 0.55f, progress),
                    Rim, 1f - progress * progress);
                yield return null;
            }
            if (root != null) Object.Destroy(root.gameObject);
        }

        private static Vector3[] BuildBolt(Vector3 from, Vector3 to)
        {
            Vector3 direction = to - from;
            Vector3 side = Vector3.Cross(direction.normalized, Vector3.forward).normalized;
            if (side.sqrMagnitude < 0.01f) side = Vector3.up;
            var points = new Vector3[Segments + 1];
            for (int i = 0; i <= Segments; i++)
            {
                float t = (float)i / Segments;
                float zig = i == 0 || i == Segments ? 0f : (i % 2 == 0 ? 1f : -1f) * 0.17f;
                points[i] = Vector3.Lerp(from, to, t) + side * zig;
            }
            return points;
        }

        private static LineRenderer MakeLine(Transform parent, string name, float width, Color color)
        {
            var go = new GameObject(name);
            go.transform.SetParent(parent, true);
            var line = go.AddComponent<LineRenderer>();
            line.useWorldSpace = true;
            line.positionCount = Segments + 1;
            line.startWidth = width;
            line.endWidth = width * 0.45f;
            line.numCapVertices = 3;
            line.sortingOrder = SortOrder;
            if (_lineMaterial == null)
                _lineMaterial = new Material(Shader.Find("Sprites/Default"));
            line.sharedMaterial = _lineMaterial;
            line.startColor = color;
            line.endColor = color;
            return line;
        }
    }
}
