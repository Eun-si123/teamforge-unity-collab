using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.TestTools;

namespace EunSung.TeamForge.Tests
{
    public sealed partial class TeamForgeRealServerE2ETests
    {
        private const string TeammateId = "ci-teammate";

        // The whole way of an Inspector edit on a saved object (#1143): the
        // Scene's first share, Unity's own change events, the real Server, and
        // an Editor that joins later with the Scene as it was saved. Joining
        // later is this same Editor again; it is not a check on two PCs.
        [UnityTest]
        public IEnumerator RealServer_InspectorEditsOfASavedObjectReachAnEditorThatJoinsLater()
        {
            using (var live = new SavedSceneSession(() =>
            {
                new GameObject("Lamp", typeof(Light), typeof(TeamForgeComponentEditProbe));
                new GameObject("Door", typeof(MeshRenderer));
                new GameObject("Fence", typeof(TeamForgeComponentEditProbe));
            }))
            {
                var lamp = GameObject.Find("Lamp");
                var door = GameObject.Find("Door");
                yield return live.JoinTeammate();
                yield return live.Connect("ci-inspector-a");
                yield return Until(() => SharedRow(lamp) != null && SharedRow(door) != null, "the saved Scene to be shared");
                Assert.That(TeamForgeConnectionService.ComponentEditsAvailable, Is.True);

                // As a user does: select it, then change it in the Inspector.
                Selection.activeGameObject = lamp;
                for (var frame = 0; frame < 10; frame++) yield return null;
                Edit(lamp.GetComponent<TeamForgeComponentEditProbe>(), "speed", property => property.floatValue = 7.5f);
                Edit(lamp.GetComponent<TeamForgeComponentEditProbe>(), "target", property => property.objectReferenceValue = door);
                yield return Until(() => SharedRow(lamp)?.ComponentEdits != null, "the Server to confirm the script's values");
                Edit(lamp.GetComponent<Light>(), "m_Intensity", property => property.floatValue = 3.25f);
                // Also what only a Light has.
                Edit(lamp.GetComponent<Light>(), "m_CullingMask", property => property.intValue = 5);
                yield return Until(() => SharedRow(lamp) is { } lit && HasShared(lit.SceneId, lit.ObjectId, "m_Intensity", "3.25") &&
                    Array.Exists(lit.ComponentEdits, edit => edit.type.StartsWith("UnityEngine.Light,") && Array.Exists(edit.values, value => value.path == "m_CullingMask")), "the Server to confirm the Light");
                // Without a selection, as a script or an Editor tool does.
                Selection.activeObject = null;
                Edit(door.GetComponent<MeshRenderer>(), "m_SortingOrder", property => property.intValue = 12);
                yield return Until(() => SharedRow(door)?.ComponentEdits != null, "the Server to confirm the Renderer");

                // The lock on what was selected ends a moment later.
                yield return Until(() => !IsLocked(lamp), "the lock on the Lamp to end");
                var probe = lamp.GetComponent<TeamForgeComponentEditProbe>();
                live.SendAsTeammate(TeammateEdit(lamp, probe, "title", TeamForgeComponentEdits.Text, "from a teammate"));
                yield return Until(() => probe.title == "from a teammate", "a teammate's value");

                // Play Mode's own changes are nobody's, and a value that
                // arrives meanwhile is there afterwards.
                EditorSettings.enterPlayModeOptionsEnabled = true;
                EditorSettings.enterPlayModeOptions = EnterPlayModeOptions.DisableDomainReload;
                var duringPlay = TeammateEdit(lamp, probe, "title", TeamForgeComponentEdits.Text, "during Play Mode");
                var whileAway = TeammateEdit(lamp, probe, "large", TeamForgeComponentEdits.Integer, "42");
                var sceneId = SharedRow(lamp).SceneId;
                var lampId = SharedRow(lamp).ObjectId;
                yield return new EnterPlayMode(false);
                // Checked after Play Mode, so a failure cannot leave the Editor in it.
                var played = Application.isPlaying;
                var playedCopy = GameObject.Find("Lamp").GetComponent<TeamForgeComponentEditProbe>();
                using (var serialized = new SerializedObject(playedCopy))
                {
                    serialized.FindProperty("speed").floatValue = 99f;
                    serialized.ApplyModifiedProperties();
                }
                live.SendAsTeammate(duringPlay);
                for (var end = EditorApplication.timeSinceStartup + 3.0; EditorApplication.timeSinceStartup < end;) yield return null;
                var playedTitle = playedCopy.title;
                yield return new ExitPlayMode();
                Assert.That(played, Is.True);
                Assert.That(playedTitle, Is.EqualTo("from a teammate"), "a running game is left alone");
                lamp = GameObject.Find("Lamp");
                door = GameObject.Find("Door");
                probe = lamp.GetComponent<TeamForgeComponentEditProbe>();
                yield return Until(() => probe.title == "during Play Mode", "the value that arrived during Play Mode");
                Assert.That(probe.speed, Is.EqualTo(7.5f));
                Edit(probe, "hidden", property => property.intValue = 4);
                yield return Until(() => HasShared(sceneId, lampId, "hidden", "4"), "an edit after Play Mode");
                Assert.That(HasShared(sceneId, lampId, "speed", "7.5"), Is.True, "nothing from Play Mode was shared");

                // The connection goes and comes back: what was changed meanwhile
                // follows, and what a teammate changed is not undone by it.
                // Also for one that nobody looked at before.
                var fence = GameObject.Find("Fence").GetComponent<TeamForgeComponentEditProbe>();
                var (fenceScene, fenceId) = (SharedRow(fence.gameObject).SceneId, SharedRow(fence.gameObject).ObjectId);
                var onTheFence = TeammateEdit(fence.gameObject, fence, "title", TeamForgeComponentEdits.Text, "while away");
                yield return live.Leave();
                Edit(probe, "precise", property => property.doubleValue = 0.25);
                Edit(fence, "speed", property => property.floatValue = 2.5f);
                live.SendAsTeammate(whileAway);
                live.SendAsTeammate(onTheFence);
                for (var end = EditorApplication.timeSinceStartup + 1.0; EditorApplication.timeSinceStartup < end;) yield return null;
                yield return live.Connect("ci-inspector-a");
                yield return Until(() => probe.large == 42UL && HasShared(sceneId, lampId, "precise", "0.25"), "both changes after the reconnect");
                yield return Until(() => fence.title == "while away" && HasShared(fenceScene, fenceId, "speed", "2.5"), "both changes to the Fence");
                Assert.That(HasShared(fenceScene, fenceId, "title", "while away") && fence.speed == 2.5f, Is.True);

                yield return live.LeaveAndReopen();
                lamp = GameObject.Find("Lamp");
                door = GameObject.Find("Door");
                probe = lamp.GetComponent<TeamForgeComponentEditProbe>();
                Assert.That(probe.speed, Is.EqualTo(1f), "the file still has the old values");
                Assert.That(probe.target == null, Is.True);

                yield return live.Connect("ci-inspector-b");
                yield return Until(() => probe.speed == 7.5f && probe.target == door && probe.title == "during Play Mode" &&
                    Mathf.Approximately(lamp.GetComponent<Light>().intensity, 3.25f) && lamp.GetComponent<Light>().cullingMask == 5 &&
                    door.GetComponent<MeshRenderer>().sortingOrder == 12, "the shared values to arrive");
            }
        }

