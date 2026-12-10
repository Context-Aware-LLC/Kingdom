using Kingdom.Core;
using Kingdom.Core.Contracts;
using Kingdom.Session;
using NUnit.Framework;

namespace Kingdom.Core.Tests.Presentation
{
    [TestFixture]
    public sealed class HeroPowerBeatTests
    {
        [TestCase(0)]
        [TestCase(1)]
        public void Blueprint_keeps_deck_delivery_without_damage_targets(int seat)
        {
            GameState state = State(CardClass.CLOCKWRIGHT);
            InstanceId hero = state.Players[seat].Hero.Id;
            var events = new[] { Used(hero) };
            var holds = new HeroPowerHolds(0.35f, 0.45f, clockwrightBlueprint: 1.05f);

            HeroPowerBeat? result = HeroPowerBeatClassifier.Classify(state, events, holds);

            Assert.That(result.HasValue, Is.True);
            Assert.That(result!.Value.Delivery, Is.EqualTo(HeroPowerDelivery.ClockwrightBlueprint));
            Assert.That(result.Value.Hero, Is.EqualTo(hero));
            Assert.That(result.Value.Targets, Is.Empty);
            Assert.That(result.Value.HoldSeconds, Is.EqualTo(1.05f));
        }

        [TestCase(0)]
        [TestCase(1)]
        public void Empower_without_a_stat_gain_plays_its_portrait_cast(int seat)
        {
            GameState state = State(CardClass.VERDANT);
            InstanceId hero = state.Players[seat].Hero.Id;
            HeroPowerBeat? result = HeroPowerBeatClassifier.Classify(state,
                new[] { Used(hero) }, new HeroPowerHolds(0.35f, 0.45f));

            Assert.That(result.HasValue, Is.True);
            Assert.That(result!.Value.Delivery, Is.EqualTo(HeroPowerDelivery.None));
            Assert.That(result.Value.Hero, Is.EqualTo(hero));
            Assert.That(result.Value.HoldSeconds, Is.EqualTo(0.35f));
        }

        [TestCase(0, false)]
        [TestCase(0, true)]
        [TestCase(1, false)]
        [TestCase(1, true)]
        public void Empower_delivers_growth_to_the_actual_recipient(int seat, bool selfCast)
        {
            GameState state = State(CardClass.VERDANT);
            InstanceId hero = state.Players[seat].Hero.Id;
            var minion = new InstanceId(3);
            InstanceId recipient = selfCast ? hero : minion;
            var events = new[]
            {
                Used(hero),
                Effect(GameEventKind.StatsModified, 2, hero, recipient, 1),
                Effect(GameEventKind.StatsModified, 3, new InstanceId(4), minion, 1),
            };
            var holds = new HeroPowerHolds(0.35f, 0.45f, verdantEmpower: 0.75f);

            HeroPowerBeat? result = HeroPowerBeatClassifier.Classify(state, events, holds);

            Assert.That(result.HasValue, Is.True);
            Assert.That(result!.Value.Delivery, Is.EqualTo(HeroPowerDelivery.VerdantEmpower));
            Assert.That(result.Value.Targets, Is.EqualTo(new[] { recipient }));
            Assert.That(result.Value.HoldSeconds, Is.EqualTo(0.75f));
        }

        [Test]
        public void Ordinary_card_draw_does_not_trigger_a_blueprint_cast()
        {
            GameState state = State(CardClass.CLOCKWRIGHT);
            var draw = new GameEvent(GameEventKind.CardDrawn, 1, state.Players[0].Hero.Id,
                new InstanceId(3), null, EventFlags.None);
            Assert.That(HeroPowerBeatClassifier.Classify(state, new[] { draw },
                new HeroPowerHolds(0.35f, 0.45f, clockwrightBlueprint: 1.05f)), Is.Null);
        }

