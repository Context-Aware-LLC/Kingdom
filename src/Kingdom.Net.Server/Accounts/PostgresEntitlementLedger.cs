using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Kingdom.Net.Server.Telemetry;
using Npgsql;
using NpgsqlTypes;

namespace Kingdom.Net.Server.Accounts
{
    /// <summary>
    /// The durable entitlement ledger (EF-072), modelled on <see cref="TelemetryDrain"/>: the same
    /// Npgsql handling, the same Supabase-URI normalization
    /// (<see cref="TelemetryDrain.NormalizeConnString"/>), and the same idempotency posture — a UNIQUE
    /// natural key plus <c>ON CONFLICT DO NOTHING</c>, so a replayed receipt inserts once and the
    /// balance moves exactly once.
    ///
    /// <para><b>Correctness lives in the <c>external_txn_id</c> primary key</b>, not in application
    /// logic: even two servers racing the same receipt insert once between them. <see cref="GrantAsync"/>
    /// reports which side of that race it was on via <see cref="GrantOutcome"/>.</para>
    ///
    /// <para>Reuses the drain's connection-string parser rather than duplicating that hand-rolled,
    /// unit-tested logic, so a generated Supabase password with unescaped <c>:</c>/<c>@</c> is handled
    /// identically here.</para>
    /// </summary>
    public sealed class PostgresEntitlementLedger : IEntitlementLedger
    {
        private readonly string _connString;

        /// <param name="rawConnString">A libpq URI (<c>postgresql://…</c>) or an Npgsql key-value string.</param>
        public PostgresEntitlementLedger(string rawConnString)
            => _connString = TelemetryDrain.NormalizeConnString(rawConnString);

        /// <summary>Apply the canonical DDL idempotently. Call once before use (mirrors the drain).</summary>
        public async Task EnsureSchemaAsync(CancellationToken ct = default)
        {
            await using var conn = new NpgsqlConnection(_connString);
            await conn.OpenAsync(ct);
            await using var cmd = new NpgsqlCommand(AccountsSchema.Ddl, conn);
            await cmd.ExecuteNonQueryAsync(ct);
        }

        public async Task<GrantResult> GrantAsync(EntitlementGrant grant, CancellationToken ct = default)
        {
            if (string.IsNullOrEmpty(grant.ExternalTxnId))
                throw new ArgumentException(
                    "A grant must carry a non-empty external transaction id; it is the idempotency key.",
                    nameof(grant));

            await using var conn = new NpgsqlConnection(_connString);
            await conn.OpenAsync(ct);
            await using var cmd = new NpgsqlCommand(
                "insert into entitlement_grant (external_txn_id, player_id, item, qty, source, created_at) " +
                "values ($1,$2,$3,$4,$5,$6) on conflict (external_txn_id) do nothing", conn);
            cmd.Parameters.Add(P(NpgsqlDbType.Text, grant.ExternalTxnId));
            cmd.Parameters.Add(P(NpgsqlDbType.Text, grant.PlayerId));
            cmd.Parameters.Add(P(NpgsqlDbType.Text, grant.Item));
            cmd.Parameters.Add(P(NpgsqlDbType.Bigint, grant.Qty));
            cmd.Parameters.Add(P(NpgsqlDbType.Text, grant.Source));
            cmd.Parameters.Add(P(NpgsqlDbType.TimestampTz, grant.CreatedAt.UtcDateTime));

            // ON CONFLICT DO NOTHING reports 1 row on insert, 0 on a conflicting replay.
            int rows = await cmd.ExecuteNonQueryAsync(ct);
            return new GrantResult(rows == 1 ? GrantOutcome.Applied : GrantOutcome.Duplicate);
        }

