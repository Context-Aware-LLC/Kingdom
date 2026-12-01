using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Kingdom.Net.Client.Auth;

namespace Kingdom.Net.Client.Shop
{
    /// <summary>A declined purchase is safe to try again; an uncertain response is not.</summary>
    /// <summary>Why a purchase did not go through, for the client to say in the player's language.</summary>
    public enum ShopDecline
    {
        /// <summary>The outcome is unknown: the purchase may have committed.</summary>
        Unknown,
        SignedOut,
        InsufficientFunds,
        /// <summary>The server refused it; <see cref="ShopPurchaseException.StatusCode"/> says how.</summary>
        Declined,
    }

    public sealed class ShopPurchaseException : Exception
    {
        public bool OutcomeUnknown { get; }
        public ShopDecline Decline { get; }
        /// <summary>The HTTP status behind <see cref="ShopDecline.Declined"/>, or 0.</summary>
        public int StatusCode { get; }

        /// <param name="message">English, for the log.</param>
        public ShopPurchaseException(string message, ShopDecline decline, int statusCode = 0) : base(message)
        {
            Decline = decline;
            OutcomeUnknown = decline == ShopDecline.Unknown;
            StatusCode = statusCode;
        }
    }

    /// <summary>Authenticated shop transport. The server owns prices, wallet and purchase outcomes.</summary>
    public sealed class HttpShopGateway : IShopGateway, IGemRedeemGateway
    {
        private readonly string _baseUrl;
        private readonly IAuthHttp _http;
        private readonly Func<Task<string>> _token;

        public HttpShopGateway(string baseUrl, IAuthHttp http, Func<Task<string>> token)
        {
            _baseUrl = (baseUrl ?? "").TrimEnd('/');
            _http = http ?? throw new ArgumentNullException(nameof(http));
            _token = token ?? throw new ArgumentNullException(nameof(token));
        }

        public async Task<ShopSnapshot> GetShopAsync(CancellationToken cancellationToken = default)
        {
            string token = await _token().ConfigureAwait(false);
            if (_baseUrl.Length == 0 || string.IsNullOrEmpty(token))
                throw new InvalidOperationException("The shop is not signed in or configured.");

            AuthHttpResponse response = await _http.GetAsync(_baseUrl + "/shop", Headers(token),
                cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccess || response.IsTransportFailure ||
                !TrySnapshot(response.Body, out ShopSnapshot? snapshot))
                throw new InvalidOperationException("The shop catalog is unavailable.");
            return snapshot!;
        }

        public async Task<PackPurchaseResult> PurchaseAsync(
            PackPurchaseRequest request, CancellationToken cancellationToken = default)
        {
            string token = await _token().ConfigureAwait(false);
            if (_baseUrl.Length == 0 || string.IsNullOrEmpty(token))
                throw new ShopPurchaseException("Sign in before buying a pack.", ShopDecline.SignedOut);

            string body = AuthJson.ObjectWithRaw(
                "\"quantity\":" + request.Quantity.ToString(System.Globalization.CultureInfo.InvariantCulture),
                AuthJson.Field("packId", request.PackId),
                AuthJson.Field("currency", request.Currency.ToString().ToLowerInvariant()),
                AuthJson.Field("requestId", request.RequestId));
            AuthHttpResponse response = await _http.PostJsonAsync(_baseUrl + "/shop/purchase", body,
                Headers(token), cancellationToken).ConfigureAwait(false);

            // Retrying this exact body is safe: the server derives one account-scoped ledger key
            // from requestId. Never generate a new requestId on a transport retry.
            if (response.IsTransportFailure && !cancellationToken.IsCancellationRequested)
                response = await _http.PostJsonAsync(_baseUrl + "/shop/purchase", body,
                    Headers(token), cancellationToken).ConfigureAwait(false);

            if (response.IsTransportFailure)
                throw new ShopPurchaseException("Purchase status is unknown.", ShopDecline.Unknown);
            if (response.StatusCode == 409)
            {
                bool insufficient = AuthJson.TryReadTopLevel(response.Body, out var declined) &&
                    AuthJson.TryString(declined, "status", out string reason) &&
                    reason.Equals("insufficientfunds", StringComparison.OrdinalIgnoreCase);
                throw insufficient
                    ? new ShopPurchaseException("Not enough currency for this pack.", ShopDecline.InsufficientFunds)
                    : new ShopPurchaseException("Purchase status uncertain. Check Card Vault.", ShopDecline.Unknown);
            }
            if (response.StatusCode == 401 || response.StatusCode == 400 ||
                response.StatusCode == 503)
                throw new ShopPurchaseException("The server declined the purchase (" +
                    response.StatusCode.ToString(CultureInfo.InvariantCulture) + ").",
                    ShopDecline.Declined, response.StatusCode);
            if (!response.IsSuccess)
                throw new ShopPurchaseException("Purchase status is unknown.", ShopDecline.Unknown);

            if (!AuthJson.TryReadTopLevel(response.Body, out var fields) ||
                !AuthJson.TryString(fields, "status", out string status) ||
                !(status.Equals("purchased", StringComparison.OrdinalIgnoreCase) ||
                  status.Equals("replayed", StringComparison.OrdinalIgnoreCase)) ||
                !AuthJson.TryString(fields, "packId", out string packId) ||
                !string.Equals(packId, request.PackId, StringComparison.Ordinal) ||
                !AuthJson.TryInt64(fields, "unopenedCount", out long unopened) || unopened < 0 ||
                !TrySnapshot(response.Body, out ShopSnapshot? snapshot))
                throw new ShopPurchaseException("Purchase succeeded but the receipt was unreadable.", ShopDecline.Unknown);

            return new PackPurchaseResult(snapshot!, packId, unopened);
        }

