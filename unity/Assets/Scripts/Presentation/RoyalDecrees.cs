using System.Collections.Generic;

namespace Kingdom.Presentation
{
    /// <summary>
    /// The one rotating pool of joke lines shown during waits (Kingdom#8): the loading plates,
    /// matchmaking, the quest strip and the leaderboards. The lines are data, the
    /// <c>royal_decrees</c> array in <c>Resources/Localization/values/decrees.xml</c>; nothing here
    /// names one. Today's Decree on the main menu (Kingdom#12) draws from the same pool.
    ///
    /// <para>A decree is only ever the SECOND line (whimsy rule 1): <see cref="Beneath(string)"/>
    /// puts it under a plain status that still says what is happening.</para>
    /// </summary>
    public static class RoyalDecrees
    {
        private static readonly DecreeBag Bag = new DecreeBag(new System.Random());

        /// <summary>The next decree, never the one drawn just before it; null when no pool ships.</summary>
        public static string Next()
        {
            // A literal, so LocalizationVerify's key check sees it.
            IReadOnlyList<string> pool = Loc.Pool("royal_decrees");
            int index = Bag.Next(pool.Count);
            return index < 0 ? null : pool[index];
        }

        /// <summary><paramref name="plain"/> with the next decree under it.</summary>
        public static string Beneath(string plain) => Beneath(plain, Next());

        /// <summary>
        /// <paramref name="plain"/> with <paramref name="decree"/> under it, smaller and in italics.
        /// Rich text, which both the UI Toolkit labels and the plates' TextMeshPro read. With no
        /// decree, the plain line alone.
        /// </summary>
        public static string Beneath(string plain, string decree)
            => string.IsNullOrEmpty(decree) ? plain : plain + "\n<size=80%><i>" + decree + "</i></size>";
    }
}