        // The same for new objects, and for Components added and removed.
        [UnityTest]
        public IEnumerator RealServer_NewObjectsAndComponentsReachAnEditorThatJoinsLater()
        {
            using (var live = new SavedSceneSession(() => new GameObject("Crate", typeof(TeamForgeComponentEditProbe), typeof(TeamForgeComponentEditOther), typeof(Light))))
            {
                var crate = GameObject.Find("Crate");
                yield return live.JoinTeammate();
                yield return live.Connect("ci-builder-a");
                yield return Until(() => SharedRow(crate) != null, "the saved Scene to be shared");

                Selection.activeGameObject = crate;
                for (var frame = 0; frame < 10; frame++) yield return null;
                var crateRow = SharedRow(crate);
                Undo.AddComponent<TeamForgeComponentEditProbe>(crate).title = "added";
                yield return Until(() => HasShared(crateRow.SceneId, crateRow.ObjectId, "title", "added"), "the added Component");
                Undo.DestroyObjectImmediate(crate.GetComponent<Light>());
                yield return Until(() => Array.Exists(SharedRow(crate).ComponentEdits, TeamForgeComponentEdits.IsRemoval), "the removed Light");
                Undo.DestroyObjectImmediate(crate.GetComponent<TeamForgeComponentEditOther>());
                yield return Until(() => Array.FindAll(SharedRow(crate).ComponentEdits, TeamForgeComponentEdits.IsRemoval).Length == 2, "the removed Component");

                // A script on a new object that refers to a new child with a mesh.
                var enemy = new GameObject("Enemy", typeof(TeamForgeComponentEditProbe), typeof(BoxCollider), typeof(Rigidbody));
                enemy.GetComponent<BoxCollider>().size = new Vector3(1f, 2f, 3f);
                var eye = new GameObject("Eye", typeof(MeshFilter), typeof(MeshRenderer), typeof(MeshCollider));
                eye.transform.SetParent(enemy.transform);
                var script = enemy.GetComponent<TeamForgeComponentEditProbe>();
                script.target = eye;
                script.anchor = eye.transform;
                script.speed = 12f;
                var mesh = Resources.GetBuiltinResource<Mesh>("Sphere.fbx");
                eye.GetComponent<MeshFilter>().sharedMesh = mesh;
                eye.GetComponent<MeshCollider>().sharedMesh = mesh;
                var material = eye.GetComponent<MeshRenderer>().sharedMaterial = AssetDatabase.GetBuiltinExtraResource<Material>("Default-Material.mat");
                Undo.RegisterCreatedObjectUndo(enemy, "Create Enemy");
                Selection.activeGameObject = enemy;
                yield return Until(() => SharedRow(enemy)?.ComponentEdits != null && SharedRow(eye)?.ComponentEdits != null, "the new objects");
                // One with a lot of values.
                var path = new Vector3[800];
                for (var index = 0; index < path.Length; index++) path[index] = new Vector3(index, 0.5f, -index);
                var road = new GameObject("Road", typeof(LineRenderer));
                road.GetComponent<LineRenderer>().positionCount = path.Length;
                road.GetComponent<LineRenderer>().SetPositions(path);
                Undo.RegisterCreatedObjectUndo(road, "Create Road");
                yield return Until(() => SharedRow(road)?.ComponentEdits != null, "the long path");

                yield return live.LeaveAndReopen();
                Assert.That(GameObject.Find("Enemy"), Is.Null);
                yield return live.Connect("ci-builder-b");
                yield return Until(() => GameObject.Find("Enemy") is { } found && found.GetComponent<TeamForgeComponentEditProbe>() is { } built &&
                    built.speed == 12f && built.target != null && GameObject.Find("Crate").GetComponents<MonoBehaviour>().Length == 2 &&
                    built.target.TryGetComponent<MeshFilter>(out var filter) && filter.sharedMesh == mesh &&
                    built.target.TryGetComponent<MeshCollider>(out var collider) && collider.sharedMesh == mesh &&
                    built.target.TryGetComponent<MeshRenderer>(out var renderer) && renderer.sharedMaterial == material &&
                    GameObject.Find("Road") is { } line && line.TryGetComponent<LineRenderer>(out var points) && points.positionCount == path.Length &&
                    points.GetPosition(path.Length - 1) == path[path.Length - 1], "everything to be built");
                enemy = GameObject.Find("Enemy");
                eye = enemy.transform.GetChild(0).gameObject;
                Assert.That(enemy.GetComponent<TeamForgeComponentEditProbe>().target, Is.EqualTo(eye));
                Assert.That(enemy.GetComponent<TeamForgeComponentEditProbe>().anchor, Is.EqualTo(eye.transform));
                Assert.That(eye.GetComponent<MeshFilter>().sharedMesh, Is.EqualTo(mesh));
                Assert.That(eye.GetComponent<MeshCollider>().sharedMesh, Is.EqualTo(mesh));
                Assert.That(enemy.GetComponent<BoxCollider>().size, Is.EqualTo(new Vector3(1f, 2f, 3f)));
                Assert.That(enemy.GetComponent<Rigidbody>(), Is.Not.Null);
                Assert.That(eye.GetComponent<MeshRenderer>().sharedMaterial, Is.EqualTo(material));
                Assert.That(GameObject.Find("Crate").GetComponent<Light>() == null, Is.True);
                Assert.That(Array.ConvertAll(GameObject.Find("Crate").GetComponents<TeamForgeComponentEditProbe>(), probe => probe.title),
                    Is.EqualTo(new[] { string.Empty, "added" }));

                // Building it was no edit of this Editor's, so it stays the same
                // object, also when the connection goes at once.
                var enemyId = SharedRow(enemy).ObjectId;
                yield return live.Leave();
                Assert.That(TeamForgeHierarchyIdentityRegistry.TryGetLogicalId(enemy, out var knownId) ? knownId : null, Is.EqualTo(enemyId));
                yield return live.Connect("ci-builder-b");
                yield return Until(() => TeamForgeHierarchySyncService.SnapshotReady, "the snapshot after leaving at once");
                for (var frame = 0; frame < 30; frame++) yield return null;
                Assert.That(SharedRow(enemy)?.ObjectId, Is.EqualTo(enemyId));

                // What a new object got while the connection was gone follows.
                yield return live.Leave();
                enemy.AddComponent<TeamForgeComponentEditOther>();
                Assert.That(TeamForgeHierarchyIdentityRegistry.TryGetLogicalId(enemy, out var keptId) ? keptId : null, Is.EqualTo(enemyId));
                yield return live.Connect("ci-builder-b");
                yield return Until(() => SharedRow(enemy)?.ComponentEdits is { } edits &&
                    Array.Exists(edits, edit => edit.whole && edit.type.Contains(nameof(TeamForgeComponentEditOther))), "the Component added meanwhile");
            }
        }

