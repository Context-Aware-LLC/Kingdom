using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Kingdom.Core.Cards;
using Kingdom.Core.Collection;
using Kingdom.Core.Contracts;

namespace Kingdom.Net.Server.Accounts
{
    /// <summary>Whether this call resolved the pack or found it already resolved.</summary>
    public enum PackOpenStatus
    {
        /// <summary>This call opened the pack; every award below was granted by it.</summary>
        Opened,

        /// <summary>
        /// The pack instance was already fully opened. <b>Nothing was granted and no counter moved.</b>
        /// The awards are reconstructed from the ledger — see <see cref="PackOpenOutcome.Awards"/> for
        /// what survives that round trip.
        /// </summary>
        AlreadyOpened,
    }

    /// <summary>The result of asking the server to open one pack instance.</summary>
    public sealed class PackOpenOutcome
    {
        public PackOpenStatus Status { get; }
        public string PackId { get; }
        public string PackInstanceId { get; }

        /// <summary>
        /// What the player got, in slot order.
        ///
        /// <para>On <see cref="PackOpenStatus.AlreadyOpened"/> these are read back out of the ledger, so
        /// the card ids, rarities and shard totals are exact but <see cref="PackSlotAward.Upgrade"/> is
        /// always <see cref="PackUpgrade.None"/> — which guarantee fired is reveal chrome, not an
        /// entitlement, and the ledger deliberately does not record it.</para>
        /// </summary>
        public IReadOnlyList<PackSlotAward> Awards { get; }

        /// <summary>The pity counters after this open. Unchanged from before on a replay.</summary>
        public PackPityState Pity { get; }

        public PackOpenOutcome(PackOpenStatus status, string packId, string packInstanceId,
                               IReadOnlyList<PackSlotAward> awards, PackPityState pity)
        {
            Status = status;
            PackId = packId;
            PackInstanceId = packInstanceId;
            Awards = awards ?? Array.Empty<PackSlotAward>();
            Pity = pity;
        }

    }

    /// <summary>
    /// Binds the pure <see cref="BoosterPackOpener"/> to the append-only entitlement ledger (EF-072) —
    /// the server-authoritative half of NOR-109. A client asks to open a pack instance; this decides
    /// what is in it and writes the grants. The client renders the answer and never computes one
    /// (ADR-0004).
    ///
    /// <para><b>Exactly-once, by an atomic reservation plus write order.</b> There is no transaction
    /// spanning the ledger and the pity store, so the ordering below is doing that job and is not
    /// arbitrary:</para>
    /// <list type="number">
    ///   <item>atomically reserve one unopened pack entitlement for this instance;</item>
    ///   <item>project ownership from the ledger, <b>excluding this pack instance's own rows</b>;</item>
    ///   <item>roll (pure);</item>
    ///   <item>write the per-slot grant rows, each idempotent on its own derived transaction id;</item>
    ///   <item>write the completion marker;</item>
    ///   <item>advance the pity counters.</item>
    /// </list>
    /// <para>Step 1 prevents two server processes from spending one pack entitlement. Because the
    /// reservation is replay-safe, a crash leaves durable evidence that only this instance may resume.
    /// Ownership then ignores the rows this very instance wrote, so a crash during the slot grants
    /// re-rolls to a <b>bit-identical</b> result on the next attempt (same
    /// seed, same index, same ownership, same pity), the rows already written come back
    /// <see cref="GrantOutcome.Duplicate"/>, and the missing ones land. The open is therefore
    /// resumable, not merely non-duplicating.</para>
    ///
    /// <para>The completion marker is written <b>after</b> the slots, so its presence means "this pack is
    /// fully granted" and is what <see cref="PackOpenStatus.AlreadyOpened"/> keys off. One window
    /// remains, and it is stated rather than papered over: with a cursor pity store, a crash between
    /// step 5 and step 6 loses the pity ticks of the packs it wrote (a whole stack's, since a stack
    /// saves its cursor once). It cannot double-grant and it cannot lose a card; it can only make packs
    /// not count toward a pity clock. The production store, <see cref="LedgerPackPityStore"/>, derives
    /// pity from the completion rows themselves, so there the window does not exist.</para>
    ///
    /// <para><b>A stack is one pass, not a loop.</b> Every step above runs once for all the packs in
    /// it: one history read, one call that reserves them all, one write that lands every pack's seed,
    /// slot and completion rows. The production ledgers make each of those calls a single statement or
    /// transaction, so a stack's cards land together.</para>
    ///
    /// <para><b>Concurrency.</b> The ledger's per-player mutation lock spans reservation, grants, and
    /// the pity update. The in-memory adapter uses a semaphore; Postgres uses a session advisory lock,
    /// so different server processes cannot concurrently roll the same or different instances for one
    /// player. A dead process releases the database session and a retry can resume from the ledger.</para>
    /// </summary>
    public sealed class BoosterPackGrantService
    {
        /// <summary>Server-owned prefix for instance ids minted from durable open-count state.</summary>
        public const string OpenInstancePrefix = "open:";

