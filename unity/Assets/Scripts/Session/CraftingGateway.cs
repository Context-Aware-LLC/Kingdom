using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Kingdom.Net.Client.Collection;

namespace Kingdom.Session
{
    public static class CraftingGateway
    {
        private static HttpCraftingGateway Create(int timeoutSeconds = 30)
            => new HttpCraftingGateway(CollectionGateway.BaseUrl, new UnityWebRequestAuthHttp(timeoutSeconds));

        /// <summary>
        /// The bulk Reduce writes a row per card in one transaction, so a whole collection's spares
        /// take longer than one craft; and giving up on it is never free, because the phone then
        /// cannot tell whether the cards went. A slow phone network gets the extra wait.
        /// </summary>
        private const int SparesTimeoutSeconds = 60;

        public static Task<CraftingReply> ReadAsync(int cardId, string accessToken, CancellationToken ct = default)
            => Create().ReadAsync(cardId, accessToken, ct);

        public static Task<CraftingReply> RenderAsync(int cardId, string accessToken, CancellationToken ct = default)
            => Create().RenderAsync(cardId, accessToken, ct);

        public static Task<CraftingReply> ReduceAsync(int cardId, int count, string accessToken, CancellationToken ct = default)
            => Create().ReduceAsync(cardId, count, accessToken, ct);

        public static Task<ReduceSparesReply> ReduceSparesAsync(IReadOnlyDictionary<int, int> cards, string accessToken, CancellationToken ct = default)
            => Create(SparesTimeoutSeconds).ReduceSparesAsync(cards, accessToken, ct);
    }
}
