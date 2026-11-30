using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using NUnit.Framework;
using ProjectLegion.Gameplay;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;

namespace ProjectLegion.Showcase.Tests
{
    public sealed class ShowcaseCameraDirectorTests
    {
        private readonly List<GameObject> _objects = new List<GameObject>();

#if UNITY_EDITOR
        [Test]
        public void CapturePrefabLoadsPresetsAndManualShotHandsBackControl()
        {
            var prefab = UnityEditor.AssetDatabase.LoadAssetAtPath<GameObject>("Assets/Showcase/Presets/RtsCaptureRig.prefab");
            Assert.That(prefab, Is.Not.Null);
            var rig = Object.Instantiate(prefab);
            _objects.Add(rig);
            var setup = rig.GetComponent<ShowcaseCaptureSetup>();
            var director = rig.GetComponent<ShowcaseCameraDirector>();
            var (camera, controller) = CreateRig();
            var local = camera.transform.localPosition;
            Assign(setup, "_camera", camera);
            var focus = New("framing override").transform;
            focus.position = new Vector3(10f, 0f, 24f);
            Assign(setup, "_massiveLookAtTarget", focus);
            var presets = UnityEditor.AssetDatabase.LoadAssetAtPath<ShowcaseCapturePresets>("Assets/Showcase/Presets/RtsCapturePresets.asset");
            Assert.That(presets.Interaction.Duration, Is.InRange(5f, 8f));
            setup.PlayMassiveScale();
            Assert.That(director.IsPlaying, Is.True);
            Assert.That(controller.enabled, Is.False);
            Advance(director, presets.MassiveScale.BlendSeconds);
            Assert.That(Vector3.Distance(camera.transform.position, presets.MassiveScale.GetPose(focus.position, false).position), Is.LessThan(.001f));
            Advance(director, presets.MassiveScale.Duration);
            var end = camera.transform.position;
            Assert.That(Vector3.Distance(end, presets.MassiveScale.GetPose(focus.position, true).position), Is.LessThan(.001f));
            setup.PlayMassiveScale();
            Advance(director, presets.MassiveScale.BlendSeconds + presets.MassiveScale.Duration);
            Assert.That(Vector3.Distance(end, camera.transform.position), Is.LessThan(.001f));
            setup.UseManualRtsCamera();
            Assert.That(controller.enabled, Is.True);
            Assert.That(camera.transform.localPosition, Is.EqualTo(local));
            setup.PlayNavigationOverview();
            Assert.That(director.IsPlaying, Is.True);
            Advance(director, presets.Navigation.BlendSeconds + presets.Navigation.Duration);
            Assert.That(Vector3.Distance(camera.transform.position, presets.Navigation.GetPose(presets.Navigation.Focus, true).position), Is.LessThan(.001f));
            Advance(director, presets.Navigation.BlendSeconds);
            Assert.That(controller.enabled, Is.True);
        }

        [UnityTest]
        public IEnumerator FixedPresetSurvivesGameplayResetThenRestoresManualCamera()
        {
            var scene = UnityEditor.SceneManagement.EditorSceneManager.LoadSceneInPlayMode(
                "Assets/Gameplay/Scenes/RtsPrototype.unity", new LoadSceneParameters(LoadSceneMode.Additive));
            try
            {
                var world = World.DefaultGameObjectInjectionWorld;
                var spawner = world.GetExistingSystemManaged<UnitSpawnSystem>();
                var flags = BindingFlags.Instance | BindingFlags.NonPublic;
                var canReset = typeof(UnitSpawnSystem).GetProperty("CanReset", flags);
                var generation = typeof(UnitSpawnSystem).GetProperty("Generation", flags);
                float deadline = Time.realtimeSinceStartup + 15f;
                while (!(bool)canReset.GetValue(spawner) && Time.realtimeSinceStartup < deadline) yield return null;
                Assert.That(canReset.GetValue(spawner), Is.True);
                var controller = GameObject.Find("RTS Camera Rig").GetComponent<RtsCameraController>();
                var prefab = UnityEditor.AssetDatabase.LoadAssetAtPath<GameObject>("Assets/Showcase/Presets/RtsCaptureRig.prefab");
                var rig = Object.Instantiate(prefab);
                _objects.Add(rig);
                SceneManager.MoveGameObjectToScene(rig, scene);
                var setup = rig.GetComponent<ShowcaseCaptureSetup>();
                Assign(setup, "_camera", controller.GetComponentInChildren<Camera>());
                setup.PlayMassiveScale();
                var director = rig.GetComponent<ShowcaseCameraDirector>();
                Assert.That(director.IsPlaying, Is.True);
                object before = generation.GetValue(spawner);
                Assert.That(typeof(UnitSpawnSystem).GetMethod("RequestReset", flags).Invoke(spawner, new object[] { 100 }), Is.True);
                deadline = Time.realtimeSinceStartup + 10f;
                while (Equals(generation.GetValue(spawner), before) && Time.realtimeSinceStartup < deadline) yield return null;
                Assert.That(generation.GetValue(spawner), Is.Not.EqualTo(before));
                Assert.That(director.IsPlaying, Is.True);
                Assert.That(controller.enabled, Is.False);
                setup.UseManualRtsCamera();
                Assert.That(controller.enabled, Is.True);
            }
            finally
            {
                SceneManager.UnloadSceneAsync(scene);
            }
        }
#endif