        public async Task<GemRedeemResult> RedeemGemsAsync(string provider, string productKey, string purchaseToken,
                                                           CancellationToken cancellationToken = default)
        {
            string token = await _token().ConfigureAwait(false);
            if (_baseUrl.Length == 0 || string.IsNullOrEmpty(token))
                return new GemRedeemResult(GemRedeemOutcome.Retry);

            string body = AuthJson.Object(
                AuthJson.Field("provider", provider ?? ""),
                AuthJson.Field("productId", productKey ?? ""),
                AuthJson.Field("purchaseToken", purchaseToken ?? ""));
            AuthHttpResponse response = await _http.PostJsonAsync(_baseUrl + "/shop/gems", body,
                Headers(token), cancellationToken).ConfigureAwait(false);

            if (response.IsTransportFailure) return new GemRedeemResult(GemRedeemOutcome.Retry);
            WalletBalances? wallet = TryWallet(response.Body, out WalletBalances w) ? w : (WalletBalances?)null;
            switch (response.StatusCode)
            {
                case 200: return new GemRedeemResult(GemRedeemOutcome.Granted, wallet);
                case 202: return new GemRedeemResult(GemRedeemOutcome.Pending, wallet);
                // 409 is an order id bound to another account; 422 a purchase the store disowns.
                case 409:
                case 422: return new GemRedeemResult(GemRedeemOutcome.Rejected, wallet);
                // Everything else, 400 and 401 included, says nothing about the purchase itself.
                default: return new GemRedeemResult(GemRedeemOutcome.Retry);
            }
        }

        private static bool TryWallet(string body, out WalletBalances wallet)
        {
            wallet = default;
            if (!AuthJson.TryReadNestedObject(body, "wallet", out var w) ||
                !AuthJson.TryInt64(w, "gold", out long gold) || gold < 0 ||
                !AuthJson.TryInt64(w, "gems", out long gems) ||
                !AuthJson.TryInt64(w, "shards", out long shards) || shards < 0) return false;
            wallet = new WalletBalances(gold, gems, shards);
            return true;
        }

        private static List<KeyValuePair<string, string>> Headers(string token)
            => new List<KeyValuePair<string, string>>
            {
                new KeyValuePair<string, string>("Authorization", "Bearer " + token),
                new KeyValuePair<string, string>("Accept", "application/json"),
            };

        private static bool TrySnapshot(string body, out ShopSnapshot? snapshot)
        {
            snapshot = null;
            if (!AuthJson.TryReadTopLevel(body, out var fields) ||
                !AuthJson.TryReadNestedObject(body, "wallet", out var wallet) ||
                !AuthJson.TryInt64(wallet, "gold", out long gold) || gold < 0 ||
                !AuthJson.TryInt64(wallet, "gems", out long gems) ||
                !AuthJson.TryInt64(wallet, "shards", out long shards) || shards < 0 ||
                !AuthJson.TryInt64(fields, "vaultCount", out long vaultCount) || vaultCount < 0 ||
                !AuthJson.TryReadObjectArray(body, "packs", out var rows)) return false;

            var packs = new List<PackOffer>(rows.Count);
            foreach (var row in rows)
            {
                if (!AuthJson.TryString(row, "packId", out string packId) ||
                    !AuthJson.TryString(row, "displayName", out string displayName) ||
                    !AuthJson.TryInt64(row, "goldPrice", out long goldPrice) ||
                    !AuthJson.TryInt64(row, "gemPrice", out long gemPrice) ||
                    goldPrice < 0 || goldPrice > int.MaxValue ||
                    gemPrice < 0 || gemPrice > int.MaxValue) return false;
                packs.Add(new PackOffer(packId, displayName, (int)goldPrice, (int)gemPrice));
            }
            AuthJson.TryString(fields, "storeAccountId", out string storeAccountId);
            snapshot = new ShopSnapshot(new WalletBalances(gold, gems, shards), packs,
                ShopCatalog.GemBundles, vaultCount, storeAccountId);
            return true;
        }
    }
}
