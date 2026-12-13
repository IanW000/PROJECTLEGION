using System.Collections.Generic;
using ProjectLegion.Gameplay;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine;
using UnityEngine.Rendering;

namespace ProjectLegion.Showcase
{
    [RequireComponent(typeof(ShowcaseStage))]
    public sealed class DroneEncounter : MonoBehaviour
    {
        public Material enemyHull, enemySignal, pulse;
        [Min(1)] public int health = 135, damage = 5;
        [Range(1,20)] public float range = 10.5f;
        [Min(.1f)] public float interval = 1.1f, searchInterval = .15f;
        [Min(.05f)] public float tracerTime = .18f, burstTime = .65f;
        public Entity[] Units { get; private set; }
        public Entity Stream { get; private set; }
        private World _world;
        private Mesh _mesh;
        private double _last = -1;
        private readonly List<(PulseEvent hit, double start)> _active = new(48);
        private readonly List<Vector3> _vertices = new(2048);
        private readonly List<Color> _colors = new(2048);
        private readonly List<int> _indices = new(3072);
        private Vector3 _right, _up, _forward;

        internal void Deploy(World world, Entity[] friends)
        {
            _world = world;
            var em = world.EntityManager;
            _mesh = new Mesh { name = "Pulse and status batch" };
            _mesh.MarkDynamic();
            Units = new Entity[friends.Length + 8];
            friends.CopyTo(Units, 0);
            for (int i = 0; i < 8; i++)
            {
                var e = em.Instantiate(friends[i]);
                Units[i + friends.Length] = e;
                em.RemoveComponent<UnitSelected>(e);
                em.SetComponentData(e, new UnitId { Value = (ulong)(friends.Length + i + 1) });
                var pose = em.GetComponentData<LocalTransform>(e);
                pose.Position = new float3(2 + (i % 4 - 1.5f) * 1.8f, 0, 12 + i / 4 * 1.8f);
                pose.Rotation = quaternion.RotateY(math.PI);
                em.SetComponentData(e, pose);
                DronePaint.Apply(em, e, enemyHull, enemySignal);
            }
            for (int i = 0; i < Units.Length; i++)
                em.AddComponentData(Units[i], new Combatant { Hostile = i >= friends.Length,
                    Health = health, Maximum = health, Damage = damage, Range = range,
                    Interval = interval, SearchInterval = searchInterval,
                    NextSearch = world.Time.ElapsedTime + (i * 7 % Units.Length) * searchInterval / Units.Length });
            Stream = em.CreateEntity();
            em.AddBuffer<PulseEvent>(Stream);
        }

        private void OnDestroy()
        {
            if (_mesh) Destroy(_mesh);
            if (_world == null || !_world.IsCreated) return;
            var em = _world.EntityManager;
            if (em.Exists(Stream)) em.DestroyEntity(Stream);
        }

        internal void Gather(Camera camera)
        {
            var em = _world.EntityManager;
            double now = _world.Time.ElapsedTime;
            if (now != _last)
            {
                foreach (var hit in em.GetBuffer<PulseEvent>(Stream, true)) _active.Add((hit, now));
                _last = now;
            }
            _right = camera.transform.right;
            _up = camera.transform.up;
            _forward = camera.transform.forward;
            _vertices.Clear();
            _colors.Clear();
            _indices.Clear();
            for (int i = _active.Count - 1; i >= 0; --i)
            {
                var (hit, start) = _active[i];
                float t = (float)(now - start) / (hit.Destroyed ? burstTime : tracerTime);
                if (t >= 1) { _active.RemoveAt(i); continue; }
                Vector3 a = (Vector3)hit.From + Vector3.up * .45f;
                Vector3 b = (Vector3)hit.To + Vector3.up * .45f;
                Color tint = hit.Hostile ? new Color(1,.085f,.008f) : new Color(.04f,1,.52f);
                if (!hit.Destroyed)
                {
                    a += (b-a).normalized * .34f;
                    Line(a,b,.135f, new Color(tint.r,tint.g,tint.b,.26f*(1-t)));
                    Line(a,b,.045f*(1-t), tint);
                    Line(a,b,.014f*(1-t), Color.white);
                    Star(a,.26f*(1-t),tint);
                    Star(b,.42f*(1-t),Color.white);
                    continue;
                }
                Star(b,1.25f*(1-t)*(1-t),new Color(1,.6f,.08f,1-t));
                Star(b,.78f*(1-t)*(1-t),Color.white);
                for (int j=0; j<19; j++)
                {
                    var axis = (_up*Mathf.Sin(j*2.4f)+_right*Mathf.Cos(j*2.4f))*(1+j%4*.32f);
                    Line(b+axis*t, b+axis*(t+.24f), .065f*(1-t), new Color(1,.28f+.17f*(j%4),.02f,1-t));
                }
            }
            foreach (var unit in Units)
            {
                if (!em.HasComponent<Combatant>(unit)) continue;
                var c = em.GetComponentData<Combatant>(unit);
                if (now > c.ShowUntil && (c.Hostile || !em.IsComponentEnabled<UnitSelected>(unit))) continue;
                Vector3 p = (Vector3)em.GetComponentData<LocalTransform>(unit).Position + Vector3.up*.5f + _up*.76f;
                Line(p-_right*.57f,p+_right*.57f,.083f,new Color(.01f,.012f,.02f,.9f));
                var left = p-_right*.53f;
                Line(left,left+_right*(1.06f*c.Health/c.Maximum),.047f,
                    c.Hostile ? new Color(1,.04f,.01f) : new Color(.16f,1,.24f));
            }
            _mesh.Clear();
            _mesh.SetVertices(_vertices);
            _mesh.SetColors(_colors);
            _mesh.SetTriangles(_indices,0);
        }

        private void Star(Vector3 p, float radius, Color tint)
        {
            Line(p-_right*radius,p+_right*radius,radius*.22f,tint);
            Line(p-_up*radius,p+_up*radius,radius*.22f,tint);
        }

        private void Line(Vector3 a, Vector3 b, float size, Color tint)
        {
            int n = _vertices.Count;
            var offset = Vector3.Cross(_forward,b-a).normalized*size;
            _vertices.Add(a-offset); _vertices.Add(a+offset);
            _vertices.Add(b+offset); _vertices.Add(b-offset);
            for (int i=0;i<4;i++) _colors.Add(tint);
            _indices.Add(n); _indices.Add(n+1); _indices.Add(n+2);
            _indices.Add(n); _indices.Add(n+2); _indices.Add(n+3);
        }

        internal void Draw(RasterCommandBuffer cmd)
        {
            if (_indices.Count > 0) cmd.DrawMesh(_mesh,Matrix4x4.identity,pulse,0,0);
        }
    }
}