        public async Task<EntitlementBatchResult> ApplyBatchAsync(EntitlementBatch batch, CancellationToken ct = default)
        {
            if (batch == null) throw new ArgumentNullException(nameof(batch));

            await using var conn = new NpgsqlConnection(_connString);
            await conn.OpenAsync(ct);
            await using var tx = await conn.BeginTransactionAsync(ct);

            // Serialize both retries of one transaction id and distinct spends by one player. The
            // two keys are acquired in a stable order so concurrent purchases cannot deadlock.
            await AdvisoryLockAsync(conn, tx, "batch:" + batch.TransactionId, ct);
            await AdvisoryLockAsync(conn, tx, "player:" + batch.PlayerId, ct);

            var expected = new List<EntitlementGrant>(batch.Deltas.Count);
            for (int i = 0; i < batch.Deltas.Count; i++) expected.Add(batch.GrantAt(i));

            // ONE ROUND TRIP PER STATEMENT, NOT PER ROW. Every row of the batch travels as one array
            // parameter per column, so a batch costs the same handful of round trips whether it
            // holds two rows or three hundred. It used to send one INSERT per row, and a bulk
            // Reduce of a big collection (a row per card, ~200+) then ran past the phone's 30 s
            // wait: the player saw "Could not confirm the crafting result" and the transaction
            // rolled back when the request was abandoned (2026-12-27).
            var ids = new string[expected.Count];
            for (int i = 0; i < expected.Count; i++) ids[i] = expected[i].ExternalTxnId;

            var existing = new List<EntitlementGrant>();
            await using (var find = new NpgsqlCommand(
                "select player_id, item, qty, source, external_txn_id, created_at " +
                "from entitlement_grant where external_txn_id = any($1) " +
                "order by external_txn_id", conn, tx))
            {
                find.Parameters.Add(P(NpgsqlDbType.Array | NpgsqlDbType.Text, ids));
                await using var reader = await find.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                    existing.Add(new EntitlementGrant(
                        reader.GetString(0), reader.GetString(1), reader.GetInt64(2), reader.GetString(3),
                        reader.GetString(4),
                        new DateTimeOffset(DateTime.SpecifyKind(reader.GetDateTime(5), DateTimeKind.Utc))));
            }

            if (existing.Count > 0)
            {
                EntitlementBatchOutcome replayOutcome = SameRows(expected, existing)
                    ? EntitlementBatchOutcome.Duplicate
                    : EntitlementBatchOutcome.Conflict;
                await tx.RollbackAsync(ct);
                return new EntitlementBatchResult(replayOutcome);
            }

            if (batch.Requirement != null)
            {
                await using var balance = new NpgsqlCommand(
                    "select coalesce(sum(qty),0) from entitlement_grant where player_id=$1 and item=$2",
                    conn, tx);
                balance.Parameters.Add(P(NpgsqlDbType.Text, batch.PlayerId));
                balance.Parameters.Add(P(NpgsqlDbType.Text, batch.Requirement.Item));
                long current = Saturate(Convert.ToDecimal(await balance.ExecuteScalarAsync(ct)));
                if (current < batch.Requirement.Minimum)
                {
                    await tx.RollbackAsync(ct);
                    return new EntitlementBatchResult(EntitlementBatchOutcome.InsufficientBalance);
                }
            }

            var players = new string[expected.Count];
            var items = new string[expected.Count];
            var qtys = new long[expected.Count];
            var sources = new string[expected.Count];
            var createdAts = new DateTime[expected.Count];
            for (int i = 0; i < expected.Count; i++)
            {
                players[i] = expected[i].PlayerId;
                items[i] = expected[i].Item;
                qtys[i] = expected[i].Qty;
                sources[i] = expected[i].Source;
                createdAts[i] = expected[i].CreatedAt.UtcDateTime;
            }
            await using (var insert = new NpgsqlCommand(
                "insert into entitlement_grant (external_txn_id, player_id, item, qty, source, created_at) " +
                "select * from unnest($1::text[], $2::text[], $3::text[], $4::bigint[], $5::text[], $6::timestamptz[])",
                conn, tx))
            {
                insert.Parameters.Add(P(NpgsqlDbType.Array | NpgsqlDbType.Text, ids));
                insert.Parameters.Add(P(NpgsqlDbType.Array | NpgsqlDbType.Text, players));
                insert.Parameters.Add(P(NpgsqlDbType.Array | NpgsqlDbType.Text, items));
                insert.Parameters.Add(P(NpgsqlDbType.Array | NpgsqlDbType.Bigint, qtys));
                insert.Parameters.Add(P(NpgsqlDbType.Array | NpgsqlDbType.Text, sources));
                insert.Parameters.Add(P(NpgsqlDbType.Array | NpgsqlDbType.TimestampTz, createdAts));
                await insert.ExecuteNonQueryAsync(ct);
            }

            await tx.CommitAsync(ct);
            return new EntitlementBatchResult(EntitlementBatchOutcome.Applied);
        }

