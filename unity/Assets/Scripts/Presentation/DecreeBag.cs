using System;

namespace Kingdom.Presentation
{
    /// <summary>
    /// The draw order over a pool of rotating lines (whimsy rule 3, Kingdom#6): every line once per
    /// pass, a fresh order each pass, and never the same line twice in a row, not even across the
    /// seam between one pass and the next. Pure, so the .NET tests compile it; <c>RoyalDecrees</c>
    /// is the Unity side.
    /// </summary>
    public sealed class DecreeBag
    {
        private readonly Random _random;
        private int[] _order = new int[0];
        private int _next;
        private int _last = -1;

        public DecreeBag(Random random) => _random = random;

        /// <summary>
        /// The next index into a pool of <paramref name="count"/> lines, or -1 for an empty pool. A
        /// count that differs from the last call starts a new pass: a language switch swaps the pool.
        /// </summary>
        public int Next(int count)
        {
            if (count <= 0) return -1;
            if (_order.Length != count)
            {
                _order = new int[count];
                _next = count;
                if (_last >= count) _last = -1;
            }
            if (_next >= count) Refill();
            _last = _order[_next++];
            return _last;
        }

        private void Refill()
        {
            int n = _order.Length;
            for (int i = 0; i < n; i++) _order[i] = i;
            for (int i = n - 1; i > 0; i--)
            {
                int j = _random.Next(i + 1);
                (_order[i], _order[j]) = (_order[j], _order[i]);
            }
            // The seam: a pass may not open on the line the last one closed on.
            if (n > 1 && _order[0] == _last)
                (_order[0], _order[n - 1]) = (_order[n - 1], _order[0]);
            _next = 0;
        }
    }
}
