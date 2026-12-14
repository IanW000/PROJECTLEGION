using System;
using System.Collections.Generic;
using System.Linq;
using ProjectLegion.Gameplay;
using Unity.Collections;
using Unity.Entities;
using Unity.Transforms;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.Universal;

namespace ProjectLegion.Showcase
{
    // Only the initial friendly roster is eligible for the pass. Never enumerate
    // arbitrary render entities (a drone may have multiple material children).
    public sealed class ShowcaseStage : MonoBehaviour
    {
        public Mesh drone;
        public Material visibility;
        public GameObject corridor;
        public MeshFilter[] scenery;
        public Entity[] Roster { get; private set; }
        private World _world;
        private RtsSelectionController _selection;
        private BeaconPass _pass;
        private Camera _camera;
        private DroneEncounter _encounter;

        private void OnEnable()
        {
            _camera = Camera.main;
            _selection = FindFirstObjectByType<RtsSelectionController>();
            _pass = new BeaconPass(this);
            RenderPipelineManager.beginCameraRendering += Begin;
        }

        private void OnDisable()
        {
            RenderPipelineManager.beginCameraRendering -= Begin;
            if (_selection) _selection.ExternalIndicators = false;
        }

        private void Update()
        {
            if (Roster != null) return;
            _world = World.DefaultGameObjectInjectionWorld;
            if (_world == null || !_world.IsCreated) return;
            var em = _world.EntityManager;
            using var query = em.CreateEntityQuery(typeof(SquadNavigation), typeof(UnitId), typeof(UnitTag));
            if (query.CalculateEntityCount() != 12) return;
            using var units = query.ToEntityArray(Allocator.Temp);
            var roster = units.ToArray().OrderBy(e => em.GetComponentData<UnitId>(e).Value).ToList();
            // UnitSpawnSystem's counter survives a scene reload. Keep this roster's
            // IDs disjoint from the scenario clones numbered from 13 onwards.
            for (int i = 0; i < roster.Count; i++)
                em.SetComponentData(roster[i], new UnitId { Value = (ulong)i + 1 });
            if (TryGetComponent(out _encounter))
            {
                Roster = roster.ToArray();
                _encounter.Deploy(_world, Roster);
                _selection.ExternalIndicators = true;
                return;
            }
            // Instantiate the linked group, including both baked render slots.
            for (int i = 0; i < 12; i++)
            {
                var e = em.Instantiate(roster[i]);
                em.SetComponentData(e, new UnitId { Value = (ulong)roster.Count + 1 });
                var t = em.GetComponentData<LocalTransform>(e);
                t.Position = new Unity.Mathematics.float3(-10 + i % 4 * 1.65f, 0, -16 + i / 4 * 1.65f);
                em.SetComponentData(e, t);
                roster.Add(e);
            }
            Roster = roster.ToArray();
            _selection.ExternalIndicators = true;
        }

        private void Begin(ScriptableRenderContext context, Camera camera)
        {
            if (camera != _camera || Roster == null || !_world.IsCreated) return;
            _pass.Gather(_world.EntityManager);
            camera.GetUniversalAdditionalCameraData().scriptableRenderer.EnqueuePass(_pass);
        }

        private sealed class BeaconPass : ScriptableRenderPass
        {
            private readonly ShowcaseStage _stage;
            private Matrix4x4[] _drones, _rings;
            private int _count, _selected;
            private readonly List<MeshFilter> _visible = new();
            private readonly Plane[] _planes = new Plane[6];
            public BeaconPass(ShowcaseStage stage)
            {
                _stage = stage;
                renderPassEvent = RenderPassEvent.BeforeRenderingTransparents;
            }

            public void Gather(EntityManager em)
            {
                if (_drones == null || _drones.Length < _stage.Roster.Length)
                {
                    _drones = new Matrix4x4[_stage.Roster.Length];
                    _rings = new Matrix4x4[_drones.Length];
                }
                _count = _selected = 0;
                foreach (var unit in _stage.Roster)
                {
                    if (!em.HasComponent<LocalToWorld>(unit) ||
                        (em.HasComponent<Combatant>(unit) && em.GetComponentData<Combatant>(unit) is { Melee: true } or { Tank: true } or { Air: true } or { Titan: true })) continue;
                    var transform = em.GetComponentData<LocalToWorld>(unit);
                    _drones[_count++] = transform.Value;
                    if (_stage._encounter || !em.IsComponentEnabled<UnitSelected>(unit)) continue;
                    Vector3 p = transform.Position;
                    _rings[_selected++] = Matrix4x4.TRS(p + Vector3.up * .055f,
                        BasinSurface.Tilt(p), Vector3.one * .68f);
                }
                if (_stage._encounter) _stage._encounter.Gather(_stage._camera);
                _visible.Clear();
                GeometryUtility.CalculateFrustumPlanes(_stage._camera, _planes);
                foreach (var filter in _stage.scenery)
                    if (filter && filter.gameObject.activeInHierarchy &&
                        GeometryUtility.TestPlanesAABB(_planes,filter.GetComponent<Renderer>().bounds))
                        _visible.Add(filter);
            }

            private sealed class Data { public BeaconPass Pass; }

            public override void RecordRenderGraph(RenderGraph graph, ContextContainer frame)
            {
                var resources = frame.Get<UniversalResourceData>();
                using var builder = graph.AddRasterRenderPass<Data>("Beacon visibility", out var data);
                data.Pass = this;
                builder.SetRenderAttachment(resources.activeColorTexture, 0, AccessFlags.ReadWrite);
                builder.SetRenderAttachmentDepth(resources.activeDepthTexture, AccessFlags.ReadWrite);
                builder.SetRenderFunc((Data d, RasterGraphContext context) => d.Pass.Draw(context.cmd));
            }

            private void Mask(RasterCommandBuffer cmd, int pass)
            {
                foreach (var f in _visible)
                    for (int i = 0; i < f.sharedMesh.subMeshCount; i++)
                        cmd.DrawMesh(f.sharedMesh, f.transform.localToWorldMatrix, _stage.visibility, i, pass);
            }

            private void Draw(RasterCommandBuffer cmd)
            {
                if (_count > 0) DrawFriends(cmd);
                _stage._encounter?.Draw(cmd, _stage._selection.IndicatorMesh);
            }

            private void DrawFriends(RasterCommandBuffer cmd)
            {
                Mask(cmd, 0);
                var mesh = _stage.drone;
                for (int i = 0; i < mesh.subMeshCount; i++)
                    cmd.DrawMeshInstanced(mesh, i, _stage.visibility, 1, _drones, _count);
                Mask(cmd, 2);
                if (_selected > 0 && _stage._selection.IndicatorMesh)
                    cmd.DrawMeshInstanced(_stage._selection.IndicatorMesh, 0, _stage.visibility, 3, _rings, _selected);
            }
        }
    }
}