        [TestCase(0)]
        [TestCase(1)]
        public void Backstab_separates_face_damage_from_actual_buff_targets(int seat)
        {
            GameState state = State(CardClass.NIGHTVEIL);
            InstanceId hero = state.Players[seat].Hero.Id;
            InstanceId enemy = state.Players[1 - seat].Hero.Id;
            var first = new InstanceId(6);
            var second = new InstanceId(4);
            var other = new InstanceId(5);
            var events = new[]
            {
                Used(hero),
                Effect(GameEventKind.DamageApplied, 2, hero, enemy, 2),
                Effect(GameEventKind.StatsModified, 3, hero, first, 1),
                Effect(GameEventKind.StatsModified, 4, first, other, 1), // unrelated trigger
                Effect(GameEventKind.StatsModified, 5, hero, second, 1),
                Effect(GameEventKind.StatsModified, 6, hero, first, 1), // no repeat sweep
                Effect(GameEventKind.StatsModified, 7, hero, other, -1),
            };

            HeroPowerBeat? result = HeroPowerBeatClassifier.Classify(state, events, BackstabHolds);

            Assert.That(result.HasValue, Is.True);
            Assert.That(result!.Value.Delivery, Is.EqualTo(HeroPowerDelivery.NightveilBackstabShadow));
            Assert.That(result.Value.Targets, Is.EqualTo(new[] { enemy }));
            Assert.That(result.Value.BuffTargets, Is.EqualTo(new[] { first, second }));
            Assert.That(result.Value.HoldSeconds, Is.EqualTo(1.8f));
        }

        [Test]
        public void Backstab_keeps_the_face_strike_when_there_are_no_buffs()
        {
            GameState state = State(CardClass.NIGHTVEIL);
            InstanceId hero = state.Players[0].Hero.Id;
            InstanceId enemy = state.Players[1].Hero.Id;
            HeroPowerBeat? result = HeroPowerBeatClassifier.Classify(state,
                new[] { Used(hero), Effect(GameEventKind.DamageApplied, 2, hero, enemy, 2) }, BackstabHolds);

            Assert.That(result.HasValue, Is.True);
            Assert.That(result!.Value.Delivery, Is.EqualTo(HeroPowerDelivery.NightveilBackstabShadow));
            Assert.That(result.Value.Targets, Is.EqualTo(new[] { enemy }));
            Assert.That(result.Value.BuffTargets, Is.Empty);
        }

        [Test]
        public void Backstab_keeps_a_buff_sweep_without_a_damage_event()
        {
            GameState state = State(CardClass.NIGHTVEIL);
            InstanceId hero = state.Players[0].Hero.Id;
            var minion = new InstanceId(3);
            HeroPowerBeat? result = HeroPowerBeatClassifier.Classify(state,
                new[] { Used(hero), Effect(GameEventKind.StatsModified, 2, hero, minion, 1) }, BackstabHolds);

            Assert.That(result.HasValue, Is.True);
            Assert.That(result!.Value.Delivery, Is.EqualTo(HeroPowerDelivery.NightveilBackstabShadow));
            Assert.That(result.Value.Targets, Is.Empty);
            Assert.That(result.Value.BuffTargets, Is.EqualTo(new[] { minion }));
        }

        private static HeroPowerHolds BackstabHolds => new HeroPowerHolds(0.35f, 0.45f, nightveilBackstabShadow: 1.8f);

        private static GameEvent Effect(GameEventKind kind, ulong sequence, InstanceId source, InstanceId target, int amount)
            => new GameEvent(kind, sequence, source, target, amount, EventFlags.None);

        private static GameEvent Used(InstanceId hero)
            => new GameEvent(GameEventKind.HeroPowerUsed, 1, hero, null, null, EventFlags.None);

        private static GameState State(CardClass heroClass)
        {
            var p0 = new PlayerId("p0");
            var p1 = new PlayerId("p1");
            return new GameState(new MatchId("hero-power-beats"), new DeterministicRandom(7),
                new PlayerState(p0, new HeroInstance(new InstanceId(1), p0, heroClass, 30)),
                new PlayerState(p1, new HeroInstance(new InstanceId(2), p1, heroClass, 30)));
        }
    }
}
