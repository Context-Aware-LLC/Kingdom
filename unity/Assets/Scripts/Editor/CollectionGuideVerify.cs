using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using Kingdom.Core.Collection;
using Kingdom.Net.Client.Collection;
using Kingdom.Net.Client.Shop;
using Kingdom.Presentation;
using Kingdom.Session;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;
using Object = UnityEngine.Object;
using PointerType = UnityEngine.UIElements.PointerType;

namespace Kingdom.Editor
{
    public static class CollectionGuideVerify
    {
        private const BindingFlags Instance = BindingFlags.NonPublic | BindingFlags.Instance;

        public static void Run()
        {
            string scratch = Path.Combine(Path.GetTempPath(), "kingdom-guide-36-" + Guid.NewGuid().ToString("N"));
            var local = typeof(PlayerAccount).GetField("_local", BindingFlags.NonPublic | BindingFlags.Static);
            object original = local.GetValue(null);
            try
            {
                foreach (bool touch in new[] { false, true })
                {
                    foreach (bool start in new[] { false, true })
                    {
                        var choiceAccount = new PlayerAccount(scratch, $"choice-{touch}-{start}");
                        local.SetValue(null, choiceAccount);
                        VerifyTutorialChoice(choiceAccount, touch, start);
                    }

                    var account = new PlayerAccount(scratch, touch ? "touch" : "mouse");
                    local.SetValue(null, account);
                    FirstRunMarkers.Mark(FirstRunMarkers.CollectionGuide);
                    VerifyMenu(touch);
                    VerifyCollection(account, touch, interrupt: false);

                    var interrupted = new PlayerAccount(scratch, touch ? "touch-resume" : "mouse-resume");
                    local.SetValue(null, interrupted);
                    VerifyCollection(interrupted, touch, interrupt: true);
                    using var resumed = new Screen("Collection/CollectionScreen", typeof(CollectionController));
                    BindCollection(resumed, interrupted);
                    resumed.Expect("decks-button", "guide_tap_decks");
                    resumed.Tap("decks-button", touch);
                    Require(FirstRunMarkers.Has(FirstRunMarkers.CollectionDecksGuideDone), "resumed Decks step completes");
                    Debug.Log($"[CollectionGuideVerify] PASS {(touch ? "touch" : "mouse")} fresh local account and interruption");
                }
            }
            finally
            {
                local.SetValue(null, original);
                if (Directory.Exists(scratch)) Directory.Delete(scratch, recursive: true);
            }
        }

        private static void VerifyTutorialChoice(PlayerAccount account, bool touch, bool start)
        {
            using var menu = new Screen("MainMenu/MainMenuScreen", typeof(MainMenuController));
            menu.Root.Q("root").RemoveFromClassList("mm-root--hidden");
            menu.Root.Q("root").RemoveFromClassList("mm-root--entering");
            var lesson = new FirstRunTidbit(menu.Root);
            Set(menu.Controller, "_tidbit", lesson);
            var snapshot = CollectionSnapshot.SyncedUnchanged(new WalletSnapshot(70, 0, 100),
                new Dictionary<string, long> { [OnboardingGrant.StarterPack().Id] = 5 });
            Set(menu.Controller, "_shelf", snapshot);
            Set(menu.Controller, "_goldBalance", menu.Root.Q<Label>("gold-balance"));
            Set(menu.Controller, "_vaultPackCount", menu.Root.Q<Label>("vault-pack-count"));
            Call(menu.Controller, "GuideTo", "");
            Require(lesson.ShowTutorialChoice(accepted => Call(menu.Controller, "ApplyTutorialChoice", accepted)),
                "first-run choice uses the main menu scroll");
            Require(menu.Root.Q<Label>("tidbit-body").text == Loc.Get("tutorial_offer_body"), "scroll asks about the tutorial");
            menu.Dismiss(lesson, touch, start ? "btn-tidbit-done" : "btn-tidbit-skip-tutorial", remainsShowing: start);

            if (start)
            {
                Require(FirstRunMarkers.Has(FirstRunMarkers.TutorialStarted)
                    && !FirstRunMarkers.Has(FirstRunMarkers.TutorialSkipped)
                    && menu.Root.Q<Label>("tidbit-title").text == Loc.Get("tidbit_grant_title")
                    && menu.Root.Q<Button>("btn-tidbit-skip-tutorial").style.display.value == DisplayStyle.None,
                    "opting in remembers the choice and continues to the Royal Grant");
                return;
            }

            Require(FirstRunMarkers.Has(FirstRunMarkers.TutorialSkipped)
                && Get(menu.Controller, "_guideTarget") == null
                && !menu.Root.Q<Button>("btn-find-game").ClassListContains("mm-guide-locked"),
                "Just Play remembers the choice and frees the menu");
            Require(menu.Root.Q<Label>("gold-balance").text == WalletDisplay.IconAmount(70)
                && menu.Root.Q<Label>("vault-pack-count").text == Loc.Format("menu_vault_pack_count", 5),
                "Just Play immediately shows the granted supplies");
            FirstRunMarkers.Mark(FirstRunMarkers.CollectionGuide);
            Require(!FirstRunMarkers.CollectionGuidePending(), "a skipped tutorial cannot rearm the menu guide");
            using var collection = new Screen("Collection/CollectionScreen", typeof(CollectionController));
            var collectionLesson = BindCollection(collection, account);
            Require(!collectionLesson.IsShowing && Get(collection.Controller, "_spotlight") == null,
                "visiting Collection after skipping shows neither the lesson nor the spotlight");
        }