        [TearDown]
        public void CleanUp()
        {
            for (int i = _objects.Count - 1; i >= 0; i--)
                if (_objects[i] != null) Object.DestroyImmediate(_objects[i]);
            _objects.Clear();
        }

        [Test]
        public void SingleShotInterpolatesPositionRotationAndEases()
        {
            var camera = New("camera").AddComponent<Camera>();
            var shot = CreateShot(0f, 16f);
            shot.End.rotation = Quaternion.Euler(0f, 90f, 0f);
            var director = Attach(camera, shot);
            director.Play();
            Advance(director, .5f);
            Advance(director, .5f);
            Assert.That(camera.transform.position.x, Is.EqualTo(2.5f).Within(.0001f));
            Assert.That(Quaternion.Angle(camera.transform.rotation, Quaternion.Euler(0f, 14.0625f, 0f)),
                Is.LessThan(.05f));
            Advance(director, 1.5f);
            Assert.That(camera.transform.position.x, Is.EqualTo(16f).Within(.0001f));
            Advance(director, .5f);
            Assert.That(director.IsPlaying, Is.False);
            Assert.That(camera.transform.position, Is.EqualTo(Vector3.zero));
        }

        [Test]
        public void SequenceBlendsIntoNextShotAndRestartRepeats()
        {
            var camera = New("camera").AddComponent<Camera>();
            var director = Attach(camera, CreateShot(0f, 8f), CreateShot(20f, 40f));
            director.Play();
            Advance(director, 2.5f);
            Assert.That(director.ShotIndex, Is.EqualTo(1));
            Assert.That(camera.transform.position.x, Is.EqualTo(8f));
            Advance(director, .25f);
            Assert.That(camera.transform.position.x, Is.EqualTo(14f));
            director.Play();
            Advance(director, 2.75f);
            Assert.That(camera.transform.position.x, Is.EqualTo(14f));
        }

        [Test]
        public void RtsControllerSurrendersAndRecoversItsCamera()
        {
            var (camera, controller) = CreateRig();
            Vector3 local = camera.transform.localPosition;
            var director = Attach(camera, CreateShot(2f, 20f));
            var competing = Attach(camera, CreateShot(2f, 20f));
            director.Play();
            Assert.That(controller.enabled, Is.False);
            competing.Play();
            Assert.That(competing.IsPlaying, Is.False);
            Advance(director, 1f);
            Assert.That(camera.transform.localPosition, Is.Not.EqualTo(local));
            director.enabled = false;
            Assert.That(director.IsPlaying, Is.False);
            Assert.That(controller.enabled, Is.True);
            Assert.That(camera.transform.localPosition, Is.EqualTo(local));
            Assert.That(Quaternion.Angle(camera.transform.localRotation, Quaternion.identity), Is.LessThan(.01f));
            competing.Play();
            Assert.That(competing.IsPlaying, Is.True);
            competing.Stop();
            Assert.That(controller.enabled, Is.True);
        }

        [Test]
        public void MissingCameraOrDestroyedTrackingTargetStopsSafely()
        {
            var unbound = Attach(null, CreateShot(1f, 2f));
            unbound.Play();
            Assert.That(unbound.IsPlaying, Is.False);
            var (camera, controller) = CreateRig();
            var target = New("target");
            var shot = CreateShot(3f, 3f);
            shot.Kind = ShowcaseShotKind.Tracking;
            shot.TrackingTarget = target.transform;
            var director = Attach(camera, shot);
            director.Play();
            target.transform.position = new Vector3(10f, 0f, 0f);
            Advance(director, 1f);
            Assert.That(camera.transform.position.x, Is.GreaterThan(12f));
            Object.DestroyImmediate(target);
            Advance(director, .01f);
            Assert.That(director.IsPlaying, Is.False);
            Assert.That(controller.enabled, Is.True);
            var fixedDirector = Attach(camera, CreateShot(1f, 2f));
            fixedDirector.Play();
            Object.DestroyImmediate(camera.gameObject);
            Advance(fixedDirector, .01f);
            Assert.That(fixedDirector.IsPlaying, Is.False);
        }

