using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UIElements;

namespace Kingdom.Presentation
{
    /// <summary>
    /// The first-run guide's dim (Sam, 2026-11-06): the whole screen darkened except the one
    /// element a new player is being led to, with a gold halo that spreads and brightens with the
    /// guided button's own pulse. Used by the main menu (vault, then Collection) and the
    /// Collection (Filters, then Decks).
    ///
    /// <para><b>Four shades, not a scrim with a hole.</b> UI Toolkit has no z-index and no cutout,
    /// so a scrim over the screen would cover the button too. The shades are placed around the
    /// target's rect, which leaves it uncovered, lit, and the only thing a tap can reach.</para>
    ///
    /// <para><b>Placed every frame while shown</b>, not on <c>GeometryChangedEvent</c>, because
    /// the menu's entrance and the guide pulse move the target by <c>translate</c> and
    /// <c>scale</c>, which change its world rect without a layout pass.</para>
    ///
    /// <para><b>Under the tidbit, over everything else</b>: the layer is inserted just before
    /// <c>tidbit-overlay</c>, so a lesson card still opens over the dim, and anything added to the
    /// root at runtime after it (the settings gear, a modal) stays above and live.</para>
    /// </summary>
    public sealed class GuideSpotlight
    {
        private const float GlowRadius = 12f;
        private const float GlowReachDim = 24f;
        private const float GlowReachBright = 72f;
        private const int CornerSteps = 8;
        private const int ContourVertices = 4 * (CornerSteps + 1);
        private const int GlowContours = 6;
        private const float InstructionGap = 16f;
        private const float InstructionInset = 64f;
        private const float InstructionMaxWidth = 560f;
        private const float ShadeAlpha = 0.6f;
        private const float FadeSeconds = 0.35f;
        /// <summary>The same breath as the guided buttons (GuidePulseHalfMs on both screens).</summary>
        private const float BreathSeconds = 1.1f;
        private static readonly Color RimGold = new Color(1f, 0.88f, 0.55f);
        private static readonly Color GlowGold = new Color(1f, 0.63f, 0.16f);

        private readonly VisualElement _layer;
        private readonly VisualElement[] _shades = new VisualElement[4];
        private readonly VisualElement _glow;
        private readonly Label _instruction;
        private VisualElement _target;
        private IVisualElementScheduledItem _follow;
        private IVisualElementScheduledItem _reveal;
        private NarratorVoice _voice;
        private Rect _placed;
        private Vector2 _placedSize;
        private float _pulseFrom;
        private float _pulseTo;
        private float _pulseStarted;

        public GuideSpotlight(VisualElement screenRoot)
        {
            _layer = new VisualElement { name = "guide-spotlight", pickingMode = PickingMode.Ignore };
            _layer.style.position = Position.Absolute;
            _layer.style.left = 0;
            _layer.style.top = 0;
            _layer.style.right = 0;
            _layer.style.bottom = 0;
            _layer.style.display = DisplayStyle.None;
            _layer.style.opacity = 0f;
            _layer.style.transitionProperty = new List<StylePropertyName> { new StylePropertyName("opacity") };
            _layer.style.transitionDuration = new List<TimeValue> { new TimeValue(FadeSeconds, TimeUnit.Second) };
            _layer.style.transitionTimingFunction = new List<EasingFunction> { new EasingFunction(EasingMode.EaseOut) };

            for (int i = 0; i < _shades.Length; i++)
            {
                // Pickable on purpose: a tap on the dim lands on a shade and goes nowhere.
                var shade = new VisualElement { name = "guide-spotlight-shade" };
                shade.style.position = Position.Absolute;
                shade.style.backgroundColor = new Color(6f / 255f, 8f / 255f, 12f / 255f, ShadeAlpha);
                _shades[i] = shade;
                _layer.Add(shade);
            }

            _glow = new VisualElement { name = "guide-spotlight-glow", pickingMode = PickingMode.Ignore };
            _glow.style.position = Position.Absolute;
            _glow.style.left = 0;
            _glow.style.top = 0;
            _glow.style.right = 0;
            _glow.style.bottom = 0;
            _glow.generateVisualContent += DrawGlow;
            _layer.Add(_glow);

            _instruction = new Label { name = "guide-spotlight-instruction", pickingMode = PickingMode.Ignore };
            _instruction.AddToClassList("guide-spotlight-instruction");
            _layer.Add(_instruction);

            VisualElement tidbit = screenRoot?.Q<VisualElement>("tidbit-overlay");
            VisualElement host = tidbit?.parent ?? screenRoot;
            if (host == null) return;
            if (tidbit != null) host.Insert(host.IndexOf(tidbit), _layer);
            else host.Add(_layer);
        }

