using System;
using System.Collections.Generic;
using System.IO;
using Kingdom.Core.Collection;
using UnityEngine;

namespace Kingdom.Session
{
    /// <summary>
    /// What this player has already been shown once — the beats that must not play twice.
    /// Slice 2 of <c>docs/dev-docs/specs/first-run-and-pack-opening.md</c>.
    ///
    /// <para><b>A presentation fact, not an entitlement.</b> It lives on local disk beside
    /// <c>owned-cards.json</c> rather than in the ledger because nothing here is owed to the player:
    /// its worst failure is a reinstalling player seeing a nice animation once more. Compare
    /// <c>onboarded</c> on the account, a server flag derived from the same ledger (true once the
    /// starter gift is granted and fully opened) and deliberately NOT what the gift routes on: it
    /// only says the gift is over, never which pack is next.</para>
    ///
    /// <para>The ledger owns starter supplies. These markers remember the tutorial choice and
    /// presentation progress. For players taking the tutorial, the ledger's remaining starter packs
    /// still drive the vault guide, even after the gift presentation has played.</para>
    ///
    /// <para><b>Nothing is cached.</b> The file is two lines and is read at most twice in a session,
    /// while a cache would have to be invalidated on every <see cref="DeviceAccounts.SwitchTo"/> the
    /// way <see cref="PlayerAccount.InvalidateLocal"/> is — a bug worth not being able to have. Every
    /// read resolves the scope fresh.</para>
    ///
    /// <para><b>Every failure reads as "not marked".</b> A missing file is the normal first-run state,
    /// and an unreadable one must not be able to block the gift it exists only to suppress. A write
    /// that fails is logged and swallowed for the same reason: losing the marker costs one replayed
    /// animation, and throwing out of it would cost the player their pack-opening.</para>
    /// </summary>
    public static class FirstRunMarkers
    {
        public const string TutorialStarted = "tutorial:started";
        public const string TutorialSkipped = "tutorial:skipped";

        /// <summary>
        /// The gift has been seen. Written on the first pack a player OPENS, never on arrival at the
        /// vault — a player who force-quits the instant the scene loads has not had their gift yet.
        /// </summary>
        public const string Gift = "gift";

        /// <summary>
        /// The starter grant has been presented on the main menu: the royal-grant tidbit, then the
        /// shards, gold and packs flying to where they live (Sam, 2026-11-04). Written when the last
        /// item lands, so a player who quits mid-presentation sees it again.
        /// </summary>
        public const string GiftPresented = "gift:presented";

        /// <summary>
        /// The marker for one first-run tidbit, namespaced so a catalog id can never collide with
        /// <see cref="Gift"/> or with a marker added later. The id half is
        /// <c>Presentation.Tidbit.Id</c>, which is why that field is documented as stable across
        /// releases: renaming one replays a card the player has already dismissed.
        /// </summary>
        public static string Tidbit(string id) => string.IsNullOrEmpty(id) ? null : "tidbit:" + id;

        /// <summary>
        /// The collection guide is ARMED: this player has just opened the last of their starter packs,
        /// so the main menu dims everything but Collection until they go there (Sam, 2026-11-04).
        /// Written by <c>PackVaultController</c> when the starter line reaches zero on an open.
        ///
        /// <para><b>Armed positively, never inferred from an absence.</b> The guide is on only while
        /// this marker is present and <see cref="CollectionGuideDone"/> is not. A player who finished
        /// their starter packs before this marker existed has neither, so a returning player updating
        /// into this build never finds their menu locked.</para>
        /// </summary>
        public const string CollectionGuide = "guide:collection";

        /// <summary>The quest lesson is ARMED: this player has created a character (a deck), so the next
        /// main menu lights the quest row and reads the store tidbit (Sam, 2026-11-05). Written by
        /// <c>CharacterCreateController</c>; the lesson is done once tidbit "store" is seen.</summary>
        public const string QuestLesson = "lesson:quests";

