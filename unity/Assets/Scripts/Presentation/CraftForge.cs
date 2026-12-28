using System;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.UIElements;

namespace Kingdom.Presentation
{
    /// <summary>
    /// The forge at the centre of the crafting modal. At rest a crystal floats in its arch. A
    /// confirmed Reduce draws the card into the arch and breaks it into shards that fly to the
    /// balance; a confirmed Render charges the forge and sends the new card out to the preview.
    ///
    /// <para>It plays results and never decides them: <see cref="PlayAsync"/> is only called once
    /// the server has applied the craft. Everything it draws ignores picking.</para>
    /// </summary>
    internal sealed class CraftForge
    {
        private const int SheetSide = 4;                 // craft-tendrils-4x4: row-major, top-left first
        private const int Frames = SheetSide * SheetSide;
        private const float RestSpeed = 9f;              // sheet frames per second
        private const float WaitingSpeed = 16f;
        private const float ChargedSpeed = 34f;
        private const float RestTendrils = 0.7f;

        private const float ReduceSeconds = 1.45f;
        private const float ReduceShatter = 0.65f;
        private const float RenderSeconds = 2f;
        private const float SmallestCard = 0.08f;
        private const int HoldMilliseconds = 600;        // the new count and balance get read before the modal closes

        private readonly VisualElement _pane;
        private readonly VisualElement _forge;
        private readonly VisualElement _charged;
        private readonly VisualElement _tendrils;
        private readonly VisualElement _tendrilsFar;
        private readonly VisualElement _crystal;
        private readonly VisualElement _cardFace;
        private readonly VisualElement _wallet;
        private readonly Stage _stage;
        private readonly IVisualElementScheduledItem _tick;

        private float _phase;
        private float _speed = RestSpeed;
        private float _lastTick;

        public CraftForge(VisualElement root, VisualElement cardFace)
        {
            _cardFace = cardFace;
            _pane = root.Q<VisualElement>("craft-forge-pane");
            _forge = root.Q<VisualElement>("craft-forge");
            _charged = root.Q<VisualElement>("craft-forge-charged");
            _tendrils = root.Q<VisualElement>("craft-forge-tendrils");
            _tendrilsFar = root.Q<VisualElement>("craft-forge-tendrils-far");
            _crystal = root.Q<VisualElement>("craft-forge-crystal");
            _wallet = root.Q<VisualElement>("craft-wallet-icon");
            VisualElement stageHost = root.Q<VisualElement>("craft-stage");
            IsBound = _pane != null && _forge != null && _charged != null && _tendrils != null &&
                      _tendrilsFar != null && _crystal != null && _wallet != null && stageHost != null &&
                      cardFace != null;
            if (!IsBound) return;

            _stage = new Stage();
            stageHost.Add(_stage);
            _pane.RegisterCallback<GeometryChangedEvent>(_ => FitToPane());
            _tick = _forge.schedule.Execute(Tick).Every(16);
            _tick.Pause();
            Rest();
        }

        public bool IsBound { get; }

        public void SetRunning(bool running)
        {
            if (!IsBound) return;
            if (running)
            {
                _lastTick = Time.unscaledTime;
                _tick.Resume();
            }
            else _tick.Pause();
        }

        /// <summary>The server has the request. The ribbons quicken, and promise nothing.</summary>
        public void SetWaiting(bool waiting) => _speed = waiting ? WaitingSpeed : RestSpeed;

        public async Task PlayAsync(Texture2D card, bool render, bool copiesRemain, Action settled, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (!IsBound || card == null || _cardFace.panel == null || _cardFace.contentRect.width <= 0f) return;

            StyleFloat faceOpacity = _cardFace.style.opacity;
            float duration = render ? RenderSeconds : ReduceSeconds;
            _stage.Card = card;
            _stage.Shard = TextureOf(_crystal);
            try
            {
                float started = Time.realtimeSinceStartup;
                while (_cardFace.panel != null)
                {
                    ct.ThrowIfCancellationRequested();
                    float t = Mathf.Min(Time.realtimeSinceStartup - started, duration);
                    // Read every frame: a rotation or safe-area change mid-flight moves both ends.
                    _stage.Home = _stage.WorldToLocal(_cardFace.worldBound);
                    _stage.Heart = _stage.WorldToLocal(_crystal.parent.LocalToWorld(_crystal.layout.center));
                    _stage.Wallet = _stage.WorldToLocal(_wallet.worldBound.center);
                    _stage.ForgeSize = _forge.layout.width;
                    if (render) PoseRender(t);
                    else PoseReduce(t, copiesRemain);
                    _stage.MarkDirtyRepaint();
                    if (t >= duration) break;
                    await Task.Delay(16, ct);
                }
                settled?.Invoke();
                _cardFace.style.opacity = !render && !copiesRemain ? 0.25f : 1f;
                _stage.Reset();
                Rest();
                await Task.Delay(HoldMilliseconds, ct);
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                // Presentation failure must not turn a confirmed spend into an ambiguous result.
                Debug.LogWarning($"[Craft] animation skipped: {ex.GetType().Name}");
            }
            finally
            {
                _cardFace.style.opacity = faceOpacity;
                _stage.Reset();
                Rest();
            }
        }

