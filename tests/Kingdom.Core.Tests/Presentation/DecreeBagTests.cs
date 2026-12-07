using System;
using System.Collections.Generic;
using Kingdom.Presentation;
using NUnit.Framework;

namespace Kingdom.Core.Tests.Presentation
{
    /// <summary>
    /// Kingdom#8: consecutive decrees never repeat. A repeat across the seam between two passes is
    /// one draw in a few hundred, which nobody playtesting would ever catch, so this sweeps seeds.
    /// </summary>
    [TestFixture]
    public sealed class DecreeBagTests
    {
        [TestCase(2)]
        [TestCase(3)]
        [TestCase(20)]
        public void No_Line_Is_Drawn_Twice_In_A_Row(int count)
        {
            for (int seed = 0; seed < 200; seed++)
            {
                var bag = new DecreeBag(new Random(seed));
                int last = -1;
                for (int draw = 0; draw < count * 10; draw++)
                {
                    int index = bag.Next(count);
                    Assert.That(index, Is.Not.EqualTo(last), $"seed {seed}, draw {draw}");
                    last = index;
                }
            }
        }

        [Test]
        public void Every_Line_Shows_Once_Per_Pass()
        {
            var bag = new DecreeBag(new Random(7));
            for (int pass = 0; pass < 5; pass++)
            {
                var seen = new HashSet<int>();
                for (int i = 0; i < 20; i++) Assert.That(seen.Add(bag.Next(20)), Is.True, $"pass {pass}");
            }
        }

        [Test]
        public void An_Empty_Pool_Draws_Nothing_And_A_Single_Line_Pool_Draws_It()
        {
            var bag = new DecreeBag(new Random(1));
            Assert.That(bag.Next(0), Is.EqualTo(-1));
            Assert.That(bag.Next(1), Is.EqualTo(0));
            Assert.That(bag.Next(1), Is.EqualTo(0));
        }
    }
}