        /// <summary>The largest player-requested batch. Keeps one mutation-lock hold bounded.</summary>
        public const int MaxBatchCount = 10;

        /// <summary>
        /// Ledger item prefix for a card entitlement: <c>card:1159</c> — the NUMERIC card id, which is
        /// the only key a card has. (The handle-shaped example this comment used to give predates the
        /// numeric-id migration; nothing has ever written one.)
        /// </summary>
        public const string CardItemPrefix = "card:";

        /// <summary>Ledger <c>source</c> for every row this service writes.</summary>
        public const string GrantSource = "pack_open";

        /// <summary>Every transaction id this service derives starts here, keyed by pack instance.</summary>
        public const string TxnPrefix = "packopen:";

        /// <summary>Suffix for the atomic ledger transaction that reserves an unopened pack.</summary>
        public const string ReservationSuffix = ":reserve";

        /// <summary>Ledger item prefix for the durable "fully opened" marker.</summary>
        public const string OpenedItemPrefix = "pack_opened:";

        /// <summary>Ledger item prefix for the durable seed row: <c>pack_seed:pack.pendingham</c>.</summary>
        public const string SeedItemPrefix = "pack_seed:";

        /// <summary>Transaction id suffix for the seed row: <c>packopen:{instanceId}:seed</c>.</summary>
        public const string SeedSuffix = ":seed";

        /// <summary>
        /// Source prefix for the seed row. The pack index (the value of <see cref="PackPityState.PacksOpened"/>
        /// at roll time) and then the unsigned seed follow, colon-separated:
        /// <c>pack_open_seed:7:14421760983122550784</c>. Read them back with
        /// <see cref="TryReadSeedRow"/>.
        ///
        /// <para><b>The seed lives in this string and NEVER in <see cref="EntitlementGrant.Qty"/>.</b>
        /// A qty is a quantity: the ledger's whole projection is <c>sum(qty) group by item</c>, and
        /// every seed row on a pack line shares one item key. A 64-bit seed parked there summed with
        /// the next one, and Postgres answers <c>sum</c> of a <c>bigint</c> as unbounded
        /// <c>numeric</c> — so the sum left <see cref="long"/> after a handful of opens and
        /// <c>GET /collection</c> began throwing <c>OverflowException</c> for that player, forever.
        /// It cost Sam his onboarding gift on the fifth pack (2026-09-04, live on Fly): the shelf
        /// 500'd, the client rendered it as "this server has no pack economy", and the account could
        /// not read its collection again. Nothing that is not a countable quantity goes in
        /// <see cref="EntitlementGrant.Qty"/>.</para>
        /// </summary>
        public const string SeedSourcePrefix = "pack_open_seed:";

        /// <summary>Every seed row carries this quantity. One row per open, so the balance of a
        /// <see cref="SeedItemPrefix"/> item is a count of opens — small, bounded, and summable.</summary>
        public const long SeedRowQty = 1;