        /// <summary>
        /// Every row in ONE <c>insert … select from unnest(…) on conflict do nothing</c>: one round
        /// trip and one statement, so the list lands whole or not at all. A pack stack used to send
        /// each of its rows as its own insert (2026-12-28).
        /// </summary>
        public async Task<int> GrantManyAsync(IReadOnlyList<EntitlementGrant> grants, CancellationToken ct = default)
        {
            if (grants == null) throw new ArgumentNullException(nameof(grants));
            if (grants.Count == 0) return 0;
            for (int i = 0; i < grants.Count; i++)
                if (string.IsNullOrEmpty(grants[i].ExternalTxnId))
                    throw new ArgumentException(
                        "A grant must carry a non-empty external transaction id; it is the idempotency key.",
                        nameof(grants));

            await using var conn = new NpgsqlConnection(_connString);
            await conn.OpenAsync(ct);
            await using var insert = new NpgsqlCommand(
                "insert into entitlement_grant (external_txn_id, player_id, item, qty, source, created_at) " +
                "select * from unnest($1::text[], $2::text[], $3::text[], $4::bigint[], $5::text[], $6::timestamptz[]) " +
                "on conflict (external_txn_id) do nothing", conn);
            AddRowArrays(insert, grants);
            return await insert.ExecuteNonQueryAsync(ct);
        }

        /// <summary>
        /// The batches judged in order inside one transaction, with one statement per step rather
        /// than one per batch: every advisory lock, every existing-row lookup, every balance and
        /// every insert travels as arrays. Nothing commits unless every batch is new or a replay.
        /// </summary>
        public async Task<EntitlementBatchResult> ApplyBatchesAsync(
            IReadOnlyList<EntitlementBatch> batches, CancellationToken ct = default)
        {
            if (batches == null) throw new ArgumentNullException(nameof(batches));
            if (batches.Count == 0) return new EntitlementBatchResult(EntitlementBatchOutcome.Duplicate);
            string playerId = batches[0]?.PlayerId ?? throw new ArgumentNullException(nameof(batches));
            for (int b = 0; b < batches.Count; b++)
            {
                if (batches[b] == null) throw new ArgumentNullException(nameof(batches));
                if (batches[b].PlayerId != playerId)
                    throw new ArgumentException("Every batch in one call must be for the same player.", nameof(batches));
            }

            await using var conn = new NpgsqlConnection(_connString);
            await conn.OpenAsync(ct);
            await using var tx = await conn.BeginTransactionAsync(ct);

            // The same two keys ApplyBatchAsync takes, in the same order — every batch key first,
            // sorted, then the player — so this cannot deadlock against it or against itself.
            var batchKeys = new List<string>(batches.Count);
            for (int b = 0; b < batches.Count; b++) batchKeys.Add("batch:" + batches[b].TransactionId);
            batchKeys.Sort(StringComparer.Ordinal);
            await using (var locks = new NpgsqlCommand(
                "select pg_advisory_xact_lock(hashtextextended(k,0)) " +
                "from (select k from unnest($1::text[]) k order by k collate \"C\") s", conn, tx))
            {
                locks.Parameters.Add(P(NpgsqlDbType.Array | NpgsqlDbType.Text, batchKeys.ToArray()));
                await locks.ExecuteNonQueryAsync(ct);
            }
            await AdvisoryLockAsync(conn, tx, "player:" + playerId, ct);

            var expectedByBatch = new List<List<EntitlementGrant>>(batches.Count);
            var allIds = new List<string>();
            for (int b = 0; b < batches.Count; b++)
            {
                var expected = new List<EntitlementGrant>(batches[b].Deltas.Count);
                for (int i = 0; i < batches[b].Deltas.Count; i++)
                {
                    expected.Add(batches[b].GrantAt(i));
                    allIds.Add(expected[i].ExternalTxnId);
                }
                expectedByBatch.Add(expected);
            }

            var existingById = new Dictionary<string, EntitlementGrant>(StringComparer.Ordinal);
            await using (var find = new NpgsqlCommand(
                "select player_id, item, qty, source, external_txn_id, created_at " +
                "from entitlement_grant where external_txn_id = any($1)", conn, tx))
            {
                find.Parameters.Add(P(NpgsqlDbType.Array | NpgsqlDbType.Text, allIds.ToArray()));
                await using var reader = await find.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    var row = new EntitlementGrant(
                        reader.GetString(0), reader.GetString(1), reader.GetInt64(2), reader.GetString(3),
                        reader.GetString(4),
                        new DateTimeOffset(DateTime.SpecifyKind(reader.GetDateTime(5), DateTimeKind.Utc)));
                    existingById[row.ExternalTxnId] = row;
                }
            }