        /// <summary>Collection has loaded after the guided menu. Written by <c>CollectionController</c>
        /// so an interrupted scene load can still recover the menu guide.</summary>
        public const string CollectionGuideDone = "guide:collection-done";

        /// <summary>The player opened Filters during the guide. Once the Filters lesson is seen,
        /// this keeps the Decks step pending across visits.</summary>
        public const string CollectionDecksGuide = "guide:collection-decks";

        /// <summary>The player opened the deck chooser during the Collection guide.</summary>
        public const string CollectionDecksGuideDone = "guide:collection-decks-done";

        /// <summary>
        /// True while the main menu should hold the player to Collection: the guide was armed and has
        /// not been completed. One read of the file, not two. Every failure reads as false, so a
        /// broken marker store can only ever release the menu, never lock it.
        /// </summary>
        public static bool CollectionGuidePending()
        {
            List<string> markers = Load();
            return !markers.Contains(TutorialSkipped) && markers.Contains(CollectionGuide)
                && !markers.Contains(CollectionGuideDone);
        }

        /// <summary>
        /// <c>first-run.json</c>, in the scope directory beside <c>owned-cards.json</c> and
        /// <c>decks.json</c>.
        ///
        /// <para><b>Deliberately not in <see cref="CollectionPaths"/></b>, which is the layout of the
        /// player's <i>collection</i> — the things they own. This is a record of what they have been
        /// shown. It shares the folder because it shares the identity scope, and for no other
        /// reason.</para>
        /// </summary>
        public const string FileName = "first-run.json";

        /// <summary>True when <paramref name="marker"/> has already been written for this player.</summary>
        public static bool Has(string marker)
        {
            if (string.IsNullOrEmpty(marker)) return false;
            return Load().Contains(marker);
        }

        /// <summary>
        /// Record <paramref name="marker"/> as seen. Idempotent — re-marking rewrites the same file
        /// rather than growing it, so a caller does not have to check first.
        /// </summary>
        public static void Mark(string marker)
        {
            if (string.IsNullOrEmpty(marker)) return;

            List<string> markers = Load();
            if (markers.Contains(marker)) return;
            markers.Add(marker);

            string path = PathOrNull();
            if (path == null) return;

            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                File.WriteAllText(path, JsonUtility.ToJson(new Payload { seen = markers.ToArray() }));
            }
            catch (Exception ex)
            {
                // Non-fatal by construction — see the type remarks. The player replays a beat; they
                // do not lose anything they own.
                Debug.LogWarning($"[FirstRun] could not record '{marker}' " +
                                 $"({ex.GetType().Name}: {ex.Message}).");
            }
        }

        private static List<string> Load()
        {
            string path = PathOrNull();
            if (path == null) return new List<string>();

            try
            {
                if (!File.Exists(path)) return new List<string>();
                Payload payload = JsonUtility.FromJson<Payload>(File.ReadAllText(path));
                return payload?.seen == null ? new List<string>() : new List<string>(payload.seen);
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[FirstRun] could not read {FileName} " +
                                 $"({ex.GetType().Name}: {ex.Message}); treating it as unmarked.");
                return new List<string>();
            }
        }

        /// <summary>
        /// The file for the signed-in player, or null when there is no resolvable one.
        ///
        /// <para><see cref="PlayerAccount.Local"/> reads Unity API and throws on a corrupt collection.
        /// Both are real: this is called from screens that may run before an account exists at all.
        /// Null means "no marker store", which every caller already handles as "not marked".</para>
        /// </summary>
        private static string PathOrNull()
        {
            try
            {
                return Path.Combine(PlayerAccount.Local.ScopeDirectory, FileName);
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[FirstRun] no player scope to store markers in " +
                                 $"({ex.GetType().Name}: {ex.Message}).");
                return null;
            }
        }

        /// <summary><see cref="JsonUtility"/> serializes fields on a concrete type and cannot see a
        /// collection on its own, so the set travels as an array in a wrapper.</summary>
        [Serializable]
        private sealed class Payload
        {
            public string[] seen;
        }
    }
}