        /// <summary>
        /// Read a seed row's <see cref="EntitlementGrant.Source"/> back into the two values a disputed
        /// open is re-rolled from. False when the string is not one this service wrote.
        /// </summary>
        public static bool TryReadSeedRow(string? source, out ulong seed, out int packIndex)
        {
            seed = 0;
            packIndex = 0;
            if (source is null) return false;
            if (!source.StartsWith(SeedSourcePrefix, StringComparison.Ordinal)) return false;

            string tail = source.Substring(SeedSourcePrefix.Length);
            int split = tail.IndexOf(':');
            if (split <= 0) return false;

            return int.TryParse(tail.Substring(0, split), NumberStyles.Integer,
                                CultureInfo.InvariantCulture, out packIndex)
                && ulong.TryParse(tail.Substring(split + 1), NumberStyles.Integer,
                                  CultureInfo.InvariantCulture, out seed);
        }

        private readonly IEntitlementLedger _ledger;
        private readonly IPackPityStore _pity;
        private readonly IPackSeedSource _seeds;
        private readonly ICardDatabase _cards;
        private readonly ITimeSource _time;

        public BoosterPackGrantService(IEntitlementLedger ledger, IPackPityStore pity,
                                       IPackSeedSource seeds, ICardDatabase cards, ITimeSource time)
        {
            _ledger = ledger ?? throw new ArgumentNullException(nameof(ledger));
            _pity = pity ?? throw new ArgumentNullException(nameof(pity));
            _seeds = seeds ?? throw new ArgumentNullException(nameof(seeds));
            _cards = cards ?? throw new ArgumentNullException(nameof(cards));
            _time = time ?? throw new ArgumentNullException(nameof(time));
        }

        /// <summary>
        /// Open one pack instance for one player.
        ///
        /// <para><paramref name="packInstanceId"/> identifies the <i>bought pack</i>, not the pack line —
        /// it is the idempotency anchor for the whole operation, so it must be minted server-side by
        /// whatever granted the pack (a store receipt id in NOR-107b). <b>Never accept it from the
        /// client:</b> a client that chooses it can replay one purchase into an unbounded number of
        /// opens by varying it, or grief another player by colliding with theirs.</para>
        /// </summary>
        public async Task<PackOpenOutcome> OpenAsync(Account account, BoosterPack pack, string packInstanceId,
                                                     CancellationToken ct = default)
        {
            if (account == null) throw new ArgumentNullException(nameof(account));
            if (pack == null) throw new ArgumentNullException(nameof(pack));
            if (string.IsNullOrEmpty(packInstanceId))
                throw new ArgumentException(
                    "A pack instance id is required; it is the idempotency key for the whole open.",
                    nameof(packInstanceId));
            EconomyAccountPolicy.RequireDurable(account);

            await using IAsyncDisposable gate =
                await _ledger.AcquirePlayerMutationLockAsync(account.PlayerId, ct).ConfigureAwait(false);
            IReadOnlyList<EntitlementGrant> history =
                await _ledger.HistoryAsync(account.PlayerId, ct).ConfigureAwait(false);
            IReadOnlyList<PackOpenOutcome> outcomes = await OpenLockedAsync(
                account.PlayerId, pack, new[] { packInstanceId }, history, ct).ConfigureAwait(false);
            return outcomes[0];
        }

