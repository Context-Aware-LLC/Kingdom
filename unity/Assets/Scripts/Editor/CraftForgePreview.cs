using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Kingdom.Core.Cards;
using Kingdom.Core.Collection;
using Kingdom.Core.Contracts;
using Kingdom.Presentation;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.UIElements;

namespace Kingdom.Editor
{
    /// <summary>Opt-in runtime review of the crafting modal and its forge, with made-up balances and
    /// no server. Run in the shared Editor with -batchmode (graphics enabled), -executeMethod
    /// Kingdom.Editor.CraftForgePreview.Run. Exits after writing captures and assertions.</summary>
    public static class CraftForgePreview
    {
        private const string Running = "Kingdom.CraftForgePreview.Running";
        private static readonly (string Name, int Width, int Height)[] Screens =
        {
            ("phone", 2400, 1080), ("desktop", 1920, 1080), ("tablet", 1440, 1080),
        };

        private static RenderTexture _target;
        private static VisualElement _root;
        private static string _output;

        [InitializeOnLoadMethod]
        private static void Resume()
        {
            EditorApplication.playModeStateChanged += state =>
            {
                if (state == PlayModeStateChange.EnteredPlayMode && SessionState.GetBool(Running, false))
                    EditorApplication.delayCall += Review;
            };
        }

        public static void Run()
        {
            if (!Application.isBatchMode)
                throw new InvalidOperationException("Use the dedicated batch review so an open scene is never replaced.");
            SessionState.SetBool(Running, true);
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            EditorApplication.EnterPlaymode();
        }

        private static async void Review()
        {
            // The language choice is a PlayerPref every Editor on this machine shares.
            string language = Loc.Language;
            Exception error = null;
            try
            {
                Loc.SetLanguage("en");
                await ReviewAll();
            }
            catch (Exception ex) { error = ex; }
            finally { Loc.SetLanguage(language); }

            SessionState.EraseBool(Running);
            if (error != null) Debug.LogError("[CraftForgePreview] FAIL " + error);
            else Debug.Log("[CraftForgePreview] ALL PASS; captures: " + _output);
            EditorApplication.Exit(error == null ? 0 : 1);
        }

        private static async Task ReviewAll()
        {
            string reviews = Path.GetFullPath(Path.Combine(Application.dataPath, "../../art-pipeline/ui/crafting"));
            int version = 1;
            do { _output = Path.Combine(reviews, "runtime-review-v" + version++); }
            while (Directory.Exists(_output));
            Directory.CreateDirectory(_output);

            _target = new RenderTexture(Screens[0].Width, Screens[0].Height, 24);
            _target.Create();
            PanelSettings settings = UnityEngine.Object.Instantiate(AssetDatabase.LoadAssetAtPath<PanelSettings>(
                "Assets/UI/Common/KingdomPanelSettings.asset"));
            settings.targetTexture = _target;
            settings.clearColor = true;
            var host = new GameObject("CraftForgePreview");
            host.AddComponent<AudioListener>();
            var document = host.AddComponent<UIDocument>();
            document.panelSettings = settings;
            document.visualTreeAsset = AssetDatabase.LoadAssetAtPath<VisualTreeAsset>(
                "Assets/UI/Collection/CollectionScreen.uxml");
            _root = document.rootVisualElement;
            UiLocalizer.Attach(_root);
            var database = CardDatabaseLoader.Load();
            var baker = host.AddComponent<CardFaceBaker>();
            baker.Initialize(database);
            var modal = new CraftModal(_root, baker);
            // The collection screen closes the spares panel at startup; nothing here builds one.
            _root.Q("spares-panel").style.display = DisplayStyle.None;
            _root.Q("spares-scrim").style.display = DisplayStyle.None;
            Check(modal.IsBound, "every element of the modal is bound");
            CardDefinition card = database.AllCollectible().First(c => c.Rarity == Rarity.LEGENDARY);

            foreach ((string name, int width, int height) in Screens)
            {
                _target.Release();
                _target.width = width;
                _target.height = height;
                _target.Create();
                Show(modal, card, 2, 5000);
                await Task.Delay(1500);
                CheckLayout(name);
                Capture(name + "-rest");
            }

            Loc.SetLanguage("de");
            Show(modal, card, 2, 5000);
            await Task.Delay(500);
            CheckLayout("tablet German");
            Capture("tablet-rest-de");
            Loc.SetLanguage("en");

            _target.Release();
            _target.width = 2400;
            _target.height = 1080;
            _target.Create();

            Show(modal, card, 2, 5000);
            await Task.Delay(500);
            await Play(modal, render: false, copies: 1, shards: 5400, "reduce", 300, 620, 760, 1000, 1250, 1700);
            Check(_root.Q<Label>("craft-shard-balance").text == "5400", "Reduce lands on the server's balance");

            Show(modal, card, 0, 5000);
            await Task.Delay(500);
            await Play(modal, render: true, copies: 1, shards: 3400, "render", 500, 1000, 1200, 1450, 1700, 2300);
            Check(_root.Q<Label>("craft-shard-balance").text == "3400", "Render lands on the server's balance");
            Check(Mathf.Approximately(_root.Q("craft-forge-charged").resolvedStyle.opacity, 0f), "the forge returns to rest");

            Show(modal, card, 1, 5000);
            await Task.Delay(500);
            using (var cancel = new CancellationTokenSource())
            {
                Task play = modal.PlayConfirmedCraftAsync(true, 2, 0, cancel.Token);
                await Task.Delay(900);
                cancel.Cancel();
                try { await play; } catch (OperationCanceledException) { }
                await Task.Delay(100);
                Check(Mathf.Approximately(_root.Q("craft-forge-charged").resolvedStyle.opacity, 0f) &&
                      Mathf.Approximately(_root.Q("craft-card-face").resolvedStyle.opacity, 1f),
                    "leaving mid-animation restores the card and the forge");
            }
            modal.Close();
        }