        /// <summary>The element left lit, or null while the dim is down.</summary>
        public VisualElement Target => _target;

        /// <summary>True when <paramref name="element"/> is the lit target or inside it.</summary>
        public bool Covers(VisualElement element)
            => _target != null && element != null && (element == _target || _target.Contains(element));

        /// <summary>Dim everything but <paramref name="target"/>. Null takes the dim down.</summary>
        public void Show(VisualElement target, string instructionKey = null)
        {
            Hide();
            if (target == null || _layer.parent == null) return;
            _target = target;
            _placed = default;
            _placedSize = default;
            _instruction.text = instructionKey == null ? "" : Loc.Get(instructionKey);
            _instruction.style.display = instructionKey == null ? DisplayStyle.None : DisplayStyle.Flex;
            _layer.style.display = DisplayStyle.Flex;
            Place();
            if (_target == null) return;
            _follow = _layer.schedule.Execute(Place).Every(16);
            // A frame later, so the fade runs from the displayed state rather than from none.
            _reveal = _layer.schedule.Execute(() =>
            {
                _reveal = null;
                if (_target == null) return;
                _layer.style.opacity = 1f;
                if (instructionKey == null || !Application.isPlaying) return;
                // The caption key is also the suffix of its clip's Voice address.
                _voice = NarratorVoice.Create();
                _voice.Play("vo/vo_herald_" + instructionKey, closeWhenDone: true);
            });
        }

        public void Hide()
        {
            _follow?.Pause();
            _follow = null;
            _reveal?.Pause();
            _reveal = null;
            if (_voice != null) _voice.Close();
            _voice = null;
            _target = null;
            _layer.style.opacity = 0f;
            _layer.style.display = DisplayStyle.None;
            _pulseFrom = _pulseTo = 0f;
        }

        /// <summary>The host flips the halo in time with its button's pulse.</summary>
        public void SetBright(bool bright)
        {
            float now = Time.realtimeSinceStartup;
            _pulseFrom = PulseAt(now);
            _pulseTo = bright ? 1f : 0f;
            _pulseStarted = now;
        }

        private void Place()
        {
            if (_target == null) return;
            if (_target.panel == null) { Hide(); return; }
            Rect hole = _layer.WorldToLocal(_target.worldBound);
            float w = _layer.layout.width, h = _layer.layout.height;
            if (float.IsNaN(hole.x) || float.IsNaN(hole.y) || float.IsNaN(hole.width)
                || float.IsNaN(hole.height) || float.IsNaN(w) || float.IsNaN(h)) return;
            _glow.MarkDirtyRepaint();
            var size = new Vector2(w, h);
            if (hole == _placed && size == _placedSize) return;
            _placed = hole;
            _placedSize = size;

            float x0 = Mathf.Clamp(hole.xMin, 0f, w), x1 = Mathf.Clamp(hole.xMax, 0f, w);
            float y0 = Mathf.Clamp(hole.yMin, 0f, h), y1 = Mathf.Clamp(hole.yMax, 0f, h);
            Put(_shades[0], 0f, 0f, w, y0);              // above
            Put(_shades[1], 0f, y1, w, h - y1);          // below
            Put(_shades[2], 0f, y0, x0, y1 - y0);        // left
            Put(_shades[3], x1, y0, w - x1, y1 - y0);    // right
            float inset = Mathf.Min(InstructionInset, w * 0.1f);
            float width = Mathf.Min(InstructionMaxWidth, w - 2f * inset);
            _instruction.style.left = Mathf.Clamp(hole.center.x - width / 2f, inset, w - inset - width);
            _instruction.style.width = width;
            bool below = hole.center.y < h / 2f;
            _instruction.style.top = below ? new StyleLength(y1 + InstructionGap) : new StyleLength(StyleKeyword.Auto);
            _instruction.style.bottom = below ? new StyleLength(StyleKeyword.Auto) : new StyleLength(h - y0 + InstructionGap);
        }