        /// <summary>
        /// Open several owned packs while paying for one per-player mutation lock. Instance ids are
        /// minted inside that lock from the completion-marker balance, so every item in the result is
        /// distinct and ordered even when another device is also trying to open this pack line.
        /// Returns fewer than requested when the shelf became stale, and an empty list when none
        /// remain.
        ///
        /// <para><b>The whole stack costs a fixed handful of round trips, not a handful per pack.</b>
        /// It reads the player's history once, rolls every pack in memory, reserves every pack in one
        /// call and writes every card in one more. It used to read the whole history three times per
        /// pack and write each of a pack's seven rows on its own, so ten packs were ~150 round trips
        /// and thirty history reads, and Sam watched a stack of ten sit silent long enough to wonder
        /// whether to tap something (2026-12-28).</para>
        ///
        /// <para>A pack a crash left reserved but unfinished is resumed first, even when the shelf
        /// shows none left: its reservation already spent the pack, so the shelf count alone would
        /// strand it.</para>
        /// </summary>
        public async Task<IReadOnlyList<PackOpenOutcome>> OpenManyAsync(
            Account account, BoosterPack pack, int count, CancellationToken ct = default)
        {
            if (account == null) throw new ArgumentNullException(nameof(account));
            if (pack == null) throw new ArgumentNullException(nameof(pack));
            if (count < 1 || count > MaxBatchCount)
                throw new ArgumentOutOfRangeException(nameof(count),
                    $"Pack batch count must be between 1 and {MaxBatchCount}.");
            EconomyAccountPolicy.RequireDurable(account);

            await using IAsyncDisposable gate =
                await _ledger.AcquirePlayerMutationLockAsync(account.PlayerId, ct).ConfigureAwait(false);

            // One read answers the shelf, the open count and (below) ownership and pity. The balances
            // are the same signed sums BalanceAsync would answer, and the lock keeps them current.
            IReadOnlyList<EntitlementGrant> history =
                await _ledger.HistoryAsync(account.PlayerId, ct).ConfigureAwait(false);
            long owned = SumQty(history, pack.Id);
            long completed = Math.Max(0, SumQty(history, OpenedItemPrefix + pack.Id));

            int unfinished = 0;
            while (unfinished < count)
            {
                string instanceId = MintedInstanceId(account.PlayerId, pack.Id, completed + unfinished);
                if (!Contains(history, TxnPrefix + instanceId + ReservationSuffix + ":0") ||
                    Contains(history, TxnPrefix + instanceId))
                    break;
                unfinished++;
            }

            long openable = Math.Max(0, owned) + unfinished;
            if (openable <= 0) return Array.Empty<PackOpenOutcome>();

            int openCount = (int)Math.Min(openable, count);
            var instanceIds = new string[openCount];
            for (int i = 0; i < openCount; i++)
                instanceIds[i] = MintedInstanceId(account.PlayerId, pack.Id, completed + i);
            return await OpenLockedAsync(account.PlayerId, pack, instanceIds, history, ct)
                .ConfigureAwait(false);
        }

        private static string MintedInstanceId(string playerId, string packId, long index)
            => OpenInstancePrefix + playerId + ":" + packId + ":" + index.ToString(CultureInfo.InvariantCulture);