        // As a duplicate of an adjusted instance is.
        // A tool makes it, and it is in no file but the Scene. Teammates cannot have it.
        [UnityTest]
        public IEnumerator RealServer_AMeshThatIsOnlyInTheSceneStaysThere()
        {
            Mesh made = null;
            using (var live = new SavedSceneSession(() => GameObject.CreatePrimitive(PrimitiveType.Cube).name = "Box", delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-made-mesh");
                var box = GameObject.Find("Box");
                yield return Until(() => SharedRow(box) != null, "the Session");
                teammate.SceneId = SharedRow(box).SceneId;
                made = new Mesh { name = "Made", vertices = new[] { Vector3.zero, Vector3.right, Vector3.up }, triangles = new[] { 0, 1, 2 } };

                var rock = new GameObject("Rock", typeof(MeshFilter), typeof(MeshRenderer), typeof(MeshCollider));
                rock.GetComponent<MeshFilter>().sharedMesh = rock.GetComponent<MeshCollider>().sharedMesh = made;
                Undo.RegisterCreatedObjectUndo(rock, "Create Rock");
                string Shared(GameObject of, string path) => SharedRow(of) is { } row && teammate.Rows.TryGetValue(row.ObjectId, out var there)
                    ? there.componentEdits?.SelectMany(edit => edit.values).FirstOrDefault(value => value.path == path)?.value : null;
                Edit(rock.GetComponent<MeshRenderer>(), "m_SortingOrder", property => property.intValue = 3);
                Edit(rock.GetComponent<MeshCollider>(), "m_CookingOptions", property => property.intValue = 2);
                yield return Until(() => Shared(rock, "m_SortingOrder") == "3" && Shared(rock, "m_CookingOptions") == "2", "the new object");
                teammate.SetText(SharedRow(rock).ObjectId, typeof(MeshCollider), "m_CookingOptions", "6", Integer);
                yield return Until(() => (int)rock.GetComponent<MeshCollider>().cookingOptions == 6, "a teammate's value");
                Assert.That(rock.GetComponent<MeshFilter>().sharedMesh == made && rock.GetComponent<MeshCollider>().sharedMesh == made, Is.True);

                // In place of one that everyone has. Unity gives a new one the Mesh of the object.
                var collider = Undo.AddComponent<MeshCollider>(box);
                yield return Until(() => Shared(box, "m_Mesh")?.StartsWith("asset:") == true, "the Mesh everyone has");
                Undo.IncrementCurrentGroup();
                Edit(collider, "m_Mesh", property => property.objectReferenceValue = made);
                Edit(collider, "m_Convex", property => property.boolValue = true);
                yield return Until(() => Shared(box, "m_Convex") == "1", "the value beside it");
                teammate.SetText(SharedRow(box).ObjectId, typeof(MeshCollider), "m_CookingOptions", "6", Integer);
                yield return Until(() => (int)collider.cookingOptions == 6, "a teammate's next value");
                Assert.That(collider.sharedMesh == made, Is.True);
                Assert.That(teammate.Refusals, Is.Empty);
            }
            UnityEngine.Object.DestroyImmediate(made);
        }

        [UnityTest]
        public IEnumerator RealServer_AnAdjustedPrefabInstanceReachesAnEditorThatJoinsLater()
        {
            using (var live = new SavedSceneSession(() => new GameObject("World")))
            {
                var template = new GameObject("Crate", typeof(TeamForgeComponentEditProbe), typeof(BoxCollider), typeof(Rigidbody));
                var asset = PrefabUtility.SaveAsPrefabAsset(template, live.Folder + "/" + Guid.NewGuid().ToString("N") + ".prefab");
                UnityEngine.Object.DestroyImmediate(template);
                yield return live.JoinTeammate();
                yield return live.Connect("ci-prefab-a");
                yield return Until(() => SharedRow(GameObject.Find("World")) != null, "the saved Scene to be shared");

                var crate = (GameObject)PrefabUtility.InstantiatePrefab(asset);
                crate.name = "Adjusted";
                Edit(crate.GetComponent<TeamForgeComponentEditProbe>(), "speed", property => property.floatValue = 3f);
                Edit(crate.GetComponent<Rigidbody>(), "m_Mass", property => property.floatValue = 8f);
                crate.AddComponent<TeamForgeComponentEditOther>();
                Undo.RegisterCreatedObjectUndo(crate, "Duplicate");
                // What was added goes first, and values that changed after it.
                yield return Until(() => SharedRow(crate) is { Rigidbody: null, ComponentEdits: { Length: 3 } }, "the instance and its changes");
                Assert.That(Array.Find(SharedRow(crate).ComponentEdits, edit => !edit.whole).values.Length, Is.EqualTo(1), "only the override");

                yield return live.LeaveAndReopen();
                yield return live.Connect("ci-prefab-b");
                yield return Until(() => GameObject.Find("Adjusted") is { } found && found.GetComponent<TeamForgeComponentEditProbe>().speed == 3f &&
                    found.GetComponent<TeamForgeComponentEditOther>() != null, "the instance to be built");
                crate = GameObject.Find("Adjusted");
                Assert.That(PrefabUtility.GetCorrespondingObjectFromSource(crate), Is.EqualTo(asset));
                Assert.That(crate.GetComponent<Rigidbody>().mass, Is.EqualTo(8f));
                AssetDatabase.DeleteAsset(AssetDatabase.GetAssetPath(asset));
            }
        }

        // A Canvas, a Button with an Image and a Text, and an Event System, as
        // Unity's UI menu makes them.
        [UnityTest]
        public IEnumerator RealServer_NewUiObjectsReachAnEditorThatJoinsLater()
        {
            using (var live = new SavedSceneSession(() => new GameObject("World"), delayMilliseconds: 60))
            {
                yield return live.JoinTeammate();
                yield return live.Connect("ci-ui-a");
                yield return Until(() => SharedRow(GameObject.Find("World")) != null, "the saved Scene to be shared");

                var canvas = new GameObject("Canvas", typeof(Canvas), Ui("CanvasScaler"), Ui("GraphicRaycaster"));
                canvas.GetComponent<Canvas>().renderMode = RenderMode.ScreenSpaceOverlay;
                canvas.layer = LayerMask.NameToLayer("UI");
                var button = new GameObject("Button", typeof(RectTransform), Ui("Image"), Ui("Button"));
                button.transform.SetParent(canvas.transform, false);
                ((RectTransform)button.transform).anchoredPosition = new Vector2(30f, -40f);
                ((RectTransform)button.transform).sizeDelta = new Vector2(160f, 30f);
                var label = new GameObject("Label", typeof(RectTransform), Ui("Text"));
                label.transform.SetParent(button.transform, false);
                using (var image = new SerializedObject(button.GetComponent(Ui("Image"))))
                {
                    image.FindProperty("m_Color").colorValue = Color.red;
                    image.FindProperty("m_Sprite").objectReferenceValue = AssetDatabase.GetBuiltinExtraResource<Sprite>("UI/Skin/UISprite.psd");
                    image.FindProperty("m_Type").intValue = 1;
                    image.ApplyModifiedPropertiesWithoutUndo();
                }
                using (var logic = new SerializedObject(button.GetComponent(Ui("Button"))))
                {
                    logic.FindProperty("m_TargetGraphic").objectReferenceValue = button.GetComponent(Ui("Image"));
                    logic.ApplyModifiedPropertiesWithoutUndo();
                }
                using (var text = new SerializedObject(label.GetComponent(Ui("Text"))))
                {
                    text.FindProperty("m_Text").stringValue = "시작";
                    text.ApplyModifiedPropertiesWithoutUndo();
                }
                Undo.RegisterCreatedObjectUndo(canvas, "Create Button");
                var events = new GameObject("EventSystem", Ui("EventSystems.EventSystem"), Ui("EventSystems.StandaloneInputModule"));
                Undo.RegisterCreatedObjectUndo(events, "Create EventSystem");
                Selection.activeGameObject = button;
                yield return Until(() => Array.TrueForAll(new[] { canvas, button, label, events }, item => SharedRow(item)?.ComponentEdits != null), "the new UI");

                // Resizing in the Inspector is an ordinary move.
                var before = TeamForgeTransformSyncService.CurrentRevision;
                ((RectTransform)button.transform).sizeDelta = new Vector2(200f, 50f);
                yield return Until(() => TeamForgeTransformSyncService.CurrentRevision > before, "the new size");
                // Also of an object that was no UI before, and is not selected.
                var world = GameObject.Find("World");
                Undo.AddComponent(world, Ui("Image"));
                yield return Until(() => SharedRow(world)?.ComponentEdits != null, "the Image");
                Edit(world.transform, "m_SizeDelta", property => property.vector2Value = new Vector2(30f, 60f));
                yield return Until(() => SharedRow(world).Transform is { HasRectLayout: true } place && place.SizeDelta == new Vector2(30f, 60f), "the size of the Image");
                // Unity gives one with a Sprite Renderer another size than other objects.
                var sign = new GameObject("Sign", typeof(SpriteRenderer));
                Undo.RegisterCreatedObjectUndo(sign, "Create");
                yield return Until(() => SharedRow(sign)?.ComponentEdits != null, "the Sprite Renderer");
                Undo.AddComponent(sign, Ui("Text"));
                var signSize = ((RectTransform)sign.transform).sizeDelta;
                yield return Until(() => signSize == new Vector2(100f, 100f) ||
                    (SharedRow(sign).Transform is { HasRectLayout: true } place && place.SizeDelta == signSize), "the size Unity gave it");
                // And one that was resized before anyone could be told.
                var board = new GameObject("Board");
                Undo.RegisterCreatedObjectUndo(board, "Create");
                yield return Until(() => SharedRow(board) != null, "the new object");
                Undo.AddComponent(board, Ui("Image"));
                yield return Until(() => SharedRow(board)?.ComponentEdits != null, "its Image");
                Assert.That(SharedRow(board).Transform.HasRectLayout, Is.False, "nobody changed its layout yet");
                yield return live.Drop();
                Edit(board.transform, "m_SizeDelta", property => property.vector2Value = new Vector2(40f, 20f));
                yield return live.Connect("ci-ui-a");
                yield return Until(() => SharedRow(board)?.Transform is { HasRectLayout: true } place && place.SizeDelta == new Vector2(40f, 20f), "the size set without a connection");

                yield return live.LeaveAndReopen();
                yield return live.Connect("ci-ui-b");
                yield return Until(() => GameObject.Find("Canvas/Button/Label") is { } found && found.GetComponent(Ui("Text")) != null &&
                    GameObject.Find("EventSystem") is { } module && module.GetComponents<MonoBehaviour>().Length == 2, "the UI to be built");
                canvas = GameObject.Find("Canvas");
                button = GameObject.Find("Canvas/Button");
                Assert.That(canvas.GetComponent<Canvas>().renderMode, Is.EqualTo(RenderMode.ScreenSpaceOverlay));
                Assert.That(canvas.GetComponent(Ui("GraphicRaycaster")), Is.Not.Null);
                Assert.That(canvas.layer, Is.EqualTo(LayerMask.NameToLayer("UI")));
                Assert.That(((RectTransform)button.transform).sizeDelta, Is.EqualTo(new Vector2(200f, 50f)));
                Assert.That(((RectTransform)button.transform).anchoredPosition, Is.EqualTo(new Vector2(30f, -40f)));
                Assert.That((GameObject.Find("World").transform as RectTransform)?.sizeDelta, Is.EqualTo(new Vector2(30f, 60f)));
                using (var image = new SerializedObject(button.GetComponent(Ui("Image"))))
                {
                    Assert.That(image.FindProperty("m_Color").colorValue, Is.EqualTo(Color.red));
                    Assert.That(image.FindProperty("m_Sprite").objectReferenceValue,
                        Is.EqualTo(AssetDatabase.GetBuiltinExtraResource<Sprite>("UI/Skin/UISprite.psd")));
                }
                using (var logic = new SerializedObject(button.GetComponent(Ui("Button"))))
                    Assert.That(logic.FindProperty("m_TargetGraphic").objectReferenceValue, Is.EqualTo(button.GetComponent(Ui("Image"))));
                using (var text = new SerializedObject(GameObject.Find("Canvas/Button/Label").GetComponent(Ui("Text"))))
                    Assert.That(text.FindProperty("m_Text").stringValue, Is.EqualTo("시작"));
                Assert.That(canvas.GetComponentsInChildren<CanvasRenderer>().Length, Is.EqualTo(2), "one for each graphic");

                // Into the world, without being selected: it keeps the size of what it was shown on, and so has everyone.
                // That is a camera with a picture of its own here, since a test Editor can be without a Game view.
                var film = new RenderTexture(320, 200, 0);
                var view = new GameObject("View", typeof(Camera)).GetComponent<Camera>();
                view.targetTexture = film;
                var shown = canvas.GetComponent<Canvas>();
                (shown.renderMode, shown.worldCamera) = (RenderMode.ScreenSpaceCamera, view);
                var frame = (RectTransform)canvas.transform;
                yield return Until(() =>
                {
                    Canvas.ForceUpdateCanvases();
                    return frame.sizeDelta == new Vector2(320f, 200f);
                }, "the size of the picture");
                Selection.activeObject = null;
                Edit(shown, "m_RenderMode", property => property.intValue = (int)RenderMode.WorldSpace);
                Assert.That(frame.sizeDelta, Is.EqualTo(new Vector2(320f, 200f)));
                yield return Until(() => SharedRow(canvas).Transform is { HasRectLayout: true } place && place.SizeDelta == frame.sizeDelta &&
                    place.AnchoredPosition == frame.anchoredPosition3D, "the size and place of the Canvas in the world");
                view.targetTexture = null;
                UnityEngine.Object.DestroyImmediate(film);
            }
        }

        // By name, so a Project without the UI package can still build these tests.
        private static Type Ui(string name) => Type.GetType("UnityEngine." + (name.Contains(".") ? name : "UI." + name) + ", UnityEngine.UI", throwOnError: true);

        // A saved Scene shared through the real Server with a teammate, who
        // keeps the Session going while this Editor is away.
        private sealed class SavedSceneSession : IDisposable
        {
            private readonly TeamForgeConnectionSettings _settings = TeamForgeConnectionService.Settings;
            private readonly SettingsSnapshot _previousSettings;
            private readonly string _path;
            private readonly string _sessionId = "ci-components-" + Guid.NewGuid().ToString("N").Substring(0, 12);
            private readonly bool _playOptionsEnabled = EditorSettings.enterPlayModeOptionsEnabled;
            private readonly EnterPlayModeOptions _playOptions = EditorSettings.enterPlayModeOptions;
            private readonly SlowLink _link;
            internal bool Paused { set => _link.Paused = value; }
            internal bool LosesAnswers { set => _link.LosesAnswers = value; }
            internal string BreaksBefore { set => _link.BreaksBefore = value; }
            private readonly PackagedProject _packaged;
            // One left by a test that failed while it waited.
            internal static SavedSceneSession Open { get; private set; }

            internal ProtocolTeammate Teammate { get; } = new ProtocolTeammate(TeammateId);

            internal string Folder => TemporaryFolder;

            internal SavedSceneSession(Action build, int delayMilliseconds = 0)
            {
                if (Array.IndexOf(Environment.GetCommandLineArgs(), "-teamforgeCiE2E") < 0)
                    Assert.Ignore("Real-server E2E is enabled only by the GitHub Actions Unity workflow.");
                TeamForgeConnectionService.Disconnect();
                Selection.activeObject = null;
                _previousSettings = new SettingsSnapshot(_settings);
                EnsureTemporaryFolder();
                _path = $"{TemporaryFolder}/{Guid.NewGuid():N}.unity";
                var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                // A test that failed can have left some, and one saved in the place of such a Scene is not a new one.
                foreach (var left in AssetDatabase.FindAssets("t:Scene", new[] { TemporaryFolder })) AssetDatabase.DeleteAsset(AssetDatabase.GUIDToAssetPath(left));
                build();
                Assert.That(EditorSceneManager.SaveScene(scene, _path), Is.True);
                if (IsPackagedHost) _packaged = new PackagedProject(_path, _sessionId);
                EditorSceneManager.OpenScene(_path, OpenSceneMode.Single);
                if (delayMilliseconds != 0) _link = new SlowLink(delayMilliseconds);
                Open = this;
            }

            internal string ProjectId => _packaged?.Id ?? "ci-e2e-project";
            internal string SessionId => _sessionId;

            internal IEnumerator JoinTeammate() => Join(Teammate);

            internal IEnumerator Join(ProtocolTeammate teammate) => teammate.Join(ProjectId, _sessionId);

            internal void SendAsTeammate(HierarchyOperationMessage message) => Teammate.Send(message);

            internal IEnumerator Connect(string userId, string serverAddress = null) => ConnectTo(serverAddress ?? _link?.Address ?? "http://127.0.0.1:" + EditorPort, ProjectId, _sessionId, userId);

            internal static IEnumerator ConnectTo(string address, string projectId, string sessionId, string userId)
            {
                var settings = TeamForgeConnectionService.Settings;
                settings.ServerAddress = address;
                settings.RealtimePath = "ws";
                settings.UserName = userId;
                settings.UserId = userId;
                settings.ProjectId = projectId;
                settings.SessionId = sessionId;
                settings.AuthenticationToken = string.Empty;
                settings.ConnectionTimeoutSeconds = 10;
                settings.AutoReconnect = false;
                settings.ResumeAfterAssemblyReload = false;
                settings.SaveSettings();
                TeamForgeConnectionService.Connect();
                yield return Until(() => TeamForgeConnectionService.State == TeamForgeConnectionState.Connected, userId + " to connect");
                if (IsPackagedHost) PackagedProject.Confirm();
            }

            // As a Wi-Fi that drops.
            internal IEnumerator Drop()
            {
                _link.Break();
                yield return Until(() => TeamForgeConnectionService.State != TeamForgeConnectionState.Connected, "the connection to be gone");
            }

            internal IEnumerator Leave()
            {
                TeamForgeConnectionService.Disconnect();
                yield return Until(() => TeamForgeConnectionService.State == TeamForgeConnectionState.Disconnected, "this Editor to leave");
            }

            // Without saving, so the file has what it had at first.
            internal IEnumerator LeaveAndReopen()
            {
                yield return Leave();
                EditorSceneManager.OpenScene(_path, OpenSceneMode.Single);
            }

            // Nothing is on its way any more, and this Scene, the teammate and
            // someone who joins now all have the same Hierarchy.
            private static Dictionary<string, TeamForgeHierarchyObjectRecord> RowsOf(ProtocolTeammate teammate, UnityEngine.SceneManagement.Scene scene)
            {
                var sceneId = AssetDatabase.AssetPathToGUID(scene.path);
                return teammate.Rows.Where(pair => pair.Value.sceneId == sceneId).ToDictionary(pair => pair.Key, pair => pair.Value);
            }

            internal IEnumerator UntilSameAsServer(UnityEngine.SceneManagement.Scene scene)
            {
                var deadline = EditorApplication.timeSinceStartup + 40.0;
                var since = EditorApplication.timeSinceStartup;
                var difference = "not compared yet";
                while (EditorApplication.timeSinceStartup < deadline && EditorApplication.timeSinceStartup < since + 1.0)
                {
                    yield return null;
                    difference = !Teammate.IsAnswered ? "the teammate waits for an answer"
                        : TeamForgeHierarchySyncService.HasPendingOperation || TeamForgeHierarchySyncService.HasUnsentComponents ? "this Editor has more to send" : DifferenceFrom(RowsOf(Teammate, scene), scene);
                    if (difference != null) since = EditorApplication.timeSinceStartup;
                }
                Assert.That(difference, Is.Null, $"{TeamForgeConnectionService.State} {TeamForgeHierarchySyncService.Status}");
                using (var late = new ProtocolTeammate("ci-late"))
                {
                    yield return late.Join(ProjectId, _sessionId);
                    Assert.That(late.Rows.Count, Is.EqualTo(Teammate.Rows.Count));
                    foreach (var row in late.Rows.Values)
                        Assert.That(JsonUtility.ToJson(Teammate.Rows[row.objectId]), Is.EqualTo(JsonUtility.ToJson(row)), row.name);
                }
            }

            public void Dispose()
            {
                Open = null;
                TeamForgeHierarchySyncService.LargeSceneObjects = 500;
                Teammate.Dispose();
                EditorSettings.enterPlayModeOptionsEnabled = _playOptionsEnabled;
                EditorSettings.enterPlayModeOptions = _playOptions;
                Selection.activeObject = null;
                TeamForgeConnectionService.Disconnect();
                _link?.Dispose();
                _packaged?.Dispose();
                _previousSettings.Restore(_settings);
                _settings.SaveSettings();
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                AssetDatabase.DeleteAsset(_path);
                RemoveTemporaryFolderIfEmpty();
            }
        }

        private static void Edit(UnityEngine.Object component, string path, Action<SerializedProperty> change)
        {
            using (var serialized = new SerializedObject(component))
            {
                change(serialized.FindProperty(path));
                Assert.That(serialized.ApplyModifiedProperties(), Is.True, path);
            }
        }

        private static TeamForgeHierarchyRegistry SharedRows =>
            (TeamForgeHierarchyRegistry)typeof(TeamForgeHierarchySyncService).GetField("Authoritative",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic).GetValue(null);

        private static TeamForgeHierarchyState SharedRow(GameObject target) =>
            TeamForgeObjectIdentity.TryGetCollaborativeObjectId(target, out var objectId) &&
            SharedRows.TryGet(AssetDatabase.AssetPathToGUID(target.scene.path), objectId, out var state) ? state : null;

        private static bool HasShared(string sceneId, string objectId, string path, string value) =>
            SharedRows.TryGet(sceneId, objectId, out var state) && state.ComponentEdits != null &&
            Array.Exists(state.ComponentEdits, edit => Array.Exists(edit.values, item => item.path == path && item.value == value));

        private static bool IsLocked(GameObject target) => SharedRow(target) is { } row &&
            TeamForgeAuthorityView.Current.Locks.TryGet(row.SceneId, row.ObjectId, out _);

        // Adding one says anew what all of its type have, also what a teammate changed in the first a moment before.
        [UnityTest]
        public IEnumerator RealServer_ASecondComponentLeavesWhatATeammateChangedInTheFirst()
        {
            using (var live = new SavedSceneSession(() => new GameObject("Crate", typeof(TeamForgeComponentEditProbe)), 20))
            {
                yield return live.JoinTeammate();
                yield return live.Connect("ci-second-a");
                var crate = GameObject.Find("Crate");
                var first = crate.GetComponent<TeamForgeComponentEditProbe>();
                yield return Until(() => SharedRow(crate) != null, "the saved Scene to be shared");
                Selection.activeGameObject = crate;
                // It comes a while after that, and a teammate's edit is refused until it ends.
                yield return Until(() => IsLocked(crate), "the lock on the Crate");
                Selection.activeObject = null;
                yield return Until(() => !IsLocked(crate), "the lock on the Crate to end");

                live.Paused = true;
                live.SendAsTeammate(TeammateEdit(crate, first, "speed", TeamForgeComponentEdits.Number, "9"));
                for (var end = EditorApplication.timeSinceStartup + 0.5; EditorApplication.timeSinceStartup < end;) yield return null;
                Edit(first, "title", property => property.stringValue = "mine");
                Undo.AddComponent<TeamForgeComponentEditProbe>(crate).title = "second";
                for (var end = EditorApplication.timeSinceStartup + 0.5; EditorApplication.timeSinceStartup < end;) yield return null;
                live.Paused = false;

                bool Has(int index, string path, string value) => SharedRow(crate)?.ComponentEdits is { } edits &&
                    Array.Exists(edits, edit => edit.index == index && edit.count == 2 && Array.Exists(edit.values, item => item.path == path && item.value == value));
                yield return Until(() => Has(0, "speed", "9") && Has(0, "title", "mine") && Has(1, "title", "second"), "both Components with everyone's values");
                Assert.That(first.speed, Is.EqualTo(9f));
                Assert.That(first.title, Is.EqualTo("mine"));
                Assert.That(crate.GetComponents<TeamForgeComponentEditProbe>().Select(probe => probe.title), Is.EqualTo(new[] { "mine", "second" }));
                Assert.That(live.Teammate.Refusals, Is.Empty);
            }
        }

        // The Session has values of fields that the script does not have any more.
        [UnityTest]
        public IEnumerator RealServer_AValueFindsItsFieldUnderItsNewNameAndOneOfARemovedFieldIsNoNews()
        {
            var isAsForTeammates = TeamForgeScriptFields.IsAsForTeammates;
            bool IsListed() => TeamForgeDifferences.Items.Any(item => item.english.Contains("'Walker'"));
            using (var live = new SavedSceneSession(() => new GameObject("Walker", typeof(TeamForgeRenamedFieldProbe))))
            {
                try
                {
                    TeamForgeScriptFields.IsAsForTeammates = _ => true;
                    yield return live.JoinTeammate();
                    yield return live.Connect("ci-fields-a");
                    var walker = GameObject.Find("Walker").GetComponent<TeamForgeRenamedFieldProbe>();
                    yield return Until(() => SharedRow(walker.gameObject) != null, "the saved Scene to be shared");
                    var edit = TeammateEdit(walker.gameObject, walker, "pace", TeamForgeComponentEdits.Number, "4");
                    TeamForgeComponentValueDto Value(string path, string kind, string value) => new TeamForgeComponentValueDto { path = path, kind = kind, value = value };
                    edit.componentEdits[0].values = edit.componentEdits[0].values.Concat(new[]
                    {
                        Value("stops.Array.size", TeamForgeComponentEdits.Integer, "1"), Value("stops.Array.data[0]", TeamForgeComponentEdits.Text, "Mill"),
                        Value("title", TeamForgeComponentEdits.Text, "theirs"), Value("mood", TeamForgeComponentEdits.Integer, "2"),
                        Value("stats.power", TeamForgeComponentEdits.Number, "3"),
                    }).ToArray();
                    live.SendAsTeammate(edit);
                    yield return Until(() => walker.title == "theirs", "the teammate's values");
                    Assert.That(walker.stride, Is.EqualTo(4f));
                    Assert.That(walker.places, Is.EqualTo(new[] { "Mill" }));
                    Assert.That(IsListed(), Is.False);

                    Edit(walker, "stride", property => property.floatValue = 6f);
                    yield return Until(() => HasShared(SharedRow(walker.gameObject).SceneId, SharedRow(walker.gameObject).ObjectId, "stride", "6"), "the new name");
                    yield return live.LeaveAndReopen();
                    yield return live.Connect("ci-fields-b");
                    yield return Until(() => GameObject.Find("Walker").GetComponent<TeamForgeRenamedFieldProbe>().title == "theirs", "the values again");
                    walker = GameObject.Find("Walker").GetComponent<TeamForgeRenamedFieldProbe>();
                    Assert.That(walker.stride, Is.EqualTo(6f), "Not the one from before.");
                    Assert.That(walker.places, Is.EqualTo(new[] { "Mill" }));
                    Assert.That(IsListed(), Is.False);

                    // The class of the script had another name when a teammate changed this.
                    var type = TeamForgeComponentProperties.TypeNameOf(typeof(TeamForgeRenamedFieldProbe));
                    var former = type.Replace("Renamed", "Former");
                    TeamForgeScriptClasses.Note(new Dictionary<string, string> { ["script"] = former }, new Dictionary<string, string> { ["script"] = type });
                    edit = TeammateEdit(walker.gameObject, walker, "title", TeamForgeComponentEdits.Text, "earlier");
                    edit.componentEdits[0].type = former;
                    edit.componentEdits[0].values = edit.componentEdits[0].values.Append(Value("places.Array.data[0]", TeamForgeComponentEdits.Text, "Dam")).ToArray();
                    live.SendAsTeammate(edit);
                    yield return Until(() => HasShared(SharedRow(walker.gameObject).SceneId, SharedRow(walker.gameObject).ObjectId, "title", "earlier"), "the values under the earlier name");
                    for (var frame = 0; frame < 10; frame++) yield return null;
                    Assert.That(walker.title, Is.EqualTo("theirs"), "What has the new name was said later.");
                    Assert.That(walker.places, Is.EqualTo(new[] { "Dam" }));
                    Assert.That(IsListed(), Is.False);

                    // With another version of the script than teammates it is news.
                    TeamForgeScriptFields.IsAsForTeammates = _ => false;
                    live.SendAsTeammate(TeammateEdit(walker.gameObject, walker, "mood", TeamForgeComponentEdits.Integer, "3"));
                    yield return Until(() => IsListed(), "what could not be put in here");
                    Assert.That(live.Teammate.Refusals, Is.Empty);
                }
                finally { TeamForgeScriptFields.IsAsForTeammates = isAsForTeammates; }
            }
        }

        // A teammate's Component comes in the very frame in which a tool changes another one of that object.
        [UnityTest]
        [Category("Trial")] public IEnumerator RealServer_AValueChangedAsATeammatesComponentArrivesIsShared()
        {
            using (var live = new SavedSceneSession(() => new GameObject("Gate", typeof(TeamForgeComponentEditProbe)), delayMilliseconds: 60))
            {
                yield return live.JoinTeammate();
                yield return live.Connect("ci-same-frame");
                yield return Until(() => SharedRow(GameObject.Find("Gate")) != null, "the saved Scene to be shared");
                var gate = GameObject.Find("Gate");
                var row = SharedRow(gate);
                var probe = gate.GetComponent<TeamForgeComponentEditProbe>();
                foreach (var type in new[] { typeof(SpringJoint), typeof(TeamForgeComponentEditOther), typeof(AudioSource), typeof(WindZone) })
                {
                    var count = 0;
                    void Change()
                    {
                        if (gate.GetComponent(type) != null) return;
                        Undo.RecordObject(probe, "Count");
                        probe.title = $"{type.Name} {++count}";
                    }
                    // Before TeamForge's own turn in each frame.
                    var others = EditorApplication.update;
                    EditorApplication.update = (EditorApplication.CallbackFunction)Delegate.Combine((EditorApplication.CallbackFunction)Change, others);
                    try
                    {
                        live.Teammate.AddComponent(row.ObjectId, type);
                        yield return Until(() => gate.GetComponent(type) != null, "the teammate's " + type.Name);
                    }
                    finally { EditorApplication.update -= Change; }
                    yield return Until(() => HasShared(row.SceneId, row.ObjectId, "title", $"{type.Name} {count}"), "the last value");
                }
                yield return live.UntilSameAsServer(gate.scene);
                Assert.That(live.Teammate.Refusals, Is.Empty);
            }
        }

        [UnityTest]
        [Category("Trial")] public IEnumerator RealServer_WhatRefersToAComponentFindsItWhereverItIsNow()
        {
            using (var live = new SavedSceneSession(() =>
            {
                foreach (var name in new[] { "Mine", "Theirs" })
                {
                    var pair = new GameObject(name);
                    foreach (var title in new[] { "first", "second" }) pair.AddComponent<TeamForgeComponentEditProbe>().title = title;
                    new GameObject(name + " gate").AddComponent<TeamForgeComponentEditOther>().friend = pair.GetComponents<TeamForgeComponentEditProbe>()[1];
                }
                new GameObject("Old gate").AddComponent<TeamForgeComponentEditOther>().friend = GameObject.Find("Mine").GetComponents<TeamForgeComponentEditProbe>()[0];
                new GameObject("Later");
                new GameObject("Later gate", typeof(TeamForgeComponentEditOther));
            }))
            {
                yield return live.JoinTeammate();
                yield return live.Connect("ci-refers-a");
                yield return Until(() => SharedRow(GameObject.Find("Later gate")) != null, "the saved Scene to be shared");
                TeamForgeComponentEditOther Gate(string name) => GameObject.Find(name + " gate").GetComponent<TeamForgeComponentEditOther>();
                var type = TeamForgeComponentProperties.TypeNameOf(typeof(TeamForgeComponentEditProbe));
                string First(string name) => "component:" + SharedRow(GameObject.Find(name)).ObjectId + "|0|" + type;
                HierarchyOperationMessage Only(string name, string title)
                {
                    var target = GameObject.Find(name);
                    var message = TeammateEdit(target, Gate("Later"), "title", TeamForgeComponentEdits.Text, title);
                    message.componentEdits[0].type = type;
                    message.componentEdits[0].whole = true;
                    return message;
                }
                HierarchyOperationMessage Removal(string name)
                {
                    var message = Only(name, string.Empty);
                    message.componentEdits[0] = TeamForgeComponentEdits.RemovalOf(type);
                    return message;
                }

                bool Says(string name, string reference) => SharedRow(Gate(name).gameObject) is { } gate && HasShared(gate.SceneId, gate.ObjectId, "friend", reference);

                // Removed here: the one that stays is the first of its type now, and what referred to
                // the other must not come to refer to this one for teammates. Also when it is undone.
                Undo.IncrementCurrentGroup();
                Undo.DestroyObjectImmediate(GameObject.Find("Mine").GetComponents<TeamForgeComponentEditProbe>()[0]);
                yield return Until(() => Says("Mine", First("Mine")) && Says("Old", string.Empty), "what the gates refer to now");
                Assert.That(Gate("Mine").friend.title, Is.EqualTo("second"));
                Undo.PerformUndo();
                yield return Until(() => Says("Mine", First("Mine").Replace("|0|", "|1|")) && Says("Old", First("Mine")), "the gates to refer to both again");
                Assert.That(Gate("Old").friend.title, Is.EqualTo("first"));
                Undo.PerformRedo();
                yield return Until(() => Says("Mine", First("Mine")) && Says("Old", string.Empty), "the gates after it was removed again");

                // Removed by a teammate. This Editor knew what its gate referred to.
                Selection.activeGameObject = Gate("Theirs").gameObject;
                yield return Until(() => IsLocked(Gate("Theirs").gameObject), "the lock on the gate");
                Selection.activeObject = null;
                yield return Until(() => !IsLocked(Gate("Theirs").gameObject), "the lock on the gate to end");
                live.SendAsTeammate(Only("Theirs", "second"));
                yield return Until(() => GameObject.Find("Theirs").GetComponents<TeamForgeComponentEditProbe>().Length == 1, "the teammate's removal");
                live.SendAsTeammate(TeammateEdit(Gate("Theirs").gameObject, Gate("Theirs"), "friend", TeamForgeComponentEdits.Reference, First("Theirs")));
                yield return Until(() => Gate("Theirs").friend != null, "the gate to refer to the one that stayed");
                Assert.That(Gate("Theirs").friend.title, Is.EqualTo("second"));
                // What it was before is not this Editor's change, so the next choice is theirs as well.
                foreach (var next in new[] { "Mine", "Theirs" })
                {
                    live.SendAsTeammate(TeammateEdit(Gate("Theirs").gameObject, Gate("Theirs"), "friend", TeamForgeComponentEdits.Reference, First(next)));
                    yield return Until(() => Gate("Theirs").friend != null && Gate("Theirs").friend.gameObject.name == next, "the teammate's next choice, " + next);
                }

                // The teammate removes it, clears the field, and drags the new one in.
                live.SendAsTeammate(Removal("Theirs"));
                yield return Until(() => GameObject.Find("Theirs").GetComponent<TeamForgeComponentEditProbe>() == null, "the second removal");
                live.SendAsTeammate(TeammateEdit(Gate("Theirs").gameObject, Gate("Theirs"), "friend", TeamForgeComponentEdits.Reference, string.Empty));
                yield return Until(() => Says("Theirs", string.Empty), "the cleared field");
                live.SendAsTeammate(Only("Theirs", "again"));
                yield return Until(() => GameObject.Find("Theirs").GetComponent<TeamForgeComponentEditProbe>() != null, "the new one");
                live.SendAsTeammate(TeammateEdit(Gate("Theirs").gameObject, Gate("Theirs"), "friend", TeamForgeComponentEdits.Reference, First("Theirs")));
                yield return Until(() => Gate("Theirs").friend != null && Gate("Theirs").friend.title == "again", "the gate to refer to the new one");

                // As a Toggle and its Checkmark: what refers to it comes first.
                live.SendAsTeammate(TeammateEdit(Gate("Later").gameObject, Gate("Later"), "friend", TeamForgeComponentEdits.Reference, First("Later")));
                yield return Until(() => SharedRow(Gate("Later").gameObject)?.ComponentEdits != null, "the reference");
                for (var end = EditorApplication.timeSinceStartup + 0.5; EditorApplication.timeSinceStartup < end;) yield return null;
                Assert.That(Gate("Later").friend, Is.Null);
                live.SendAsTeammate(Only("Later", "late"));
                yield return Until(() => Gate("Later").friend != null, "the gate to refer to what came later");
                Assert.That(Gate("Later").friend.title, Is.EqualTo("late"));

                for (var end = EditorApplication.timeSinceStartup + 1.0; EditorApplication.timeSinceStartup < end;) yield return null;
                foreach (var name in new[] { "Mine", "Theirs", "Later" })
                {
                    Assert.That(Gate(name).friend, Is.EqualTo(GameObject.Find(name).GetComponent<TeamForgeComponentEditProbe>()), name);
                    Assert.That(Says(name, First(name)), Is.True, name);
                }
                Assert.That(live.Teammate.Refusals, Is.Empty);
            }
        }

        // The next test connects at once.
        [UnityTearDown]
        public IEnumerator WaitUntilDisconnected()
        {
            SavedSceneSession.Open?.Dispose();
            var deadline = EditorApplication.timeSinceStartup + 10.0;
            while (TeamForgeConnectionService.State != TeamForgeConnectionState.Disconnected &&
                   EditorApplication.timeSinceStartup < deadline) yield return null;
        }

        private static IEnumerator Until(Func<bool> condition, string what, double seconds = 20.0)
        {
            var deadline = EditorApplication.timeSinceStartup + seconds;
            while (!condition() && EditorApplication.timeSinceStartup < deadline) yield return null;
            Assert.That(condition(), Is.True, $"Waited {seconds} seconds for {what}. " +
                $"{TeamForgeConnectionService.State} {TeamForgeConnectionService.LastError} {TeamForgeHierarchySyncService.Status} {TeamForgeTransformSyncService.SelectedLockStatus} " +
                $"Waiting: {TeamForgeHierarchySyncService.Waiting}. Assets: {TeamForgeAssetEditService.Pending}. " +
                (SavedSceneSession.Open is { } open ? $"The teammate has {string.Join(", ", open.Teammate.Rows.Values.Take(20).Select(row => $"{row.name} {row.objectId.Split('-').Last()} in {row.sceneId.Substring(0, 4)}"))}. " +
                    "Refused to the teammate: " + string.Join("; ", open.Teammate.Refusals) + " Given up by the teammate: " + string.Join("; ", open.Teammate.GivenUp) : string.Empty));
        }

        private static HierarchyOperationMessage TeammateEdit(GameObject target, Component component, string path, string kind, string value)
        {
            var row = SharedRow(target);
            return new HierarchyOperationMessage
            {
                type = "hierarchy_operation", protocolVersion = TeamForgeProtocol.Version, requestId = Guid.NewGuid().ToString("N"),
                operationId = Guid.NewGuid().ToString("N"), userId = TeammateId, kind = TeamForgeComponentEdits.OperationKind,
                sceneId = row.SceneId, objectId = row.ObjectId, baseRevision = row.HierarchyRevision, hasComponentEdits = true,
                componentEdits = new[]
                {
                    new TeamForgeComponentEditDto
                    {
                        type = TeamForgeComponentProperties.TypeNameOf(component), index = 0, count = 1,
                        values = new[] { new TeamForgeComponentValueDto { path = path, kind = kind, value = value } },
                    },
                },
            };
        }
    }
}