        private static void Show(CraftModal modal, CardDefinition card, int copies, long shards)
            => modal.Open(card, Crafting.OfferRender(card, copies, shards), Crafting.OfferReduce(card, copies), shards);

        private static async Task Play(CraftModal modal, bool render, int copies, long shards, string name, params int[] at)
        {
            float started = Time.realtimeSinceStartup;
            Task play = modal.PlayConfirmedCraftAsync(render, copies, shards, CancellationToken.None);
            foreach (int milliseconds in at)
            {
                int wait = milliseconds - (int)((Time.realtimeSinceStartup - started) * 1000f);
                if (wait > 0) await Task.Delay(wait);
                int now = (int)((Time.realtimeSinceStartup - started) * 1000f);
                Capture($"{name}-{milliseconds:0000}-shot-at-{now:0000}");
            }
            await play;
        }

        private static void CheckLayout(string screen)
        {
            Rect modal = _root.Q("craft-modal").worldBound;
            Rect card = _root.Q("craft-card-face").worldBound;
            Rect forge = _root.Q("craft-forge").worldBound;
            Rect render = _root.Q("craft-render-half").worldBound;
            Rect reduce = _root.Q("craft-reduce-half").worldBound;
            Debug.Log($"[CraftForgePreview] {screen}: modal {modal} card {card} forge {forge} render {render} reduce {reduce}");
            Check(forge.width > 300f && Mathf.Approximately(forge.width, forge.height), screen + ": the forge is a readable square");
            Check(card.xMax <= forge.xMin + 1f && forge.xMax <= render.xMin + 1f, screen + ": card, forge and actions do not overlap");
            Check(render.xMax <= modal.xMax && reduce.yMax <= modal.yMax, screen + ": the actions stay inside the modal");
            foreach (VisualElement half in new[] { _root.Q("craft-render-half"), _root.Q("craft-reduce-half") })
            {
                VisualElement[] parts = half.Children().Where(c => c.resolvedStyle.display != DisplayStyle.None).ToArray();
                for (int i = 0; i < parts.Length; i++)
                {
                    Check(parts[i].worldBound.yMin >= half.worldBound.yMin - 1f && parts[i].worldBound.yMax <= half.worldBound.yMax + 1f,
                        $"{screen}: {half.name} holds row {i}");
                    if (i > 0)
                        Check(parts[i].worldBound.yMin >= parts[i - 1].worldBound.yMax - 1f, $"{screen}: {half.name} row {i} clears the one above");
                }
            }
        }

        private static void Check(bool condition, string label)
        {
            if (!condition) throw new InvalidOperationException(label);
            Debug.Log("[CraftForgePreview] PASS " + label);
        }

        private static void Capture(string name)
        {
            RenderTexture prior = RenderTexture.active;
            RenderTexture.active = _target;
            var image = new Texture2D(_target.width, _target.height, TextureFormat.RGBA32, false);
            image.ReadPixels(new Rect(0, 0, _target.width, _target.height), 0, 0);
            image.Apply();
            File.WriteAllBytes(Path.Combine(_output, name + ".png"), image.EncodeToPNG());
            UnityEngine.Object.Destroy(image);
            RenderTexture.active = prior;
        }
    }
}