        /// <summary>
        /// Open these instances, in order, from a <paramref name="history"/> read under the lock. The
        /// write order the type remarks describe still holds, across the whole list at once: every
        /// reservation is durable before any card row, and every card row before its completion
        /// marker (the ledgers write the card rows as one statement, so a pack's rows land together).
        /// </summary>
        private async Task<IReadOnlyList<PackOpenOutcome>> OpenLockedAsync(
            string playerId, BoosterPack pack, IReadOnlyList<string> instanceIds,
            IReadOnlyList<EntitlementGrant> history, CancellationToken ct)
        {
            var outcomes = new PackOpenOutcome[instanceIds.Count];
            PackPityState pity = _pity is LedgerPackPityStore ledgerPity && ledgerPity.ReadsFrom(_ledger)
                ? ledgerPity.Project(history, pack.Id)
                : await _pity.LoadAsync(playerId, pack.Id, ct).ConfigureAwait(false);

            // Already fully granted? The completion row is written last, so its presence is the only
            // honest "this pack is finished" signal.
            var toOpen = new List<int>(instanceIds.Count);
            for (int i = 0; i < instanceIds.Count; i++)
            {
                string instanceTxnPrefix = TxnPrefix + instanceIds[i] + ":";
                if (Contains(history, TxnPrefix + instanceIds[i]))
                    outcomes[i] = new PackOpenOutcome(PackOpenStatus.AlreadyOpened, pack.Id, instanceIds[i],
                        ReconstructAwards(history, instanceTxnPrefix, pack.CardCount), pity);
                else
                    toOpen.Add(i);
            }
            if (toOpen.Count == 0) return outcomes;

            var now = DateTimeOffset.FromUnixTimeMilliseconds(_time.NowMs);

            // 1 — reserve every pack in one call. A replayed reservation (a crash after it) comes back
            //     a duplicate and costs nothing; a refusal commits none of them.
            var reservations = new List<EntitlementBatch>(toOpen.Count);
            foreach (int i in toOpen)
                reservations.Add(new EntitlementBatch(
                    playerId,
                    TxnPrefix + instanceIds[i] + ReservationSuffix,
                    new[] { new EntitlementDelta(pack.Id, -1, GrantSource) },
                    new EntitlementBalanceRequirement(pack.Id, 1),
                    now));
            EntitlementBatchResult reserved =
                await _ledger.ApplyBatchesAsync(reservations, ct).ConfigureAwait(false);
            if (reserved.Conflict)
                throw new InvalidOperationException(
                    "The pack instance id is already bound to a different entitlement reservation.");
            if (reserved.InsufficientBalance)
                throw new InvalidOperationException(
                    "The player does not own an unopened entitlement for this pack.");

            // 2 — ownership as of BEFORE these instances — see the type remarks. Excluding their own
            //     rows is what makes a half-written open re-roll identically instead of drifting. Each
            //     pack then sees the cards the packs before it in this stack gave, exactly as it did
            //     when each pack read the history the previous one had just written.
            var excluded = new List<string>(toOpen.Count);
            foreach (int i in toOpen) excluded.Add(TxnPrefix + instanceIds[i] + ":");
            Dictionary<int, int> counts = ProjectOwnership(history, excluded);

            ulong seed = await _seeds.SeedAsync(playerId, pack.Id, ct).ConfigureAwait(false);
            var pool = pack.Pool(_cards);
            var rows = new List<EntitlementGrant>(toOpen.Count * (pack.CardCount + 2));

            foreach (int i in toOpen)
            {
                string instanceTxnPrefix = TxnPrefix + instanceIds[i] + ":";
                int packIndex = pity.PacksOpened;
                var result = BoosterPackOpener.Open(pack, pool, new OwnedCardCounts(counts), pity, seed, packIndex);

                // 3a — record the seed and pack index so a disputed open can be re-rolled from the
                //      ledger. Listed before the slot rows so it is present whenever any slot is.
                //
                //      BOTH VALUES GO IN `source`, and the qty is a plain 1 — see SeedSourcePrefix for
                //      what putting a 64-bit seed in a summed column did to a live account.
                rows.Add(new EntitlementGrant(
                    playerId,
                    SeedItemPrefix + pack.Id,
                    SeedRowQty,
                    SeedSourcePrefix + packIndex.ToString(CultureInfo.InvariantCulture)
                        + ":" + seed.ToString(CultureInfo.InvariantCulture),
                    instanceTxnPrefix + "seed",
                    now));

                // 3b — the slots. Each carries its own derived key, so a partial write resumes cleanly.
                for (int slot = 0; slot < result.Awards.Count; slot++)
                {
                    var award = result.Awards[slot];
                    rows.Add(new EntitlementGrant(playerId, CardItemPrefix + award.CardId, 1,
                                                  GrantSource, instanceTxnPrefix + slot, now));
                    counts[award.CardId] = (counts.TryGetValue(award.CardId, out int n) ? n : 0) + 1;
                }

                // 5 — the completion marker, after every slot. The pack itself was atomically reserved
                //     above, so this row is an audit/replay marker rather than another debit.
                rows.Add(new EntitlementGrant(
                    playerId, OpenedItemPrefix + pack.Id, 1, GrantSource, TxnPrefix + instanceIds[i], now));

                outcomes[i] = new PackOpenOutcome(PackOpenStatus.Opened, pack.Id, instanceIds[i],
                                                  result.Awards, result.PityAfter);
                pity = result.PityAfter;
            }

            // 3–5 for every pack, in one write.
            await _ledger.GrantManyAsync(rows, ct).ConfigureAwait(false);

            // 6 — advance the clocks. The production store derives them from the completion rows just
            //     written, so this is a no-op there; a cursor store takes the stack's final state.
            await _pity.SaveAsync(playerId, pack.Id, pity, ct).ConfigureAwait(false);

            return outcomes;
        }

        // ── ledger projections ───────────────────────────────────────────────────────────────