            var fresh = new List<int>(batches.Count);
            for (int b = 0; b < batches.Count; b++)
            {
                var existing = new List<EntitlementGrant>();
                foreach (EntitlementGrant wanted in expectedByBatch[b])
                    if (existingById.TryGetValue(wanted.ExternalTxnId, out EntitlementGrant? found))
                        existing.Add(found);
                if (existing.Count == 0) { fresh.Add(b); continue; }
                if (!SameRows(expectedByBatch[b], existing))
                {
                    await tx.RollbackAsync(ct);
                    return new EntitlementBatchResult(EntitlementBatchOutcome.Conflict);
                }
            }
            if (fresh.Count == 0)
            {
                await tx.RollbackAsync(ct);
                return new EntitlementBatchResult(EntitlementBatchOutcome.Duplicate);
            }

            var requiredItems = new List<string>();
            foreach (int b in fresh)
                if (batches[b].Requirement != null && !requiredItems.Contains(batches[b].Requirement!.Item))
                    requiredItems.Add(batches[b].Requirement!.Item);
            var balances = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (string item in requiredItems) balances[item] = 0;
            if (requiredItems.Count > 0)
            {
                await using var balance = new NpgsqlCommand(
                    "select item, coalesce(sum(qty),0) from entitlement_grant " +
                    "where player_id=$1 and item = any($2) group by item", conn, tx);
                balance.Parameters.Add(P(NpgsqlDbType.Text, playerId));
                balance.Parameters.Add(P(NpgsqlDbType.Array | NpgsqlDbType.Text, requiredItems.ToArray()));
                await using var reader = await balance.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                    balances[reader.GetString(0)] = Saturate(reader.GetFieldValue<decimal>(1));
            }

            // Judge each new batch against what the new batches before it leave behind.
            var rows = new List<EntitlementGrant>();
            foreach (int b in fresh)
            {
                EntitlementBatch batch = batches[b];
                if (batch.Requirement != null)
                {
                    if (balances[batch.Requirement.Item] < batch.Requirement.Minimum)
                    {
                        await tx.RollbackAsync(ct);
                        return new EntitlementBatchResult(EntitlementBatchOutcome.InsufficientBalance);
                    }
                }
                foreach (EntitlementDelta delta in batch.Deltas)
                    if (balances.TryGetValue(delta.Item, out long tracked))
                        balances[delta.Item] = tracked + delta.Qty;
                rows.AddRange(expectedByBatch[b]);
            }

            await using (var insert = new NpgsqlCommand(
                "insert into entitlement_grant (external_txn_id, player_id, item, qty, source, created_at) " +
                "select * from unnest($1::text[], $2::text[], $3::text[], $4::bigint[], $5::text[], $6::timestamptz[])",
                conn, tx))
            {
                AddRowArrays(insert, rows);
                await insert.ExecuteNonQueryAsync(ct);
            }

            await tx.CommitAsync(ct);
            return new EntitlementBatchResult(EntitlementBatchOutcome.Applied);
        }

