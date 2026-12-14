using Unity.Entities;

namespace ProjectLegion.Gameplay
{
    internal enum MissionPhase : byte { Briefing, Active, Victory, Defeat }

    internal struct MissionMember : IBufferElementData
    {
        internal Entity Unit;
        internal bool Hostile;
    }

    // Lives on the encounter stream. Scene teardown removes the roster and the result together.
    internal struct MissionProgress : IComponentData
    {
        internal MissionPhase Phase;
        internal int InitialFriends, InitialEnemies, Friends, Enemies;
        internal double Started, Duration;

        internal static void Prepare(EntityManager em, Entity stream, Entity[] units)
        {
            var match = new MissionProgress();
            var roster = em.AddBuffer<MissionMember>(stream);
            foreach (var e in units)
            {
                var c = em.GetComponentData<Combatant>(e);
                roster.Add(new MissionMember { Unit=e, Hostile=c.Hostile });
                if (c.Hostile) match.InitialEnemies++;
                else match.InitialFriends++;
            }
            match.Friends = match.InitialFriends;
            match.Enemies = match.InitialEnemies;
            em.AddComponentData(stream,match);
        }

        internal bool Begin(double now)
        {
            if (Phase!=MissionPhase.Briefing || InitialFriends==0 || InitialEnemies==0) return false;
            Phase=MissionPhase.Active;
            Started=now;
            return true;
        }

        // Only once the entire simultaneous volley and entity cleanup have finished.
        internal void Resolve(EntityManager em, Entity stream, double now)
        {
            if (Phase!=MissionPhase.Active) return;
            var roster=em.GetBuffer<MissionMember>(stream,true);
            int friends=0, enemies=0;
            foreach (var member in roster)
            {
                var e=member.Unit;
                if (!em.Exists(e)) continue;
                // Keep the last complete result if an existing unit is mid-transition.
                if (!em.HasComponent<Combatant>(e))
                {
                    if (em.HasComponent<UnitTag>(e)) return;
                    continue;
                }
                if (em.GetComponentData<Combatant>(e).Health<=0) continue;
                if (member.Hostile) enemies++;
                else friends++;
            }
            Friends=friends;
            Enemies=enemies;
            Duration=now-Started;
            if (friends==0) Phase=MissionPhase.Defeat;
            else if (enemies==0) Phase=MissionPhase.Victory;
        }
    }
}