        private static void Put(VisualElement element, float x, float y, float width, float height)
        {
            element.style.left = x;
            element.style.top = y;
            element.style.width = Mathf.Max(0f, width);
            element.style.height = Mathf.Max(0f, height);
        }

        private float PulseAt(float now)
            => Mathf.SmoothStep(_pulseFrom, _pulseTo, (now - _pulseStarted) / BreathSeconds);

        private void DrawGlow(MeshGenerationContext context)
        {
            Rect hole = _placed;
            if (hole.width <= 0f || hole.height <= 0f) return;

            float pulse = PulseAt(Time.realtimeSinceStartup);
            float reach = Mathf.Lerp(GlowReachDim, GlowReachBright, pulse);
            float radius = Mathf.Min(GlowRadius, Mathf.Min(hole.width, hole.height) * 0.25f);
            MeshWriteData mesh = context.Allocate(GlowContours * ContourVertices, (GlowContours - 1) * ContourVertices * 6);

            // A bright rim beside the button, with warm light that falls to zero over the dim.
            WriteContour(mesh, hole, radius, 0f, RimGold, Mathf.Lerp(0.16f, 0.35f, pulse));
            WriteContour(mesh, hole, radius, 4f, RimGold, Mathf.Lerp(0.76f, 1f, pulse));
            WriteContour(mesh, hole, radius, 8f, GlowGold, Mathf.Lerp(0.40f, 0.76f, pulse));
            WriteContour(mesh, hole, radius, reach * 0.45f, GlowGold, Mathf.Lerp(0.20f, 0.42f, pulse));
            WriteContour(mesh, hole, radius, reach * 0.72f, GlowGold, Mathf.Lerp(0.05f, 0.14f, pulse));
            WriteContour(mesh, hole, radius, reach, GlowGold, 0f);

            for (int contour = 0; contour < GlowContours - 1; contour++)
            {
                int inner = contour * ContourVertices;
                int outer = inner + ContourVertices;
                for (int point = 0; point < ContourVertices; point++)
                {
                    int next = (point + 1) % ContourVertices;
                    mesh.SetNextIndex((ushort)(inner + point));
                    mesh.SetNextIndex((ushort)(outer + point));
                    mesh.SetNextIndex((ushort)(outer + next));
                    mesh.SetNextIndex((ushort)(inner + point));
                    mesh.SetNextIndex((ushort)(outer + next));
                    mesh.SetNextIndex((ushort)(inner + next));
                }
            }
        }

        private static void WriteContour(MeshWriteData mesh, Rect hole, float radius, float outset, Color tint, float alpha)
        {
            tint.a = alpha;
            for (int corner = 0; corner < 4; corner++)
            {
                float x = corner < 2 ? hole.xMax - radius : hole.xMin + radius;
                float y = corner == 1 || corner == 2 ? hole.yMax - radius : hole.yMin + radius;
                for (int step = 0; step <= CornerSteps; step++)
                {
                    float angle = (corner - 1 + (float)step / CornerSteps) * Mathf.PI * 0.5f;
                    mesh.SetNextVertex(new Vertex
                    {
                        position = new Vector3(x + Mathf.Cos(angle) * (radius + outset),
                            y + Mathf.Sin(angle) * (radius + outset), Vertex.nearZ),
                        tint = tint,
                    });
                }
            }
        }
    }
}