        /// <summary>Bind rows as the six column arrays the <c>unnest</c> inserts above read.</summary>
        private static void AddRowArrays(NpgsqlCommand cmd, IReadOnlyList<EntitlementGrant> rows)
        {
            var ids = new string[rows.Count];
            var players = new string[rows.Count];
            var items = new string[rows.Count];
            var qtys = new long[rows.Count];
            var sources = new string[rows.Count];
            var createdAts = new DateTime[rows.Count];
            for (int i = 0; i < rows.Count; i++)
            {
                ids[i] = rows[i].ExternalTxnId;
                players[i] = rows[i].PlayerId;
                items[i] = rows[i].Item;
                qtys[i] = rows[i].Qty;
                sources[i] = rows[i].Source;
                createdAts[i] = rows[i].CreatedAt.UtcDateTime;
            }
            cmd.Parameters.Add(P(NpgsqlDbType.Array | NpgsqlDbType.Text, ids));
            cmd.Parameters.Add(P(NpgsqlDbType.Array | NpgsqlDbType.Text, players));
            cmd.Parameters.Add(P(NpgsqlDbType.Array | NpgsqlDbType.Text, items));
            cmd.Parameters.Add(P(NpgsqlDbType.Array | NpgsqlDbType.Bigint, qtys));
            cmd.Parameters.Add(P(NpgsqlDbType.Array | NpgsqlDbType.Text, sources));
            cmd.Parameters.Add(P(NpgsqlDbType.Array | NpgsqlDbType.TimestampTz, createdAts));
        }

        public async Task<IAsyncDisposable> AcquirePlayerMutationLockAsync(
            string playerId,
            CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(playerId))
                throw new ArgumentException("Player id is required.", nameof(playerId));

