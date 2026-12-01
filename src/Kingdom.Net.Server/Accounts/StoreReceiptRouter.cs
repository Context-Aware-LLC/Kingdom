using System;
using System.Threading;
using System.Threading.Tasks;

namespace Kingdom.Net.Server.Accounts
{
    /// <summary>
    /// Sends each receipt to the adapter for its store (<see cref="StoreReceipt.Provider"/>), so one
    /// <see cref="GemGrantService"/> grants Play and App Store purchases alike.
    ///
    /// <para><b>A store this server has no credential for is unavailable, not invalid.</b> Answering
    /// "rejected" would make the client drop a real purchase; unavailable keeps it pending, and the
    /// store redelivers it once the credential is set.</para>
    /// </summary>
    public sealed class StoreReceiptRouter : IStoreReceiptValidator, IStorePurchaseAcknowledger
    {
        private readonly IStoreReceiptValidator? _play;
        private readonly IStorePurchaseAcknowledger? _playAcknowledger;
        private readonly IStoreReceiptValidator? _appStore;

        public StoreReceiptRouter(IStoreReceiptValidator? play, IStorePurchaseAcknowledger? playAcknowledger,
                                  IStoreReceiptValidator? appStore)
        {
            _play = play;
            _playAcknowledger = playAcknowledger;
            _appStore = appStore;
        }

        /// <summary>Null when neither store is configured, which leaves <c>/shop/gems</c> off.</summary>
        public static StoreReceiptRouter? Create(PlayStoreReceiptValidator? play, AppStoreReceiptValidator? appStore)
            => play is null && appStore is null ? null : new StoreReceiptRouter(play, play, appStore);

        /// <summary>Every store <c>/shop/gems</c> accepts, configured or not.</summary>
        public static bool IsKnown(string? provider)
            => string.Equals(provider, PlayStoreReceiptValidator.Provider, StringComparison.Ordinal) ||
               string.Equals(provider, AppStoreReceiptValidator.Provider, StringComparison.Ordinal);

        public Task<StoreReceiptValidation> ValidateAsync(StoreReceipt receipt, CancellationToken ct = default)
        {
            IStoreReceiptValidator? validator = receipt?.Provider switch
            {
                PlayStoreReceiptValidator.Provider => _play,
                AppStoreReceiptValidator.Provider => _appStore,
                _ => null,
            };
            if (validator != null) return validator.ValidateAsync(receipt!, ct);
            if (!IsKnown(receipt?.Provider))
                return Task.FromResult(StoreReceiptValidation.Invalid("unknown_provider"));
            throw new StoreUnavailableException("No credential is configured for " + receipt!.Provider + ".");
        }

        /// <summary>Only Play takes a server-side acknowledgement. An App Store purchase is finished
        /// by the client, after the grant, and needs nothing from here.</summary>
        public Task AcknowledgeAsync(StoreReceipt receipt, CancellationToken ct = default)
            => receipt?.Provider == PlayStoreReceiptValidator.Provider && _playAcknowledger != null
                ? _playAcknowledger.AcknowledgeAsync(receipt, ct)
                : Task.CompletedTask;
    }
}
