using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Kingdom.Net.Server.Accounts
{
    /// <summary>
    /// The append-only entitlement ledger (EF-072) — where "what a player owns" is recorded, keyed on
    /// <c>player_id</c> rather than on any store. A purchase made on one platform is therefore visible
    /// to a build on another <b>by construction</b>. It is decision-free: the vendor decision binds an
    /// implementation, not a rewrite.
    ///
    /// <para>Two implementations share this contract and one test suite — an in-memory one for tests and
    /// dev, and a Postgres one modelled on <c>TelemetryDrain</c> for production — and both derive
    /// idempotency from the same natural key.</para>
    ///
    /// <para><b>Append-only. Balance is a projection.</b> There is no update and no delete. A refund is a
    /// negative grant; the current balance of an item is the signed sum of every grant for it.</para>
    /// </summary>
    public interface IEntitlementLedger
    {
        /// <summary>
        /// Append a grant, idempotently on <see cref="EntitlementGrant.ExternalTxnId"/>. A replay of a
        /// transaction id already in the ledger writes nothing and returns
        /// <see cref="GrantOutcome.Duplicate"/> — a replayed receipt grants exactly once.
        /// </summary>
        /// <exception cref="ArgumentException">
        /// The grant's <see cref="EntitlementGrant.ExternalTxnId"/> is empty — the idempotency key is
        /// mandatory.
        /// </exception>
        Task<GrantResult> GrantAsync(EntitlementGrant grant, CancellationToken ct = default);

        /// <summary>
        /// Evaluate an optional balance requirement and append every batch delta atomically. A replay
        /// of the same batch is a no-op; a reused transaction id bound to different deltas is a
        /// conflict. No implementation may expose a partially applied batch.
        /// </summary>
        Task<EntitlementBatchResult> ApplyBatchAsync(EntitlementBatch batch, CancellationToken ct = default);

        /// <summary>
        /// Append many grants, each idempotent on its own <see cref="EntitlementGrant.ExternalTxnId"/>
        /// exactly as <see cref="GrantAsync"/> is, and return how many were new. The two ledgers write
        /// the whole list as ONE statement, so it lands all at once or not at all and costs one round
        /// trip however long it is.
        ///
        /// <para><b>This default is a plain loop over <see cref="GrantAsync"/></b> — correct, but one
        /// round trip per row and not atomic. It exists so a test double that wraps a ledger keeps
        /// compiling and keeps seeing each row go through its own <see cref="GrantAsync"/> (that is
        /// how the pack-open crash fixture stops a write partway). Production ledgers override it.</para>
        /// </summary>
        async Task<int> GrantManyAsync(IReadOnlyList<EntitlementGrant> grants, CancellationToken ct = default)
        {
            if (grants == null) throw new ArgumentNullException(nameof(grants));
            int applied = 0;
            for (int i = 0; i < grants.Count; i++)
                if ((await GrantAsync(grants[i], ct).ConfigureAwait(false)).Outcome == GrantOutcome.Applied)
                    applied++;
            return applied;
        }

        /// <summary>
        /// Apply several batches for ONE player as a single unit. Each batch is judged as
        /// <see cref="ApplyBatchAsync"/> would judge it, in list order, against the balances the
        /// batches before it leave behind (two batches that each need one pack need two packs).
        ///
        /// <para>If every batch is new or an exact replay, the new ones commit together and the answer
        /// is <see cref="EntitlementBatchOutcome.Applied"/> (<see cref="EntitlementBatchOutcome.Duplicate"/>
        /// when all of them were replays). If any batch is a <see cref="EntitlementBatchOutcome.Conflict"/>
        /// or <see cref="EntitlementBatchOutcome.InsufficientBalance"/>, the answer is that outcome and
        /// <b>nothing</b> commits in the two ledgers, which override this.</para>
        ///
        /// <para><b>This default applies the batches one by one</b> and stops at the first refusal, so
        /// the batches before it stay applied. It is atomic per batch only, which is the posture a
        /// caller looping <see cref="ApplyBatchAsync"/> had anyway. Production ledgers override it.</para>
        /// </summary>
        async Task<EntitlementBatchResult> ApplyBatchesAsync(
            IReadOnlyList<EntitlementBatch> batches, CancellationToken ct = default)
        {
            if (batches == null) throw new ArgumentNullException(nameof(batches));
            bool anyApplied = false;
            for (int i = 0; i < batches.Count; i++)
            {
                EntitlementBatchResult result = await ApplyBatchAsync(batches[i], ct).ConfigureAwait(false);
                if (result.Applied) anyApplied = true;
                else if (!result.Duplicate) return result;
            }
            return new EntitlementBatchResult(anyApplied
                ? EntitlementBatchOutcome.Applied
                : EntitlementBatchOutcome.Duplicate);
        }

        /// <summary>
        /// Hold an exclusive per-player gate across a workflow that spans multiple ledger calls or
        /// another store. The Postgres adapter binds this to a session advisory lock, so the scope is
        /// process-independent and is released if the owning connection/process dies.
        /// </summary>
        Task<IAsyncDisposable> AcquirePlayerMutationLockAsync(
            string playerId,
            CancellationToken ct = default);

        /// <summary>The net quantity of one item a player holds — the signed sum of its grants (0 if none).</summary>
        Task<long> BalanceAsync(string playerId, string item, CancellationToken ct = default);

        /// <summary>The net quantity of every item the player has any grant for.</summary>
        Task<IReadOnlyDictionary<string, long>> BalancesAsync(string playerId, CancellationToken ct = default);

        /// <summary>The player's grants in append order — the audit / reconciliation view.</summary>
        Task<IReadOnlyList<EntitlementGrant>> HistoryAsync(string playerId, CancellationToken ct = default);

        /// <summary>The grant written under this exact <see cref="EntitlementGrant.ExternalTxnId"/>, or
        /// null. A store refund names only the store's order, so this is how it finds whose it was.</summary>
        Task<EntitlementGrant?> FindAsync(string externalTxnId, CancellationToken ct = default);
    }

    /// <summary>
    /// The in-memory ledger — the default for tests and single-box dev. Same contract, same idempotency
    /// semantics as the Postgres store; it just holds the append-only log in a list and the seen
    /// transaction ids in a set. Thread-safe under a single lock (the seam may be shared across match
    /// pumps).
    /// </summary>
    public sealed class InMemoryEntitlementLedger : IEntitlementLedger
    {
        private readonly object _lock = new object();
        private readonly List<EntitlementGrant> _log = new List<EntitlementGrant>();
        private readonly HashSet<string> _txnIds = new HashSet<string>(StringComparer.Ordinal);
        private readonly object _mutationLock = new object();
        private readonly Dictionary<string, SemaphoreSlim> _playerMutationLocks =
            new Dictionary<string, SemaphoreSlim>(StringComparer.Ordinal);

        public Task<GrantResult> GrantAsync(EntitlementGrant grant, CancellationToken ct = default)
        {
            if (string.IsNullOrEmpty(grant.ExternalTxnId))
                throw new ArgumentException(
                    "A grant must carry a non-empty external transaction id; it is the idempotency key.",
                    nameof(grant));

            lock (_lock)
            {
                if (!_txnIds.Add(grant.ExternalTxnId))
                    return Task.FromResult(new GrantResult(GrantOutcome.Duplicate));
                _log.Add(grant);
                return Task.FromResult(new GrantResult(GrantOutcome.Applied));
            }
        }

        public Task<EntitlementBatchResult> ApplyBatchAsync(EntitlementBatch batch, CancellationToken ct = default)
        {
            if (batch == null) throw new ArgumentNullException(nameof(batch));

            lock (_lock)
            {
                var expected = new List<EntitlementGrant>(batch.Deltas.Count);
                var existing = new List<EntitlementGrant>();
                for (int i = 0; i < batch.Deltas.Count; i++)
                {
                    EntitlementGrant wanted = batch.GrantAt(i);
                    expected.Add(wanted);
                    if (!_txnIds.Contains(wanted.ExternalTxnId)) continue;
                    for (int row = 0; row < _log.Count; row++)
                    {
                        if (_log[row].ExternalTxnId == wanted.ExternalTxnId)
                        {
                            existing.Add(_log[row]);
                            break;
                        }
                    }
                }

                if (existing.Count > 0)
                    return Task.FromResult(new EntitlementBatchResult(
                        SameRows(expected, existing)
                            ? EntitlementBatchOutcome.Duplicate
                            : EntitlementBatchOutcome.Conflict));

                if (batch.Requirement != null)
                {
                    long balance = 0;
                    foreach (EntitlementGrant grant in _log)
                    {
                        if (grant.PlayerId == batch.PlayerId && grant.Item == batch.Requirement.Item)
                            balance += grant.Qty;
                    }
                    if (balance < batch.Requirement.Minimum)
                        return Task.FromResult(new EntitlementBatchResult(EntitlementBatchOutcome.InsufficientBalance));
                }

                for (int i = 0; i < batch.Deltas.Count; i++)
                {
                    EntitlementGrant grant = batch.GrantAt(i);
                    _txnIds.Add(grant.ExternalTxnId);
                    _log.Add(grant);
                }
                return Task.FromResult(new EntitlementBatchResult(EntitlementBatchOutcome.Applied));
            }
        }

        public Task<int> GrantManyAsync(IReadOnlyList<EntitlementGrant> grants, CancellationToken ct = default)
        {
            if (grants == null) throw new ArgumentNullException(nameof(grants));
            for (int i = 0; i < grants.Count; i++)
                if (string.IsNullOrEmpty(grants[i].ExternalTxnId))
                    throw new ArgumentException(
                        "A grant must carry a non-empty external transaction id; it is the idempotency key.",
                        nameof(grants));

            lock (_lock)
            {
                int applied = 0;
                for (int i = 0; i < grants.Count; i++)
                {
                    if (!_txnIds.Add(grants[i].ExternalTxnId)) continue;
                    _log.Add(grants[i]);
                    applied++;
                }
                return Task.FromResult(applied);
            }
        }

        public Task<EntitlementBatchResult> ApplyBatchesAsync(
            IReadOnlyList<EntitlementBatch> batches, CancellationToken ct = default)
        {
            if (batches == null) throw new ArgumentNullException(nameof(batches));
            for (int b = 0; b < batches.Count; b++)
            {
                if (batches[b] == null) throw new ArgumentNullException(nameof(batches));
                if (batches[b].PlayerId != batches[0].PlayerId)
                    throw new ArgumentException("Every batch in one call must be for the same player.", nameof(batches));
            }

            lock (_lock)
            {
                var fresh = new List<EntitlementBatch>(batches.Count);
                for (int b = 0; b < batches.Count; b++)
                {
                    EntitlementBatch batch = batches[b];
                    var expected = new List<EntitlementGrant>(batch.Deltas.Count);
                    var existing = new List<EntitlementGrant>();
                    for (int i = 0; i < batch.Deltas.Count; i++)
                    {
                        EntitlementGrant wanted = batch.GrantAt(i);
                        expected.Add(wanted);
                        if (!_txnIds.Contains(wanted.ExternalTxnId)) continue;
                        EntitlementGrant? found = _log.FirstOrDefault(g => g.ExternalTxnId == wanted.ExternalTxnId);
                        if (found != null) existing.Add(found);
                    }
                    if (existing.Count == 0) { fresh.Add(batch); continue; }
                    if (!SameRows(expected, existing))
                        return Task.FromResult(new EntitlementBatchResult(EntitlementBatchOutcome.Conflict));
                }

                // Judge each new batch against the balance the new batches before it leave behind.
                var pending = new Dictionary<string, long>(StringComparer.Ordinal);
                for (int b = 0; b < fresh.Count; b++)
                {
                    EntitlementBatch batch = fresh[b];
                    if (batch.Requirement != null)
                    {
                        string item = batch.Requirement.Item;
                        long balance = pending.TryGetValue(item, out long moved) ? moved : 0;
                        foreach (EntitlementGrant grant in _log)
                            if (grant.PlayerId == batch.PlayerId && grant.Item == item)
                                balance += grant.Qty;
                        if (balance < batch.Requirement.Minimum)
                            return Task.FromResult(new EntitlementBatchResult(EntitlementBatchOutcome.InsufficientBalance));
                    }
                    foreach (EntitlementDelta delta in batch.Deltas)
                        pending[delta.Item] = (pending.TryGetValue(delta.Item, out long sum) ? sum : 0) + delta.Qty;
                }

                for (int b = 0; b < fresh.Count; b++)
                    for (int i = 0; i < fresh[b].Deltas.Count; i++)
                    {
                        EntitlementGrant grant = fresh[b].GrantAt(i);
                        _txnIds.Add(grant.ExternalTxnId);
                        _log.Add(grant);
                    }
                return Task.FromResult(new EntitlementBatchResult(fresh.Count > 0
                    ? EntitlementBatchOutcome.Applied
                    : EntitlementBatchOutcome.Duplicate));
            }
        }

        public async Task<IAsyncDisposable> AcquirePlayerMutationLockAsync(
            string playerId,
            CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(playerId))
                throw new ArgumentException("Player id is required.", nameof(playerId));

            SemaphoreSlim gate;
            lock (_mutationLock)
            {
                if (!_playerMutationLocks.TryGetValue(playerId, out gate!))
                    _playerMutationLocks[playerId] = gate = new SemaphoreSlim(1, 1);
            }
            await gate.WaitAsync(ct).ConfigureAwait(false);
            return new SemaphoreLease(gate);
        }

        private sealed class SemaphoreLease : IAsyncDisposable
        {
            private SemaphoreSlim? _gate;

            public SemaphoreLease(SemaphoreSlim gate) => _gate = gate;

            public ValueTask DisposeAsync()
            {
                Interlocked.Exchange(ref _gate, null)?.Release();
                return ValueTask.CompletedTask;
            }
        }

        private static bool SameRows(
            IReadOnlyList<EntitlementGrant> expected,
            IReadOnlyList<EntitlementGrant> actual)
        {
            if (expected.Count != actual.Count) return false;
            for (int i = 0; i < expected.Count; i++)
            {
                EntitlementGrant wanted = expected[i];
                EntitlementGrant? found = null;
                for (int row = 0; row < actual.Count; row++)
                    if (actual[row].ExternalTxnId == wanted.ExternalTxnId) found = actual[row];
                if (found == null || found.PlayerId != wanted.PlayerId || found.Item != wanted.Item ||
                    found.Qty != wanted.Qty || found.Source != wanted.Source)
                    return false;
            }
            return true;
        }

        public Task<long> BalanceAsync(string playerId, string item, CancellationToken ct = default)
        {
            lock (_lock)
            {
                long sum = 0;
                foreach (var g in _log)
                    if (g.PlayerId == playerId && g.Item == item)
                        sum += g.Qty;
                return Task.FromResult(sum);
            }
        }

        public Task<IReadOnlyDictionary<string, long>> BalancesAsync(string playerId, CancellationToken ct = default)
        {
            lock (_lock)
            {
                var acc = new Dictionary<string, long>(StringComparer.Ordinal);
                foreach (var g in _log)
                    if (g.PlayerId == playerId)
                        acc[g.Item] = (acc.TryGetValue(g.Item, out long v) ? v : 0) + g.Qty;
                return Task.FromResult((IReadOnlyDictionary<string, long>)acc);
            }
        }

        public Task<IReadOnlyList<EntitlementGrant>> HistoryAsync(string playerId, CancellationToken ct = default)
        {
            lock (_lock)
            {
                var rows = _log.Where(g => g.PlayerId == playerId).ToList();
                return Task.FromResult((IReadOnlyList<EntitlementGrant>)rows);
            }
        }

        public Task<EntitlementGrant?> FindAsync(string externalTxnId, CancellationToken ct = default)
        {
            lock (_lock)
            {
                return Task.FromResult(_log.FirstOrDefault(g => g.ExternalTxnId == externalTxnId));
            }
        }
    }
}
