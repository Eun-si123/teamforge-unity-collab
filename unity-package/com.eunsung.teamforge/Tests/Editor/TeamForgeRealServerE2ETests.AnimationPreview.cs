using System;
using System.Collections;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;

namespace EunSung.TeamForge.Tests
{
    // What an animation preview shows in the Scene is not an edit (#1143).
    public sealed partial class TeamForgeRealServerE2ETests
    {
        [Test]
        public void AnAnimationPreviewSaysWhatItDrives()
        {
            var door = new GameObject("Door", typeof(Animator));
            var lamp = new GameObject("Lamp");
            lamp.transform.SetParent(door.transform);
            var rock = new GameObject("Rock");
            var clip = OpeningDoor();
            try
            {
                Assert.That(TeamForgeAnimationPreview.IsOn || TeamForgeAnimationPreview.DrivesPose(door), Is.False);
                ShowPreview(door, clip);
                Assert.That(door.transform.localPosition.x, Is.EqualTo(5f).Within(0.01f));
                Assert.That(lamp.activeSelf, Is.False, "The clip has the Lamp off.");
                Assert.That(TeamForgeAnimationPreview.DrivesPose(door), Is.True);
                Assert.That(TeamForgeAnimationPreview.DrivesActive(lamp), Is.True);
                Assert.That(TeamForgeAnimationPreview.DrivesPose(lamp) || TeamForgeAnimationPreview.DrivesActive(door) ||
                    TeamForgeAnimationPreview.DrivesPose(rock), Is.False);
                AnimationMode.StopAnimationMode();
                Assert.That(door.transform.localPosition, Is.EqualTo(Vector3.zero));
                Assert.That(lamp.activeSelf, Is.True);
            }
            finally
            {
                if (AnimationMode.InAnimationMode()) AnimationMode.StopAnimationMode();
                foreach (var item in new UnityEngine.Object[] { door, rock, clip }) UnityEngine.Object.DestroyImmediate(item);
            }
        }

        [UnityTest]
        public IEnumerator RealServer_AnAnimationPreviewIsNotSharedAndUndoesNothing()
        {
            var clip = OpeningDoor();
            using (var live = new SavedSceneSession(() =>
            {
                var made = new GameObject("Door", typeof(Animator));
                new GameObject("Lamp").transform.SetParent(made.transform);
                new GameObject("Rock");
            }, delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-preview");
                yield return Until(() => SharedRow(GameObject.Find("Rock")) != null, "the Session");
                var door = GameObject.Find("Door");
                var lamp = door.transform.Find("Lamp").gameObject;
                var rock = GameObject.Find("Rock");
                var (doorId, lampId, rockId) = (SharedRow(door).ObjectId, SharedRow(lamp).ObjectId, SharedRow(rock).ObjectId);
                yield return Until(() => teammate.Rows.Count == 3, "the teammate to have the Scene");
                teammate.SceneId = SharedRow(door).SceneId;
                try
                {
                    // Selected before and during the preview.
                    yield return Select(door);
                    yield return Until(() => IsLocked(door), "the lock of the Door");
                    ShowPreview(door, clip);
                    yield return Select(lamp);
                    yield return Select(door);
                    for (var end = EditorApplication.timeSinceStartup + 1.0; EditorApplication.timeSinceStartup < end;) yield return null;
                    Assert.That(PositionOf(teammate.Rows[doorId]), Is.EqualTo(Vector3.zero), "The pose of the preview stays here.");
                    Assert.That(teammate.Rows[lampId].activeState, Is.EqualTo(TeamForgeHierarchyState.Active));

                    // Another object is edited as always.
                    yield return Select(rock);
                    yield return Until(() => IsLocked(rock) && !IsLocked(door), "the lock of the Rock");
                    Undo.RecordObject(rock.transform, "Move");
                    rock.transform.localPosition = new Vector3(0f, 0f, 3f);
                    yield return Until(() => PositionOf(teammate.Rows[rockId]) == new Vector3(0f, 0f, 3f), "the Rock to be moved for the teammate");

                    teammate.Move(doorId, new Vector3(0f, 2f, 0f));
                    yield return Until(() => teammate.IsAnswered && SharedRow(door).Transform.LocalPosition.y == 2f, "the teammate's move");
                    teammate.SetActive(lampId, TeamForgeHierarchyState.Inactive);
                    yield return Until(() => SharedRow(lamp).ActiveState == TeamForgeHierarchyState.Inactive, "the teammate's change of the Lamp");
                    AnimationMode.StopAnimationMode();
                    Assert.That(door.transform.localPosition, Is.EqualTo(Vector3.zero), "Unity puts back what it had.");
                    yield return Until(() => door.transform.localPosition == new Vector3(0f, 2f, 0f) && !lamp.activeSelf, "the teammate's changes");
                    yield return live.UntilSameAsServer(door.scene);
                    Assert.That(PositionOf(teammate.Rows[doorId]), Is.EqualTo(new Vector3(0f, 2f, 0f)));
                    Assert.That(teammate.Rows[lampId].activeState, Is.EqualTo(TeamForgeHierarchyState.Inactive));
                    Assert.That(teammate.Refusals, Is.Empty);
                }
                finally
                {
                    if (AnimationMode.InAnimationMode()) AnimationMode.StopAnimationMode();
                    UnityEngine.Object.DestroyImmediate(clip);
                }
            }
        }

        // Moves the Door by 10 in a second, with its Lamp off.
        private static AnimationClip OpeningDoor()
        {
            // Opening the test's Scene would unload it.
            var clip = new AnimationClip { hideFlags = HideFlags.HideAndDontSave };
            foreach (var axis in new[] { "x", "y", "z" })
                AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve(string.Empty, typeof(Transform), "m_LocalPosition." + axis),
                    AnimationCurve.Linear(0f, 0f, 1f, axis == "x" ? 10f : 0f));
            AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve("Lamp", typeof(GameObject), "m_IsActive"), AnimationCurve.Constant(0f, 1f, 0f));
            return clip;
        }

        // As the Animation window does at half a second.
        private static void ShowPreview(GameObject target, AnimationClip clip)
        {
            AnimationMode.StartAnimationMode();
            AnimationMode.BeginSampling();
            AnimationMode.SampleAnimationClip(target, clip, 0.5f);
            AnimationMode.EndSampling();
        }
    }
}