        private void PoseReduce(float t, bool copiesRemain)
        {
            float travel = Ease(Span(t, 0f, ReduceShatter));
            _cardFace.style.opacity = copiesRemain ? 1f : 0.25f;
            _stage.CardCenter = Vector2.Lerp(_stage.Home.center, _stage.Heart, travel);
            _stage.CardScale = Mathf.Lerp(1f, SmallestCard, travel);
            _stage.CardAlpha = 1f - Span(t, ReduceShatter, ReduceShatter + 0.06f);
            _stage.OutlineAlpha = 0f;
            float pulse = Mathf.Sin(Span(t, ReduceShatter - 0.08f, ReduceShatter + 0.3f) * Mathf.PI);
            _stage.Glow = pulse;
            _stage.Burst = Span(t, ReduceShatter, ReduceSeconds);
            _charged.style.opacity = pulse * 0.8f;
            _speed = Mathf.Lerp(RestSpeed, ChargedSpeed, pulse);
            // The floating crystal makes way for the card, then reforms once the shards have left.
            SetCrystal(1f - Span(t, 0.35f, 0.6f) + Span(t, 1.1f, ReduceSeconds));
        }

        private void PoseRender(float t)
        {
            float charge = Ease(Span(t, 0f, 0.85f));
            float release = Ease(Span(t, 1.3f, RenderSeconds));
            float power = charge * (1f - release);
            _charged.style.opacity = power;
            _tendrils.style.opacity = Mathf.Lerp(RestTendrils, 1f, power);
            _tendrilsFar.style.opacity = power * 0.85f;
            _speed = Mathf.Lerp(RestSpeed, ChargedSpeed, power);
            _cardFace.style.opacity = Mathf.Lerp(1f, 0.25f, charge);
            _stage.Glow = Mathf.Sin(Span(t, 0.8f, 1.35f) * Mathf.PI) * 1.25f;
            _stage.Burst = 0f;
            SetCrystal(1f - Span(t, 0.88f, 1f) + Span(t, 1.7f, RenderSeconds));

            float flight = Ease(Span(t, 1.2f, RenderSeconds));
            _stage.CardCenter = Vector2.Lerp(_stage.Heart, _stage.Home.center, flight);
            _stage.CardScale = Mathf.Lerp(0.16f, 1f, flight);
            _stage.OutlineAlpha = Span(t, 1f, 1.15f) * (1f - Span(t, 1.45f, 1.8f));
            _stage.CardAlpha = Span(t, 1.12f, 1.45f);
        }

        private void Rest()
        {
            _speed = RestSpeed;
            _charged.style.opacity = 0f;
            _tendrils.style.opacity = RestTendrils;
            _tendrilsFar.style.opacity = 0f;
            SetCrystal(1f);
        }

        private void SetCrystal(float opacity) => _crystal.style.opacity = Mathf.Clamp01(opacity);

        private void Tick()
        {
            float now = Time.unscaledTime;
            // A hitch resumes the ribbon where it was instead of skipping it ahead.
            _phase = Mathf.Repeat(_phase + Mathf.Min(now - _lastTick, 0.1f) * _speed, Frames);
            _lastTick = now;
            ShowFrame(_tendrils, (int)_phase % Frames);
            ShowFrame(_tendrilsFar, ((int)_phase + Frames / 2) % Frames);
            _crystal.style.translate = new Translate(0f, Length.Percent(Mathf.Sin(now * 1.7f) * 3.5f));
        }