            var conn = new NpgsqlConnection(_connString);
            try
            {
                await conn.OpenAsync(ct);
                string key = "player_mutation:" + playerId;
                await using var cmd = new NpgsqlCommand(
                    "select pg_advisory_lock(hashtextextended($1,0))", conn);
                cmd.Parameters.Add(P(NpgsqlDbType.Text, key));
                await cmd.ExecuteNonQueryAsync(ct);
                return new PostgresPlayerMutationLock(conn, key);
            }
            catch
            {
                await conn.DisposeAsync();
                throw;
            }
        }

        public async Task<long> BalanceAsync(string playerId, string item, CancellationToken ct = default)
        {
            await using var conn = new NpgsqlConnection(_connString);
            await conn.OpenAsync(ct);
            await using var cmd = new NpgsqlCommand(
                "select coalesce(sum(qty),0) from entitlement_grant where player_id=$1 and item=$2", conn);
            cmd.Parameters.Add(P(NpgsqlDbType.Text, playerId));
            cmd.Parameters.Add(P(NpgsqlDbType.Text, item));
            object? result = await cmd.ExecuteScalarAsync(ct);
            return Saturate(Convert.ToDecimal(result));
        }

        public async Task<IReadOnlyDictionary<string, long>> BalancesAsync(string playerId, CancellationToken ct = default)
        {
            await using var conn = new NpgsqlConnection(_connString);
            await conn.OpenAsync(ct);
            await using var cmd = new NpgsqlCommand(
                "select item, sum(qty) from entitlement_grant where player_id=$1 group by item", conn);
            cmd.Parameters.Add(P(NpgsqlDbType.Text, playerId));

            var acc = new Dictionary<string, long>(StringComparer.Ordinal);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
                acc[r.GetString(0)] = Saturate(r.GetFieldValue<decimal>(1));
            return acc;
        }

        public async Task<IReadOnlyList<EntitlementGrant>> HistoryAsync(string playerId, CancellationToken ct = default)
        {
            await using var conn = new NpgsqlConnection(_connString);
            await conn.OpenAsync(ct);
            await using var cmd = new NpgsqlCommand(
                "select player_id, item, qty, source, external_txn_id, created_at from entitlement_grant " +
                "where player_id=$1 order by created_at, external_txn_id", conn);
            cmd.Parameters.Add(P(NpgsqlDbType.Text, playerId));

            var rows = new List<EntitlementGrant>();
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
                rows.Add(new EntitlementGrant(
                    r.GetString(0), r.GetString(1), r.GetInt64(2), r.GetString(3), r.GetString(4),
                    new DateTimeOffset(DateTime.SpecifyKind(r.GetDateTime(5), DateTimeKind.Utc))));
            return rows;
        }

        public async Task<EntitlementGrant?> FindAsync(string externalTxnId, CancellationToken ct = default)
        {
            await using var conn = new NpgsqlConnection(_connString);
            await conn.OpenAsync(ct);
            await using var cmd = new NpgsqlCommand(
                "select player_id, item, qty, source, external_txn_id, created_at from entitlement_grant " +
                "where external_txn_id=$1", conn);
            cmd.Parameters.Add(P(NpgsqlDbType.Text, externalTxnId));

            await using var r = await cmd.ExecuteReaderAsync(ct);
            if (!await r.ReadAsync(ct)) return null;
            return new EntitlementGrant(
                r.GetString(0), r.GetString(1), r.GetInt64(2), r.GetString(3), r.GetString(4),
                new DateTimeOffset(DateTime.SpecifyKind(r.GetDateTime(5), DateTimeKind.Utc)));
        }

        /// <summary>
        /// Clamp a <c>sum(qty)</c> into <see cref="long"/> instead of throwing.
        ///
        /// <para><b>Postgres answers <c>sum</c> of a <c>bigint</c> column as unbounded
        /// <c>numeric</c></b>, so the projection has a range the column does not, and
        /// <c>NpgsqlDataReader.GetInt64</c> throws <see cref="OverflowException"/> the moment one
        /// player's total leaves it. That throw travelled all the way out as a 500 on
        /// <c>GET /collection</c> and took the player's entire collection with it, permanently —
        /// every subsequent read hit the same rows (2026-09-04, live; the cause was a 64-bit pack
        /// seed written as a qty, fixed at its write site in
        /// <see cref="BoosterPackGrantService.SeedSourcePrefix"/>).</para>
        ///
        /// <para>Saturating is the right answer even though no legitimate balance can reach it: a
        /// balance that far out is already a ledger bug, and the choice is between one nonsensical
        /// number on one item and losing every other item the player owns. Same posture
        /// <see cref="LedgerOwnedCounts"/> takes on a row it cannot parse.</para>
        /// </summary>
        private static long Saturate(decimal sum)
        {
            if (sum > long.MaxValue) return long.MaxValue;
            if (sum < long.MinValue) return long.MinValue;
            return (long)sum;
        }

        private static NpgsqlParameter P(NpgsqlDbType type, object? value)
            => new NpgsqlParameter { NpgsqlDbType = type, Value = value ?? DBNull.Value };

        private static async Task AdvisoryLockAsync(
            NpgsqlConnection conn,
            NpgsqlTransaction tx,
            string key,
            CancellationToken ct)
        {
            await using var cmd = new NpgsqlCommand(
                "select pg_advisory_xact_lock(hashtextextended($1,0))", conn, tx);
            cmd.Parameters.Add(P(NpgsqlDbType.Text, key));
            await cmd.ExecuteNonQueryAsync(ct);
        }

        private static bool SameRows(
            IReadOnlyList<EntitlementGrant> expected,
            IReadOnlyList<EntitlementGrant> actual)
        {
            if (expected.Count != actual.Count) return false;
            var byId = new Dictionary<string, EntitlementGrant>(StringComparer.Ordinal);
            for (int i = 0; i < actual.Count; i++) byId[actual[i].ExternalTxnId] = actual[i];
            for (int i = 0; i < expected.Count; i++)
            {
                EntitlementGrant wanted = expected[i];
                if (!byId.TryGetValue(wanted.ExternalTxnId, out EntitlementGrant? found)) return false;
                if (found.PlayerId != wanted.PlayerId || found.Item != wanted.Item ||
                    found.Qty != wanted.Qty || found.Source != wanted.Source)
                    return false;
            }
            return true;
        }

        private sealed class PostgresPlayerMutationLock : IAsyncDisposable
        {
            private NpgsqlConnection? _conn;
            private readonly string _key;

            public PostgresPlayerMutationLock(NpgsqlConnection conn, string key)
            {
                _conn = conn;
                _key = key;
            }

            public async ValueTask DisposeAsync()
            {
                NpgsqlConnection? conn = Interlocked.Exchange(ref _conn, null);
                if (conn == null) return;

                try
                {
                    await using var cmd = new NpgsqlCommand(
                        "select pg_advisory_unlock(hashtextextended($1,0))", conn);
                    cmd.Parameters.Add(P(NpgsqlDbType.Text, _key));
                    await cmd.ExecuteNonQueryAsync();
                }
                finally
                {
                    await conn.DisposeAsync();
                }
            }
        }
    }
}
