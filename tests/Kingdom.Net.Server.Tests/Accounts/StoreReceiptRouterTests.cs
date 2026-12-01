using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Kingdom.Net.Server.Accounts;
using NUnit.Framework;

namespace Kingdom.Net.Server.Tests.Accounts
{
    [TestFixture]
    [Category("Unit")]
    public sealed class StoreReceiptRouterTests
    {
        private sealed class Named : IStoreReceiptValidator, IStorePurchaseAcknowledger
        {
            private readonly string _name;
            public List<string> Acknowledged { get; } = new List<string>();

            public Named(string name) => _name = name;

            public Task<StoreReceiptValidation> ValidateAsync(StoreReceipt receipt, CancellationToken ct = default)
                => Task.FromResult(StoreReceiptValidation.Invalid(_name));

            public Task AcknowledgeAsync(StoreReceipt receipt, CancellationToken ct = default)
            {
                Acknowledged.Add(receipt.Provider);
                return Task.CompletedTask;
            }
        }

        [Test]
        public async Task Each_Receipt_Goes_To_Its_Own_Store()
        {
            var router = new StoreReceiptRouter(new Named("play"), null, new Named("apple"));

            StoreReceiptValidation play = await router.ValidateAsync(new StoreReceipt("play", "{}"));
            StoreReceiptValidation apple = await router.ValidateAsync(new StoreReceipt("appstore", "{}"));

            Assert.Multiple(() =>
            {
                Assert.That(play.RejectionReason, Is.EqualTo("play"));
                Assert.That(apple.RejectionReason, Is.EqualTo("apple"));
            });
        }

        [Test]
        public void A_Known_Store_Without_A_Credential_Is_Unavailable_So_The_Client_Keeps_The_Purchase()
        {
            var router = new StoreReceiptRouter(new Named("play"), null, appStore: null);

            Assert.ThrowsAsync<StoreUnavailableException>(
                () => router.ValidateAsync(new StoreReceipt("appstore", "{}")));
        }

        [Test]
        public async Task An_Unknown_Store_Is_Rejected()
        {
            var router = new StoreReceiptRouter(new Named("play"), null, new Named("apple"));

            StoreReceiptValidation result = await router.ValidateAsync(new StoreReceipt("steam", "{}"));

            Assert.That(result.RejectionReason, Is.EqualTo("unknown_provider"));
        }

        [Test]
        public async Task Only_Play_Purchases_Are_Acknowledged_By_The_Server()
        {
            var play = new Named("play");
            var router = new StoreReceiptRouter(play, play, new Named("apple"));

            await router.AcknowledgeAsync(new StoreReceipt("play", "{}"));
            await router.AcknowledgeAsync(new StoreReceipt("appstore", "{}"));

            Assert.That(play.Acknowledged, Is.EqualTo(new[] { "play" }));
        }

        [Test]
        public void No_Store_Configured_Means_No_Router()
        {
            Assert.That(StoreReceiptRouter.Create(null, null), Is.Null);
        }
    }
}
