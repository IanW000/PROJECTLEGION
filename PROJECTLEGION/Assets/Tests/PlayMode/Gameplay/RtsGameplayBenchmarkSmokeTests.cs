using NUnit.Framework;
using Unity.Mathematics;

namespace ProjectLegion.Gameplay.Tests
{
    public sealed class RtsGameplayBenchmarkSmokeTests
    {
        [Test]
        public void FixedBenchmarkInputsHaveSafeSpawnsAndConnectedFormationGoals()
        {
            using var flat = GameplayBenchmarkInput.CreateGrid(false);
            using var wall = GameplayBenchmarkInput.CreateGrid(true);
            GameplayBenchmarkInput.Validate(flat);
            GameplayBenchmarkInput.Validate(wall);
            Assert.That(wall.AsReadOnly().IsWalkable(new int2(12, 23)), Is.False);
            Assert.That(wall.AsReadOnly().IsWalkable(new int2(29, 23)), Is.False);
            Assert.That(wall.AsReadOnly().IsWalkable(new int2(11, 23)), Is.True);
            Assert.That(wall.AsReadOnly().IsWalkable(new int2(30, 23)), Is.True);
        }
    }
}
