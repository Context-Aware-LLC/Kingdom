using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Kingdom.Net.Server.Accounts
{
    /// <summary>
    /// Apple's adapter behind <see cref="IStoreReceiptValidator"/>. The receipt payload is
    /// <c>{"productId","purchaseToken"}</c>, where the token is the StoreKit <c>transactionId</c> the
    /// client was handed; everything the economy trusts comes back from the App Store Server API's
    /// <c>Get Transaction Info</c>, never from that payload.
    ///
    /// <para><b>The player binding is <c>appAccountToken</c>.</b> The client sets it, before it buys,
    /// to the server's own <see cref="Account.PlayerId"/> written as a UUID (a player id is 32 hex
    /// digits, which is exactly a UUID's 128 bits), so Apple stores it inside the transaction. A
    /// transaction id lifted from one player's device therefore names that player, and
    /// <see cref="GemGrantService"/> rejects it from anyone else's bearer.</para>
    ///
    /// <para><b>The signed transaction is read, not verified.</b> It arrives over TLS from Apple's own
    /// host in answer to a request signed with our key, so its signature adds nothing that the
    /// connection has not already established. It would matter for a JWS handed over by the client,
    /// and this adapter never reads one.</para>
    ///
    /// <para><b>Production first, then Sandbox.</b> Apple's review team buys with sandbox accounts
    /// against the production server, and Apple's guidance is to look a transaction up in production
    /// and fall back to sandbox when production does not know it. Sandbox purchases are free, but only
    /// sandbox testers created in our own App Store Connect team can make them.</para>
    ///
    /// <para><b>App Store product ids ARE the product keys</b> (<c>gems.tier.200</c> …), as on Play.</para>
    /// </summary>
    public sealed class AppStoreReceiptValidator : IStoreReceiptValidator
    {
        public const string Provider = "appstore";

        /// <summary>The issuer id shown above the key list in App Store Connect (Users and Access,
        /// Integrations, In-App Purchase).</summary>
        public const string IssuerIdEnvVar = "KINGDOM_APPSTORE_ISSUER_ID";

        /// <summary>The id of the In-App Purchase key.</summary>
        public const string KeyIdEnvVar = "KINGDOM_APPSTORE_KEY_ID";

        /// <summary>The In-App Purchase key's <c>.p8</c>: inline PEM, or a path to the file.</summary>
        public const string PrivateKeyEnvVar = "KINGDOM_APPSTORE_PRIVATE_KEY";

        /// <summary>The bundle id transactions are checked against. Defaults to the shipped one.</summary>
        public const string BundleIdEnvVar = "KINGDOM_APPSTORE_BUNDLE_ID";

        public const string DefaultBundleId = "com.contextaware.kobi";

        internal const string ProductionRoot = "https://api.storekit.itunes.apple.com";
        internal const string SandboxRoot = "https://api.storekit-sandbox.itunes.apple.com";

        /// <summary>A StoreKit transaction id is a decimal number; anything else is not one of ours,
        /// and is refused before it reaches a URL.</summary>
        private const int MaxTransactionIdLength = 32;

        private readonly HttpClient _http;
        private readonly string _bundleId;
        private readonly Func<CancellationToken, Task<string>> _bearer;

        public AppStoreReceiptValidator(HttpClient http, string bundleId,
                                        Func<CancellationToken, Task<string>> bearer)
        {
            _http = http ?? throw new ArgumentNullException(nameof(http));
            _bundleId = string.IsNullOrWhiteSpace(bundleId) ? DefaultBundleId : bundleId;
            _bearer = bearer ?? throw new ArgumentNullException(nameof(bearer));
        }

        public string BundleId => _bundleId;

        /// <summary>Null unless the issuer id, key id and key are all set, which leaves Apple
        /// purchases off (the endpoint answers 503 and the client keeps them for later).</summary>
        public static AppStoreReceiptValidator? FromEnvironment()
        {
            string? issuer = KingdomEnv.Get(IssuerIdEnvVar);
            string? keyId = KingdomEnv.Get(KeyIdEnvVar);
            string? raw = KingdomEnv.Get(PrivateKeyEnvVar);
            if (string.IsNullOrWhiteSpace(issuer) || string.IsNullOrWhiteSpace(keyId) || string.IsNullOrWhiteSpace(raw))
                return null;
            string pem = raw!.TrimStart().StartsWith("-----", StringComparison.Ordinal) ? raw : File.ReadAllText(raw);
            string bundleId = KingdomEnv.Get(BundleIdEnvVar) ?? DefaultBundleId;
            var token = new AppStoreApiToken(issuer!, keyId!, pem, bundleId);
            return new AppStoreReceiptValidator(new HttpClient { Timeout = TimeSpan.FromSeconds(10) },
                bundleId, token.GetAsync);
        }

        public async Task<StoreReceiptValidation> ValidateAsync(StoreReceipt receipt, CancellationToken ct = default)
        {
            if (!TryReadPayload(receipt, out string productId, out string transactionId) ||
                !IsTransactionId(transactionId))
                return StoreReceiptValidation.Invalid("malformed_receipt");
            if (!GemBundleCatalog.TryGet(productId, out _))
                return StoreReceiptValidation.Invalid("unknown_product");

            string? signed = await LookUpAsync(ProductionRoot, transactionId, ct).ConfigureAwait(false)
                             ?? await LookUpAsync(SandboxRoot, transactionId, ct).ConfigureAwait(false);
            if (signed == null) return StoreReceiptValidation.Invalid("unknown_transaction");
            if (!TryReadJwsPayload(signed, out JsonDocument? doc)) return StoreReceiptValidation.Invalid("unreadable_transaction");

            using (doc)
            {
                JsonElement tx = doc!.RootElement;
                if (!TryString(tx, "bundleId", out string bundleId) ||
                    !string.Equals(bundleId, _bundleId, StringComparison.Ordinal))
                    return StoreReceiptValidation.Invalid("wrong_bundle");
                if (!TryString(tx, "transactionId", out string appleId) ||
                    !string.Equals(appleId, transactionId, StringComparison.Ordinal))
                    return StoreReceiptValidation.Invalid("transaction_mismatch");
                if (!TryString(tx, "productId", out string appleProduct) ||
                    !string.Equals(appleProduct, productId, StringComparison.Ordinal))
                    return StoreReceiptValidation.Invalid("product_mismatch");
                if (TryString(tx, "type", out string type) && !string.Equals(type, "Consumable", StringComparison.Ordinal))
                    return StoreReceiptValidation.Invalid("not_consumable");
                // Refunded, or revoked by Apple: the money went back, so the Gems never land.
                if (tx.TryGetProperty("revocationDate", out JsonElement revoked) && revoked.ValueKind == JsonValueKind.Number)
                    return StoreReceiptValidation.Invalid("revoked");
                // GemGrantService grants one bundle per transaction; a quantity of N would short the
                // player N-1, so refuse it loudly. The client never asks for more than one.
                if (TryInt(tx, "quantity", out int quantity) && quantity > 1)
                    return StoreReceiptValidation.Invalid("multi_quantity_unsupported");

                TryString(tx, "appAccountToken", out string accountToken);
                return StoreReceiptValidation.Valid(
                    new ValidatedStorePurchase(Provider, transactionId, productId, PlayerIdFrom(accountToken)));
            }
        }

        /// <summary>The player id an <c>appAccountToken</c> carries: the UUID without its dashes, in
        /// lower case, which is how <see cref="AccountIdentity.DerivePlayerId"/> writes it. Empty when
        /// there is none, which the grant refuses as unbound.</summary>
        internal static string PlayerIdFrom(string appAccountToken)
            => Guid.TryParse(appAccountToken, out Guid token) ? token.ToString("N") : "";

        /// <summary>The <c>signedTransactionInfo</c> on success; null when this environment does not
        /// know the transaction. Throws <see cref="StoreUnavailableException"/> when Apple could not be
        /// asked, which is never a verdict on the purchase.</summary>
        private async Task<string?> LookUpAsync(string root, string transactionId, CancellationToken ct)
        {
            try
            {
                string bearer = await _bearer(ct).ConfigureAwait(false);
                using var request = new HttpRequestMessage(HttpMethod.Get,
                    root + "/inApps/v1/transactions/" + Uri.EscapeDataString(transactionId));
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
                using HttpResponseMessage response = await _http.SendAsync(request, ct).ConfigureAwait(false);
                int code = (int)response.StatusCode;
                if (response.StatusCode == HttpStatusCode.Unauthorized || response.StatusCode == HttpStatusCode.Forbidden)
                    throw new StoreUnavailableException("Apple refused our In-App Purchase key (" + code + ").");
                if (response.StatusCode == HttpStatusCode.TooManyRequests || code >= 500)
                    throw new StoreUnavailableException("Apple answered " + code + ".");
                if (code >= 400) return null;
                string body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                using JsonDocument doc = JsonDocument.Parse(body.Length == 0 ? "{}" : body);
                return TryString(doc.RootElement, "signedTransactionInfo", out string signed) ? signed : null;
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException
                                       or TaskCanceledException && !ct.IsCancellationRequested)
            {
                throw new StoreUnavailableException("Apple could not be reached: " + ex.GetType().Name);
            }
        }

        private static bool IsTransactionId(string value)
        {
            if (value.Length == 0 || value.Length > MaxTransactionIdLength) return false;
            foreach (char c in value)
                if (c < '0' || c > '9') return false;
            return true;
        }

        private static bool TryReadJwsPayload(string jws, out JsonDocument? payload)
        {
            payload = null;
            string[] parts = jws.Split('.');
            if (parts.Length != 3) return false;
            try
            {
                payload = JsonDocument.Parse(Base64UrlEncoder.DecodeBytes(parts[1]));
                return payload.RootElement.ValueKind == JsonValueKind.Object;
            }
            catch (Exception ex) when (ex is FormatException or JsonException or ArgumentException)
            {
                payload?.Dispose();
                payload = null;
                return false;
            }
        }

        private static bool TryReadPayload(StoreReceipt receipt, out string productId, out string transactionId)
        {
            productId = "";
            transactionId = "";
            if (receipt == null || string.IsNullOrEmpty(receipt.Payload)) return false;
            try
            {
                using JsonDocument doc = JsonDocument.Parse(receipt.Payload);
                return TryString(doc.RootElement, "productId", out productId)
                       && TryString(doc.RootElement, "purchaseToken", out transactionId);
            }
            catch (JsonException)
            {
                return false;
            }
        }

        private static bool TryString(JsonElement obj, string name, out string value)
        {
            value = "";
            if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out JsonElement e)
                || e.ValueKind != JsonValueKind.String) return false;
            value = e.GetString() ?? "";
            return value.Length > 0;
        }

        private static bool TryInt(JsonElement obj, string name, out int value)
        {
            value = 0;
            return obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out JsonElement e)
                   && e.ValueKind == JsonValueKind.Number && e.TryGetInt32(out value);
        }
    }

    /// <summary>
    /// The bearer for the App Store Server API: an ES256 JWT signed with the In-App Purchase key, by
    /// <see cref="JsonWebTokenHandler"/>. Apple refuses one that lives longer than an hour, so each
    /// lasts twenty minutes and is reused for fifteen.
    /// </summary>
    internal sealed class AppStoreApiToken
    {
        private readonly string _issuer;
        private readonly string _bundleId;
        private readonly ECDsaSecurityKey _key;
        private readonly object _gate = new object();
        private string? _token;
        private DateTimeOffset _refreshAt;

        public AppStoreApiToken(string issuer, string keyId, string pem, string bundleId)
        {
            _issuer = issuer;
            _bundleId = bundleId;
            ECDsa ecdsa = ECDsa.Create();
            ecdsa.ImportFromPem(pem);
            _key = new ECDsaSecurityKey(ecdsa) { KeyId = keyId };
        }

        public Task<string> GetAsync(CancellationToken ct)
        {
            lock (_gate)
            {
                if (_token != null && DateTimeOffset.UtcNow < _refreshAt) return Task.FromResult(_token);
                DateTime now = DateTime.UtcNow;
                // Apple names the claims it takes; no default nbf beside them.
                var handler = new JsonWebTokenHandler { SetDefaultTimesOnTokenCreation = false };
                _token = handler.CreateToken(new SecurityTokenDescriptor
                {
                    Issuer = _issuer,
                    Audience = "appstoreconnect-v1",
                    IssuedAt = now,
                    Expires = now.AddMinutes(20),
                    Claims = new Dictionary<string, object> { ["bid"] = _bundleId },
                    SigningCredentials = new SigningCredentials(_key, SecurityAlgorithms.EcdsaSha256),
                });
                _refreshAt = DateTimeOffset.UtcNow.AddMinutes(15);
                return Task.FromResult(_token);
            }
        }
    }
}
