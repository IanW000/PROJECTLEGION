using UnityEngine;

namespace ProjectLegion.Gameplay
{
    // Duplicate an existing asset for a new preset. Runtime systems only see the value snapshot.
    public sealed class DroneCombatConfig : ScriptableObject
    {
        [Header("Shared engagement settings")]
        [SerializeField, Range(1,20), Tooltip("Attack range in metres for all ranks.")]
        private float attackRange;
        [SerializeField, Min(.1f), Tooltip("Seconds between acquisition attempts without a valid target.")]
        private float searchInterval;

        [Header("Rank progression  /  cumulative kills")]
        [SerializeField, Tooltip("Base stats on deployment. Recruit is also the fallback below the first promotion.")]
        private RankStep recruit;
        [SerializeField] private RankStep veteran;
        [SerializeField] private RankStep elite;
        [SerializeField] private RankStep ace;

        private static RankStep Validate(RankStep value, int minimum, int maximum)
        {
            value.kills = Mathf.Clamp(value.kills, minimum, maximum);
            value.hp = Mathf.Max(1, value.hp);
            value.damage = Mathf.Max(1, value.damage);
            value.interval = PositiveSeconds(value.interval);
            return value;
        }

        private static float PositiveSeconds(float value) =>
            float.IsFinite(value) ? Mathf.Max(.1f, value) : .1f;

        internal DroneRanks Snapshot()
        {
            var table = new DroneRanks
            {
                Range = float.IsFinite(attackRange) ? Mathf.Clamp(attackRange,1,20) : 1,
                SearchInterval = PositiveSeconds(searchInterval),
                Recruit = Validate(recruit,0,int.MaxValue-3)
            };
            table.Veteran = Validate(veteran,table.Recruit.kills+1,int.MaxValue-2);
            table.Elite = Validate(elite,table.Veteran.kills+1,int.MaxValue-1);
            table.Ace = Validate(ace,table.Elite.kills+1,int.MaxValue);
            return table;
        }

        private void OnValidate()
        {
            var table = Snapshot();
            attackRange = table.Range;
            searchInterval = table.SearchInterval;
            recruit = table.Recruit;
            veteran = table.Veteran;
            elite = table.Elite;
            ace = table.Ace;
        }
    }
}