        private static void ShowFrame(VisualElement element, int frame)
        {
            const float step = 100f / (SheetSide - 1);
            element.style.backgroundPositionX = new BackgroundPosition(
                BackgroundPositionKeyword.Left, Length.Percent(frame % SheetSide * step));
            element.style.backgroundPositionY = new BackgroundPosition(
                BackgroundPositionKeyword.Top, Length.Percent(frame / SheetSide * step));
        }

        private void FitToPane()
        {
            Rect pane = _pane.contentRect;
            float size = Mathf.Min(pane.width, pane.height);
            if (float.IsNaN(size) || size <= 0f || Mathf.Approximately(_forge.resolvedStyle.width, size)) return;
            _forge.style.width = size;
            _forge.style.height = size;
        }

        private static Texture2D TextureOf(VisualElement element)
        {
            Background background = element.resolvedStyle.backgroundImage;
            return background.texture != null ? background.texture
                : background.sprite != null ? background.sprite.texture : null;
        }

        private static float Span(float t, float from, float to) => Mathf.Clamp01((t - from) / (to - from));
        private static float Ease(float t) => t * t * (3f - 2f * t);

        /// <summary>The moving parts, drawn over the whole modal so shards can reach the balance.</summary>
        private sealed class Stage : VisualElement
        {
            private const int ShardCount = 28;
            private const int GlowSides = 40;
            private readonly Flight[] _flights = new Flight[ShardCount];

            public Texture2D Card, Shard;
            public Rect Home;
            public Vector2 Heart, Wallet, CardCenter;
            public float ForgeSize, CardScale, CardAlpha, OutlineAlpha, Glow, Burst;

            private struct Flight
            {
                public Vector2 Direction;
                public float Reach, Size, Angle, Spin, Delay;
                public bool ToWallet;
            }

            public Stage()
            {
                pickingMode = PickingMode.Ignore;
                style.position = Position.Absolute;
                style.left = style.top = style.right = style.bottom = 0f;
                var random = new System.Random(731);
                float Next(float min, float max) => min + (float)random.NextDouble() * (max - min);
                for (int i = 0; i < ShardCount; i++)
                {
                    float angle = (i + Next(-0.4f, 0.4f)) / ShardCount * Mathf.PI * 2f;
                    _flights[i] = new Flight
                    {
                        Direction = new Vector2(Mathf.Cos(angle), Mathf.Sin(angle)),
                        Reach = Next(0.16f, 0.42f),
                        Size = Next(0.05f, 0.12f),
                        Angle = Next(0f, Mathf.PI * 2f),
                        Spin = Next(-5f, 5f),
                        Delay = Next(0f, 0.18f),
                        ToWallet = i % 2 == 0,
                    };
                }
                generateVisualContent += Draw;
            }

            public void Reset()
            {
                CardAlpha = OutlineAlpha = Glow = Burst = 0f;
                MarkDirtyRepaint();
            }

            private void Draw(MeshGenerationContext context)
            {
                if (Glow > 0f) DrawGlow(context);
                if (Card != null && CardAlpha > 0f)
                    Quad(context, Card, CardCenter, Home.size * CardScale, 0f, CardAlpha);
                if (OutlineAlpha > 0f) DrawOutline(context);
                if (Shard != null && Burst > 0f && Burst < 1f) DrawBurst(context);
            }

            private void DrawBurst(MeshGenerationContext context)
            {
                foreach (Flight flight in _flights)
                {
                    float life = Mathf.Clamp01((Burst - flight.Delay) / (1f - flight.Delay));
                    if (life <= 0f) continue;
                    float outward = 1f - (1f - life) * (1f - life);
                    Vector2 at = Heart + flight.Direction * (flight.Reach * ForgeSize * outward);
                    float fade = 1f - Mathf.InverseLerp(0.55f, 1f, life);
                    float size = flight.Size * ForgeSize;
                    if (flight.ToWallet)
                    {
                        float home = Mathf.InverseLerp(0.3f, 1f, life);
                        at = Vector2.Lerp(at, Wallet, home * home);
                        size *= Mathf.Lerp(1f, 0.5f, home);
                        fade = 1f - Mathf.InverseLerp(0.88f, 1f, life);
                    }
                    Quad(context, Shard, at, Vector2.one * size, flight.Angle + flight.Spin * life, fade);
                }
            }