        /// <summary>
        /// Copies of each card the player holds, from the signed sum of their <c>card:</c> grants —
        /// the same projection rule the ledger uses for any balance (a refund is a negative grant).
        /// Rows under any of <paramref name="excludeTxnPrefixes"/> are ignored; see the type remarks.
        /// </summary>
        private static Dictionary<int, int> ProjectOwnership(IReadOnlyList<EntitlementGrant> history,
                                                             IReadOnlyList<string> excludeTxnPrefixes)
        {
            var counts = new Dictionary<int, int>();
            for (int i = 0; i < history.Count; i++)
            {
                var row = history[i];
                if (row.Item == null || !row.Item.StartsWith(CardItemPrefix, StringComparison.Ordinal)) continue;
                if (row.ExternalTxnId != null && StartsWithAny(row.ExternalTxnId, excludeTxnPrefixes)) continue;

                // The ledger item is "card:<number>". A row whose suffix is not a number is a
                // pre-migration grant carrying a handle; it is SKIPPED rather than guessed at, so a
                // stale row cannot silently award a different card than it recorded.
                if (!int.TryParse(row.Item.Substring(CardItemPrefix.Length), out int cardId)) continue;
                counts[cardId] = (counts.TryGetValue(cardId, out int n) ? n : 0) + (int)row.Qty;
            }
            return counts;
        }

        private static bool StartsWithAny(string value, IReadOnlyList<string> prefixes)
        {
            for (int i = 0; i < prefixes.Count; i++)
                if (value.StartsWith(prefixes[i], StringComparison.Ordinal)) return true;
            return false;
        }

        private static long SumQty(IReadOnlyList<EntitlementGrant> history, string item)
        {
            long sum = 0;
            for (int i = 0; i < history.Count; i++)
                if (history[i].Item == item) sum += history[i].Qty;
            return sum;
        }

        /// <summary>
        /// Rebuild an already-granted pack's awards from its ledger rows, in slot order. Rarity comes
        /// from the card database rather than the ledger — the ledger records what a player owns, and a
        /// card's rarity is the card's, not the grant's.
        /// </summary>
        private IReadOnlyList<PackSlotAward> ReconstructAwards(IReadOnlyList<EntitlementGrant> history,
                                                               string instanceTxnPrefix, int cardCount)
        {
            var bySlot = new Dictionary<int, EntitlementGrant>();
            for (int i = 0; i < history.Count; i++)
            {
                var row = history[i];
                if (row.ExternalTxnId == null || !row.ExternalTxnId.StartsWith(instanceTxnPrefix, StringComparison.Ordinal)) continue;
                if (!int.TryParse(row.ExternalTxnId.Substring(instanceTxnPrefix.Length), out int slot)) continue;
                bySlot[slot] = row;
            }

            var awards = new List<PackSlotAward>(cardCount);
            for (int slot = 0; slot < cardCount; slot++)
            {
                if (!bySlot.TryGetValue(slot, out var row)) continue;

                // Every slot is a card row since the no-auto-sharding ruling (Sam, 2026-08-12), so there
                // is no shard-row arm here and no card id to recover out of a grant's source string.
                if (row.Item != null && row.Item.StartsWith(CardItemPrefix, StringComparison.Ordinal))
                {
                    if (!int.TryParse(row.Item.Substring(CardItemPrefix.Length), out int cardId)) continue;
                    awards.Add(new PackSlotAward(cardId, RarityOf(cardId), PackUpgrade.None));
                }
            }
            return awards;
        }

        private Rarity RarityOf(int cardId)
            => cardId > 0 && _cards.TryGet(cardId, out CardDefinition def) ? def.Rarity : Rarity.COMMON;

        // DupeSource / DupeCardIdFromSource lived here to attribute a shard row to the card that
        // dissolved into it. A pack no longer dissolves anything (Sam, 2026-08-12), so a pack open writes
        // exactly one row shape — a card grant — and the card id is in the row's item.

        private static bool Contains(IReadOnlyList<EntitlementGrant> history, string txnId)
        {
            for (int i = 0; i < history.Count; i++)
                if (history[i].ExternalTxnId == txnId) return true;
            return false;
        }

    }
}
