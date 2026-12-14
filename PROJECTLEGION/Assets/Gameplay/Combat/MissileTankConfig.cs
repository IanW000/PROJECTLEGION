using Unity.Entities;
using UnityEngine;

namespace ProjectLegion.Gameplay
{
    public sealed class MissileTankConfig : DroneCombatConfig
    {
        [Header("Missile flight")]
        [SerializeField, Range(2,40)] private float speed;
        [SerializeField, Range(30,720), Tooltip("Degrees per second")] private float turnRate;
        [SerializeField, Range(.25f,10)] private float lifetime;
        [Header("Splash")]
        [SerializeField, Range(.5f,6)] private float radius;
        [SerializeField, Range(0,1), Tooltip("Fraction of damage at the blast edge. Linear from the centre.")]
        private float edgeDamage;

        internal TankStats TankSnapshot() => new TankStats
        {
            Ranks = Snapshot(),
            Speed = Mathf.Clamp(speed,2,40),
            Turn = Mathf.Clamp(turnRate,30,720)*Mathf.Deg2Rad,
            Lifetime = Mathf.Clamp(lifetime,.25f,10),
            Radius = Mathf.Clamp(radius,.5f,6),
            Edge = Mathf.Clamp01(edgeDamage)
        };
    }

    internal struct TankStats : IComponentData
    {
        internal DroneRanks Ranks;
        internal float Speed, Turn, Lifetime, Radius, Edge;
    }
}