            private void DrawGlow(MeshGenerationContext context)
            {
                float radius = ForgeSize * 0.34f * Mathf.Lerp(0.6f, 1f, Mathf.Clamp01(Glow));
                float alpha = Mathf.Clamp01(Glow);
                // Near-white core, cyan shoulder, nothing at the rim.
                MeshWriteData mesh = context.Allocate(1 + GlowSides * 2, GlowSides * 9);
                Vertex At(Vector2 p, Color tint) => new Vertex { position = new Vector3(p.x, p.y, Vertex.nearZ), tint = tint };
                mesh.SetNextVertex(At(Heart, new Color(0.96f, 1f, 1f, alpha)));
                for (int ring = 0; ring < 2; ring++)
                for (int i = 0; i < GlowSides; i++)
                {
                    float angle = i * Mathf.PI * 2f / GlowSides;
                    Vector2 out_ = new Vector2(Mathf.Cos(angle), Mathf.Sin(angle)) * (radius * (ring == 0 ? 0.4f : 1f));
                    mesh.SetNextVertex(At(Heart + out_, new Color(0.45f, 0.92f, 1f, ring == 0 ? alpha * 0.55f : 0f)));
                }
                for (int i = 0; i < GlowSides; i++)
                {
                    int next = (i + 1) % GlowSides;
                    ushort a = (ushort)(1 + i), b = (ushort)(1 + next);
                    ushort c = (ushort)(1 + GlowSides + i), d = (ushort)(1 + GlowSides + next);
                    mesh.SetNextIndex(0); mesh.SetNextIndex(a); mesh.SetNextIndex(b);
                    mesh.SetNextIndex(a); mesh.SetNextIndex(c); mesh.SetNextIndex(d);
                    mesh.SetNextIndex(a); mesh.SetNextIndex(d); mesh.SetNextIndex(b);
                }
            }

            private void DrawOutline(MeshGenerationContext context)
            {
                Vector2 half = Home.size * (CardScale * 0.5f);
                float corner = half.x * 0.12f;
                Painter2D painter = context.painter2D;
                painter.strokeColor = new Color(0.75f, 0.98f, 1f, OutlineAlpha);
                painter.lineWidth = Mathf.Max(2f, half.x * 0.03f);
                Vector2 c = CardCenter;
                painter.BeginPath();
                painter.MoveTo(new Vector2(c.x - half.x + corner, c.y - half.y));
                painter.ArcTo(new Vector2(c.x + half.x, c.y - half.y), new Vector2(c.x + half.x, c.y + half.y), corner);
                painter.ArcTo(new Vector2(c.x + half.x, c.y + half.y), new Vector2(c.x - half.x, c.y + half.y), corner);
                painter.ArcTo(new Vector2(c.x - half.x, c.y + half.y), new Vector2(c.x - half.x, c.y - half.y), corner);
                painter.ArcTo(new Vector2(c.x - half.x, c.y - half.y), new Vector2(c.x + half.x, c.y - half.y), corner);
                painter.ClosePath();
                painter.Stroke();
            }

            private static void Quad(MeshGenerationContext context, Texture2D texture, Vector2 center,
                Vector2 size, float angle, float alpha)
            {
                MeshWriteData mesh = context.Allocate(4, 6, texture);
                float sin = Mathf.Sin(angle), cos = Mathf.Cos(angle);
                var tint = new Color(1f, 1f, 1f, alpha);
                for (int i = 0; i < 4; i++)
                {
                    // Clockwise from the top left, the winding UI Toolkit draws.
                    float u = i == 1 || i == 2 ? 1f : 0f, v = i >= 2 ? 1f : 0f;
                    var p = new Vector2((u - 0.5f) * size.x, (v - 0.5f) * size.y);
                    mesh.SetNextVertex(new Vertex
                    {
                        position = new Vector3(center.x + p.x * cos - p.y * sin, center.y + p.x * sin + p.y * cos, Vertex.nearZ),
                        uv = new Vector2(u, 1f - v),
                        tint = tint,
                    });
                }
                mesh.SetNextIndex(0); mesh.SetNextIndex(1); mesh.SetNextIndex(2);
                mesh.SetNextIndex(0); mesh.SetNextIndex(2); mesh.SetNextIndex(3);
            }
        }
    }
}
