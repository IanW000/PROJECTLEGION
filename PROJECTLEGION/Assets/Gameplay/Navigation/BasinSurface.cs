using System.Collections.Generic;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine;

namespace ProjectLegion.Gameplay
{
    // World-space, one metre triangles. The generator and simulation use the same diagonal.
    [DefaultExecutionOrder(-500)]
    public sealed class BasinSurface : MonoBehaviour
    {
        public static BasinSurface Active { get; private set; }
        public MeshCollider Ground { get; private set; }
        [SerializeField] private Material[] _strata;
        private Mesh _mesh;

        public static float Vertex(int x, int z)
        {
            if (z <= 22) return 0;
            if (x >= -3 && x <= 9) return math.min(6f, (z - 22) * .5f);
            // Broken sandstone escarpment with a two metre run.
            int edge = 22 + (int)math.round(1.5f + 1.4f * math.sin(.49f * x));
            if (z == edge + 1) return 3f + .78f * math.sin(1.82f * (x + 14));
            return z <= edge ? 0 : 6;
        }

        public static float Height(float2 point)
        {
            int2 cell = (int2)math.floor(point);
            float2 t = point - cell;
            int x = cell.x, z = cell.y;
            float a = Vertex(x,z), b = Vertex(x+1,z), c = Vertex(x,z+1), d = Vertex(x+1,z+1);
            return t.x + t.y <= 1 ? a + (b-a)*t.x + (c-a)*t.y :
                d + (c-d)*(1-t.x) + (b-d)*(1-t.y);
        }

        // Leave a lane through settled highland ranks after the turn off the ramp.
        // Two drone diameters plus margin. Keep the lowland command unchanged.
        public float Spacing(Vector3 hit, float preferred, float radius) =>
            hit.y >= 6f - .001f ? Mathf.Max(preferred, 4f * radius + .26f) : preferred;

        public static Quaternion Tilt(Vector3 p) =>
            Active && p.x >= -3 && p.x <= 9 && p.z > 22 && p.z < 34
                ? Quaternion.FromToRotation(Vector3.up, new Vector3(0, 1, -.5f)) : Quaternion.identity;

        private void Awake()
        {
            var vertices = new List<Vector3>();
            var faces = new List<int>[5];
            for (int i = 0; i < faces.Length; i++) faces[i] = new List<int>();
            void Triangle(Vector3 a, Vector3 b, Vector3 c)
            {
                var normal = Vector3.Cross(b-a, c-a).normalized;
                int layer = normal.y < .86f ? (a.y+b.y+c.y < 9 ? 2 : 1)
                    : a.x+b.x+c.x >= -3 && a.x+b.x+c.x <= 21 && a.z+b.z+c.z >= 66 ? 3
                    : a.y+b.y+c.y >= 18 ? 4 : 0;
                var indices = faces[layer];
                indices.Add(vertices.Count);
                indices.Add(vertices.Count+1);
                indices.Add(vertices.Count+2);
                vertices.Add(a);
                vertices.Add(b);
                vertices.Add(c);
            }

            Vector3 Point(int x, int z) => new Vector3(x, Vertex(x,z), z);
            for (int z = -44; z < 44; z++)
            for (int x = -58; x < 58; x++)
            {
                var b = Point(x,z+1);
                var c = Point(x+1,z);
                Triangle(Point(x,z), b, c);
                Triangle(c, b, Point(x+1,z+1));
            }
            _mesh = new Mesh { name = "Kestrel sandstone" };
            _mesh.SetVertices(vertices);
            _mesh.subMeshCount = faces.Length;
            for (int i = 0; i < faces.Length; i++) _mesh.SetTriangles(faces[i], i);
            _mesh.RecalculateNormals();
            transform.localScale = Vector3.one;
            GetComponent<MeshFilter>().sharedMesh = _mesh;
            GetComponent<MeshRenderer>().sharedMaterials = _strata;
            Ground = gameObject.AddComponent<MeshCollider>();
            Ground.sharedMesh = _mesh;
            Active = this;
        }

        private void OnDestroy()
        {
            if (Active == this) Active = null;
            if (_mesh) Destroy(_mesh);
        }
    }

    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateAfter(typeof(UnitOverlapResolutionSystem))]
    [UpdateBefore(typeof(TransformSystemGroup))]
    internal partial class BasinProjectionSystem : SystemBase
    {
        protected override void OnUpdate()
        {
            if (BasinSurface.Active && World == World.DefaultGameObjectInjectionWorld)
                Dependency = new ProjectGround().ScheduleParallel(Dependency);
        }

        [Unity.Burst.BurstCompile]
        [WithAll(typeof(UnitTag), typeof(SquadNavigation))]
        private partial struct ProjectGround : IJobEntity
        {
            private void Execute(ref LocalTransform transform)
            {
                transform.Position.y = BasinSurface.Height(transform.Position.xz);
            }
        }
    }
}
