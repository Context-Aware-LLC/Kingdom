using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Kingdom.Net.Server.Accounts;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using NUnit.Framework;

namespace Kingdom.Net.Server.Tests.Accounts
{
    /// <summary>Each case is an App Store answer a real purchase can produce, and the one verdict it
    /// must map to. A wrong mapping either gives Gems away or tells a paying player their purchase is
    /// fake.</summary>
    [TestFixture]
    [Category("Unit")]
    public sealed class AppStoreReceiptValidatorTests
    {
        private const string TransactionId = "2000000123456789";
        private const string PlayerId = "0123456789abcdef0123456789abcdef";
        private const string AccountToken = "01234567-89AB-CDEF-0123-456789ABCDEF";
        private const string Payload = "{\"productId\":\"gems.tier.550\",\"purchaseToken\":\"" + TransactionId + "\"}";

        private sealed class FakeApple : HttpMessageHandler
        {
            private readonly Func<string, (HttpStatusCode, string)> _answer;
            public List<string> Urls { get; } = new List<string>();
            public List<string?> Bearers { get; } = new List<string?>();

            public FakeApple(Func<string, (HttpStatusCode, string)> answer) => _answer = answer;

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                string url = request.RequestUri!.ToString();
                Urls.Add(url);
                Bearers.Add(request.Headers.Authorization?.Parameter);
                (HttpStatusCode status, string body) = _answer(url);
                return Task.FromResult(new HttpResponseMessage(status)
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json"),
                });
            }
        }

        /// <summary>The body Get Transaction Info answers with. The JWS signature is not checked (see
        /// the validator's summary), so a placeholder stands in for it.</summary>
        private static string Answer(object transaction)
        {
            string Part(object o) => Base64UrlEncoder.Encode(JsonSerializer.Serialize(o));
            string jws = Part(new { alg = "ES256" }) + "." + Part(transaction) + ".c2ln";
            return JsonSerializer.Serialize(new { signedTransactionInfo = jws });
        }

        private static object Transaction(string? productId = "gems.tier.550", string bundleId = "com.contextaware.kobi",
                                          string type = "Consumable", int quantity = 1, long? revocationDate = null,
                                          string? appAccountToken = AccountToken, string transactionId = TransactionId)
        {
            var tx = new Dictionary<string, object?>
            {
                ["transactionId"] = transactionId,
                ["originalTransactionId"] = transactionId,
                ["bundleId"] = bundleId,
                ["productId"] = productId,
                ["type"] = type,
                ["quantity"] = quantity,
                ["environment"] = "Production",
            };
            if (appAccountToken != null) tx["appAccountToken"] = appAccountToken;
            if (revocationDate != null) tx["revocationDate"] = revocationDate;
            return tx;
        }

        private static FakeApple Production(object transaction)
            => new FakeApple(url => url.StartsWith(AppStoreReceiptValidator.ProductionRoot, StringComparison.Ordinal)
                ? (HttpStatusCode.OK, Answer(transaction))
                : (HttpStatusCode.NotFound, "{\"errorCode\":4040010}"));

        private static AppStoreReceiptValidator Validator(FakeApple apple)
            => new AppStoreReceiptValidator(new HttpClient(apple), "com.contextaware.kobi",
                _ => Task.FromResult("api-token"));

        private static StoreReceipt Receipt(string payload = Payload) => new StoreReceipt("appstore", payload);

        [Test]
        public async Task A_Paid_Purchase_Is_Accepted_With_The_Transaction_And_Player_Apple_Holds()
        {
            var apple = Production(Transaction());

            StoreReceiptValidation result = await Validator(apple).ValidateAsync(Receipt());

            Assert.Multiple(() =>
            {
                Assert.That(result.Status, Is.EqualTo(StoreReceiptStatus.Accepted));
                Assert.That(result.Purchase!.Provider, Is.EqualTo("appstore"));
                Assert.That(result.Purchase.StoreTransactionId, Is.EqualTo(TransactionId));
                Assert.That(result.Purchase.ProductKey, Is.EqualTo("gems.tier.550"));
                Assert.That(result.Purchase.PlayerId, Is.EqualTo(PlayerId),
                    "the appAccountToken is the player id written as a UUID");
                Assert.That(apple.Urls, Is.EqualTo(new[]
                {
                    "https://api.storekit.itunes.apple.com/inApps/v1/transactions/" + TransactionId,
                }));
                Assert.That(apple.Bearers[0], Is.EqualTo("api-token"));
            });
        }

        [Test]
        public async Task A_Transaction_Production_Does_Not_Know_Is_Looked_Up_In_Sandbox()
        {
            var apple = new FakeApple(url => url.StartsWith(AppStoreReceiptValidator.SandboxRoot, StringComparison.Ordinal)
                ? (HttpStatusCode.OK, Answer(Transaction()))
                : (HttpStatusCode.NotFound, "{\"errorCode\":4040010}"));

            StoreReceiptValidation result = await Validator(apple).ValidateAsync(Receipt());

            Assert.Multiple(() =>
            {
                Assert.That(result.Status, Is.EqualTo(StoreReceiptStatus.Accepted), "App Review buys in sandbox");
                Assert.That(apple.Urls, Has.Count.EqualTo(2));
                Assert.That(apple.Urls[1], Does.StartWith("https://api.storekit-sandbox.itunes.apple.com/"));
            });
        }

        [Test]
        public async Task A_Transaction_Neither_Environment_Knows_Is_Rejected()
        {
            var apple = new FakeApple(_ => (HttpStatusCode.NotFound, "{\"errorCode\":4040010}"));

            StoreReceiptValidation result = await Validator(apple).ValidateAsync(Receipt());

            Assert.Multiple(() =>
            {
                Assert.That(result.Status, Is.EqualTo(StoreReceiptStatus.Rejected));
                Assert.That(result.RejectionReason, Is.EqualTo("unknown_transaction"));
            });
        }

        [Test]
        public async Task A_Refunded_Purchase_Is_Rejected()
        {
            var apple = Production(Transaction(revocationDate: 1_770_000_000_000));

            StoreReceiptValidation result = await Validator(apple).ValidateAsync(Receipt());

            Assert.That(result.RejectionReason, Is.EqualTo("revoked"));
        }

        [Test]
        public async Task Another_Apps_Purchase_Is_Rejected()
        {
            var apple = Production(Transaction(bundleId: "com.example.other"));

            StoreReceiptValidation result = await Validator(apple).ValidateAsync(Receipt());

            Assert.That(result.RejectionReason, Is.EqualTo("wrong_bundle"));
        }

        [Test]
        public async Task A_Receipt_That_Names_A_Bigger_Bundle_Than_Apple_Sold_Is_Rejected()
        {
            var apple = Production(Transaction(productId: "gems.tier.200"));

            StoreReceiptValidation result = await Validator(apple).ValidateAsync(Receipt());

            Assert.That(result.RejectionReason, Is.EqualTo("product_mismatch"));
        }

        [Test]
        public async Task A_Multi_Quantity_Purchase_Is_Rejected_Rather_Than_Shorted()
        {
            var apple = Production(Transaction(quantity: 3));

            StoreReceiptValidation result = await Validator(apple).ValidateAsync(Receipt());

            Assert.That(result.RejectionReason, Is.EqualTo("multi_quantity_unsupported"));
        }

        [Test]
        public async Task A_Purchase_With_No_Account_Token_Carries_No_Player()
        {
            var apple = Production(Transaction(appAccountToken: null));

            StoreReceiptValidation result = await Validator(apple).ValidateAsync(Receipt());

            Assert.That(result.Purchase!.PlayerId, Is.Empty, "GemGrantService refuses an unbound purchase");
        }

        [TestCase("{\"productId\":\"gems.tier.550\",\"purchaseToken\":\"../../apps\"}")]
        [TestCase("{\"productId\":\"gems.tier.550\"}")]
        [TestCase("not json")]
        public async Task A_Malformed_Receipt_Is_Rejected_Without_Asking_Apple(string payload)
        {
            var apple = Production(Transaction());

            StoreReceiptValidation result = await Validator(apple).ValidateAsync(Receipt(payload));

            Assert.Multiple(() =>
            {
                Assert.That(result.RejectionReason, Is.EqualTo("malformed_receipt"));
                Assert.That(apple.Urls, Is.Empty);
            });
        }

        [Test]
        public async Task An_Unknown_Product_Is_Rejected_Without_Asking_Apple()
        {
            var apple = Production(Transaction());

            StoreReceiptValidation result = await Validator(apple).ValidateAsync(
                Receipt("{\"productId\":\"gems.free\",\"purchaseToken\":\"" + TransactionId + "\"}"));

            Assert.Multiple(() =>
            {
                Assert.That(result.RejectionReason, Is.EqualTo("unknown_product"));
                Assert.That(apple.Urls, Is.Empty);
            });
        }

        [TestCase(HttpStatusCode.Unauthorized)]
        [TestCase(HttpStatusCode.TooManyRequests)]
        [TestCase(HttpStatusCode.InternalServerError)]
        public void Apple_Refusing_Our_Key_Or_Failing_Is_Unavailable_Not_A_Verdict(HttpStatusCode status)
        {
            var apple = new FakeApple(_ => (status, "{}"));

            Assert.ThrowsAsync<StoreUnavailableException>(() => Validator(apple).ValidateAsync(Receipt()));
        }

        [Test]
        public void The_Api_Token_Is_An_Es256_Jwt_Apple_Accepts()
        {
            using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            string pem = key.ExportPkcs8PrivateKeyPem();
            var source = new AppStoreApiToken("issuer-1", "KEY123", pem, "com.contextaware.kobi");

            string token = source.GetAsync(CancellationToken.None).Result;
            var jwt = new JsonWebToken(token);

            Assert.Multiple(() =>
            {
                Assert.That(jwt.Alg, Is.EqualTo("ES256"));
                Assert.That(jwt.Kid, Is.EqualTo("KEY123"));
                Assert.That(jwt.Typ, Is.EqualTo("JWT"));
                Assert.That(jwt.Issuer, Is.EqualTo("issuer-1"));
                Assert.That(jwt.Audiences, Is.EqualTo(new[] { "appstoreconnect-v1" }));
                Assert.That(jwt.GetClaim("bid").Value, Is.EqualTo("com.contextaware.kobi"));
                Assert.That(jwt.ValidTo - jwt.IssuedAt, Is.LessThanOrEqualTo(TimeSpan.FromMinutes(60)),
                    "Apple refuses a token that lives longer than an hour");
                Assert.That(jwt.TryGetClaim("nbf", out _), Is.False);
                Assert.That(source.GetAsync(CancellationToken.None).Result, Is.EqualTo(token), "reused while fresh");
            });
        }
    }
}