        private static void VerifyMenu(bool touch)
        {
            using var menu = new Screen("MainMenu/MainMenuScreen", typeof(MainMenuController));
            menu.Root.Q("root").RemoveFromClassList("mm-root--hidden");
            menu.Root.Q("root").RemoveFromClassList("mm-root--entering");
            Call(menu.Controller, "GuideTo", "btn-collection");
            menu.Expect("btn-collection", "guide_tap_collection");
            int clicks = 0;
            menu.Root.Q<Button>("btn-collection").clicked += () => clicks++;
            menu.Tap("btn-collection", touch);
            Require(clicks == 1 && FirstRunMarkers.CollectionGuidePending(), "Collection receives input and an interrupted load remains pending");
        }

        private static void VerifyCollection(PlayerAccount account, bool touch, bool interrupt)
        {
            using var screen = new Screen("Collection/CollectionScreen", typeof(CollectionController));
            FirstRunTidbit lesson = BindCollection(screen, account);
            screen.Dismiss(lesson, touch);
            screen.Expect("query-toggle", "guide_tap_filters");
            screen.Tap("query-toggle", touch);
            Require(lesson.IsShowing && !screen.Root.Q<Button>("decks-button").ClassListContains("col-guide"),
                "Filters lesson opens before Decks is highlighted");
            screen.DismissDuringNarration(lesson, touch);
            screen.Expect("query-toggle", "guide_close_filters");
            Require(screen.Root.Q("query-scrim").pickingMode == PickingMode.Position
                && !screen.Root.Q<Button>("decks-button").ClassListContains("col-guide"), "open Filters intercepts Decks and highlights only Close Filters");
            if (interrupt) return;

            screen.Tap("query-toggle", touch);
            Require(!lesson.IsShowing && screen.Root.Q("query-scrim").pickingMode == PickingMode.Ignore,
                "close releases the scrim and does not replay the lesson");
            screen.Expect("decks-button", "guide_tap_decks");
            screen.Tap("decks-button", touch);
            Require(screen.Root.Q("deck-drawer").ClassListContains("deck-drawer--open"), "Decks opens its drawer");
            Require(FirstRunMarkers.Has(FirstRunMarkers.CollectionDecksGuideDone), "opening Decks completes the guide");
        }

        private static FirstRunTidbit BindCollection(Screen screen, PlayerAccount account)
        {
            Set(screen.Controller, "_account", account);
            Set(screen.Controller, "_db", CardDatabaseLoader.Load());
            Set(screen.Controller, "_owned", new EmptyCollection());
            Call(screen.Controller, "CacheElements");
            Call(screen.Controller, "BuildCraftModal");
            Call(screen.Controller, "BuildSparesPanel");
            Call(screen.Controller, "WireChrome");
            Call(screen.Controller, "WireLessonGate");
            var lesson = new FirstRunTidbit(screen.Root);
            Set(screen.Controller, "_tidbit", lesson);
            Call(screen.Controller, "OfferFirstLook");
            return lesson;
        }

        private sealed class EmptyCollection : IOwnedCardCounts { public int CopiesOwned(int cardId) => 0; }

        private sealed class Screen : IDisposable
        {
            private readonly ScriptableObject _owner = ScriptableObject.CreateInstance<CollectionDeckDragVerifyOwner>();
            private readonly IPanel _panel;
            private readonly GameObject _host = new GameObject("Collection guide check");
            public readonly VisualElement Root;
            public readonly Component Controller;

            public Screen(string asset, Type controller)
            {
                var panelType = typeof(VisualElement).Assembly.GetType("UnityEngine.UIElements.Panel");
                _panel = (IPanel)panelType.GetMethod("CreateEditorPanel", BindingFlags.NonPublic | BindingFlags.Static)
                    .Invoke(null, new object[] { _owner });
                Root = _panel.visualTree;
                Root.style.width = 2400;
                Root.style.height = 1080;
                Root.styleSheets.Add(AssetDatabase.LoadAssetAtPath<ThemeStyleSheet>("Assets/UI/Common/theme.tss"));
                AssetDatabase.LoadAssetAtPath<VisualTreeAsset>($"Assets/UI/{asset}.uxml").CloneTree(Root);
                _host.SetActive(false);
                Controller = _host.AddComponent(controller);
                Set(Controller, "_root", Root);
            }