        [Test]
        public void TracksSelectedEcsCenterAndStopsWhenUnitsAreReplaced()
        {
            var previous = World.DefaultGameObjectInjectionWorld;
            using var world = new World("Showcase tracking test");
            World.DefaultGameObjectInjectionWorld = world;
            var camera = New("camera").AddComponent<Camera>();
            var shot = CreateShot(0f, 0f);
            shot.Kind = ShowcaseShotKind.Tracking;
            shot.TrackingSource = ShowcaseTrackingSource.SelectedUnits;
            var director = Attach(camera, shot);
            try
            {
                var manager = world.EntityManager;
                var a = manager.CreateEntity(typeof(UnitTag), typeof(UnitSelected), typeof(LocalToWorld));
                var b = manager.Instantiate(a);
                var excluded = manager.Instantiate(a);
                manager.SetComponentEnabled<UnitSelected>(excluded, false);
                manager.SetComponentData(a, AtX(0f));
                manager.SetComponentData(b, AtX(2f));
                manager.SetComponentData(excluded, AtX(100f));
                director.Play();
                Advance(director, .5f);
                manager.SetComponentData(a, AtX(8f));
                Advance(director, .5f);
                Assert.That(camera.transform.position.x, Is.InRange(3.8f, 4f));
                Assert.That(manager.GetComponentData<LocalToWorld>(a).Position.x, Is.EqualTo(8f));
                manager.DestroyEntity(a);
                Advance(director, .11f);
                Assert.That(director.Status, Is.EqualTo("Tracking target lost."));
                Assert.That(director.IsPlaying, Is.False);
            }
            finally
            {
                director.Stop();
                World.DefaultGameObjectInjectionWorld = previous;
            }
        }

        [UnityTest]
        public IEnumerator SceneUnloadReleasesTheDirectorAndRestoresExternalCamera()
        {
            var (camera, controller) = CreateRig();
            var director = Attach(camera, CreateShot(1f, 2f));
            var scene = SceneManager.CreateScene("Showcase camera unload test");
            SceneManager.MoveGameObjectToScene(director.gameObject, scene);
            director.Play();
            Assert.That(controller.enabled, Is.False);
            yield return SceneManager.UnloadSceneAsync(scene);
            Assert.That(director == null, Is.True);
            Assert.That(controller.enabled, Is.True);
            var next = Attach(camera, CreateShot(1f, 2f));
            next.Play();
            Assert.That(next.IsPlaying, Is.True);
        }

        private static LocalToWorld AtX(float x) => new LocalToWorld { Value = float4x4.Translate(new float3(x, 0f, 0f)) };

        private GameObject New(string name)
        {
            var obj = new GameObject(name);
            _objects.Add(obj);
            return obj;
        }

        private ShowcaseCameraShot CreateShot(float startX, float endX)
        {
            var start = New("start").transform;
            var end = New("end").transform;
            start.position = Vector3.right * startX;
            end.position = Vector3.right * endX;
            return new ShowcaseCameraShot { Kind = ShowcaseShotKind.Crane, Start = start, End = end, Duration = 2f };
        }

        private ShowcaseCameraDirector Attach(Camera camera, params ShowcaseCameraShot[] shots)
        {
            var director = New("director").AddComponent<ShowcaseCameraDirector>();
            Assign(director, "_camera", camera);
            Assign(director, "_shots", shots);
            return director;
        }

        private (Camera camera, RtsCameraController controller) CreateRig()
        {
            var rig = New("rig");
            rig.SetActive(false);
            var pivot = New("pivot").transform;
            pivot.SetParent(rig.transform);
            var camera = New("camera").AddComponent<Camera>();
            camera.transform.SetParent(pivot);
            camera.transform.localPosition = Vector3.back * 24f;
            var controller = rig.AddComponent<RtsCameraController>();
            Assign(controller, "_pitchPivot", pivot);
            Assign(controller, "_camera", camera);
            rig.SetActive(true);
            return (camera, controller);
        }

        private static void Assign(object instance, string field, object value) =>
            instance.GetType().GetField(field, BindingFlags.Instance | BindingFlags.NonPublic).SetValue(instance, value);

        private static void Advance(ShowcaseCameraDirector director, float seconds) =>
            typeof(ShowcaseCameraDirector).GetMethod("Advance", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(director, new object[] { seconds });
    }
}