            public void Expect(string button, string key)
            {
                var spotlight = (GuideSpotlight)Get(Controller, "_spotlight");
                _panel.Pick(Vector2.one);
                Call(spotlight, "Place");
                var instruction = Root.Q<Label>("guide-spotlight-instruction");
                var target = Root.Q<Button>(button);
                Require(spotlight.Target == target && instruction.text == Loc.Get(key)
                    && instruction.pickingMode == PickingMode.Ignore, $"{key} is on the expected target and ignores picking");
                var picked = _panel.Pick(target.worldBound.center);
                Require(picked == target, $"{button} is the actual pick target (picked '{picked?.name}', bounds {target.worldBound})");
            }

            public void Tap(string button, bool touch)
            {
                _panel.Pick(Vector2.one);
                var expected = Root.Q<Button>(button);
                var position = expected.worldBound.center;
                var target = _panel.Pick(position);
                Require(target == expected || expected.Contains(target), $"{button} receives {(touch ? "touch" : "mouse")} (picked {target?.name})");
                using var down = PointerDownEvent.GetPooled(new Event { type = EventType.MouseDown, button = 0, mousePosition = position });
                using var up = PointerUpEvent.GetPooled(new Event { type = EventType.MouseUp, button = 0, mousePosition = position });
                Send(down, target, touch, 1);
                Send(up, (VisualElement)_panel.GetCapturingElement(touch ? 1 : 0) ?? target, touch, 0);
            }

            public void Dismiss(FirstRunTidbit lesson, bool touch, string button = "btn-tidbit-done", bool remainsShowing = false)
            {
                var scroll = (ProclamationScroll)Get(lesson, "_scroll");
                FinishMotion(scroll);
                Tap(button, touch);
                FinishMotion(scroll);
                Require(lesson.IsShowing == remainsShowing, "scroll advances after tapping " + button);
            }

            public void DismissDuringNarration(FirstRunTidbit lesson, bool touch)
            {
                var scroll = (ProclamationScroll)Get(lesson, "_scroll");
                FinishMotion(scroll);
                // Edit mode does not play the recording. Attach a clip to the real narrator
                // so we can verify the tap clears it before the closing animation completes.
                var voice = NarratorVoice.Create();
                // Not ??: in the Editor a missing component comes back as an object that only == calls null.
                if (!voice.TryGetComponent(out AudioSource source)) source = voice.gameObject.AddComponent<AudioSource>();
                Set(voice, "_source", source);
                var clip = AudioClip.Create("Tutorial test narration", 44100, 1, 44100, false);
                try
                {
                    source.clip = clip;
                    Set(lesson, "_voice", voice);
                    Tap("btn-tidbit-done", touch);
                    Require(source.clip == null && lesson.IsShowing && scroll.IsMoving
                        && FirstRunMarkers.Has(FirstRunMarkers.Tidbit("filters")),
                        "Got it stops narration and starts closing without a playback-completion signal");
                    FinishMotion(scroll);
                    Require(!lesson.IsShowing, "the scroll rolls shut after the tap");
                }
                finally
                {
                    if (voice != null) voice.Close();
                    Object.DestroyImmediate(clip);
                }
            }

            private void FinishMotion(ProclamationScroll scroll)
            {
                for (int i = 0; i < 3 && scroll.IsMoving; i++)
                {
                    _panel.Pick(Vector2.one);
                    Set(scroll, "_motionStartedAt", Time.realtimeSinceStartup - 5f);
                    Call(scroll, "Tick");
                }
                Require(!scroll.IsMoving, "scroll animation settles");
            }

            public void Dispose()
            {
                if (Get(Controller, "_spotlight") is GuideSpotlight spotlight) spotlight.Hide();
                _panel.Dispose();
                Object.DestroyImmediate(_host);
                Object.DestroyImmediate(_owner);
            }
        }

        private static void Send<T>(PointerEventBase<T> evt, VisualElement target, bool touch, int buttons)
            where T : PointerEventBase<T>, new()
        {
            var type = typeof(PointerEventBase<T>);
            type.GetProperty("pointerId").SetValue(evt, touch ? 1 : 0);
            type.GetProperty("pointerType").SetValue(evt, touch ? PointerType.touch : PointerType.mouse);
            type.GetProperty("isPrimary").SetValue(evt, true);
            type.GetProperty("pressedButtons").SetValue(evt, buttons);
            evt.target = target;
            target.SendEvent(evt);
        }

        private static object Get(object instance, string field) => instance.GetType().GetField(field, Instance).GetValue(instance);
        private static void Set(object instance, string field, object value) => instance.GetType().GetField(field, Instance).SetValue(instance, value);
        private static void Call(object instance, string method, params object[] args) => instance.GetType().GetMethod(method, Instance).Invoke(instance, args);
        private static void Require(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
        }
    }
}
