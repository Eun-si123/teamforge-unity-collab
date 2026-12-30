using NUnit.Framework;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace EunSung.TeamForge.Tests
{
    // A UI object's layout is what places it inside a Canvas that is as big as
    // each Editor's Game view, so it has to travel and compare on its own (#1143).
    public sealed class TeamForgeRectTransformLayoutTests
    {
        // Its size is this Editor's Game view, which nobody chose.
        [Test]
        public void AScreenSpaceCanvasHasTheSamePoseInEveryEditor()
        {
            var canvas = new GameObject("Canvas", typeof(Canvas)).GetComponent<Canvas>();
            try
            {
                var rect = (RectTransform)canvas.transform;
                canvas.renderMode = RenderMode.WorldSpace;
                rect.anchoredPosition = new Vector2(3f, 4f);
                rect.sizeDelta = new Vector2(100f, 50f);
                Assert.That(TeamForgeTransformState.Capture(rect).SizeDelta, Is.EqualTo(new Vector2(100f, 50f)));

                canvas.renderMode = RenderMode.ScreenSpaceOverlay;
                Canvas.ForceUpdateCanvases();
                Assume.That(rect.drivenByObject, Is.EqualTo(canvas));
                var pose = TeamForgeTransformState.Capture(rect);
                Assert.That(pose.HasRectLayout, Is.True);
                Assert.That(pose.IsValidPose(), Is.True);
                Assert.That((pose.SizeDelta, pose.AnchoredPosition, pose.LocalPosition, pose.LocalScale),
                    Is.EqualTo((Vector2.zero, Vector3.zero, Vector3.zero, Vector3.one)));
                var child = new GameObject("Child", typeof(RectTransform));
                child.transform.SetParent(rect, false);
                ((RectTransform)child.transform).sizeDelta = new Vector2(20f, 10f);
                Assert.That(TeamForgeTransformState.Capture(child.transform).SizeDelta, Is.EqualTo(new Vector2(20f, 10f)));
            }
            finally { Object.DestroyImmediate(canvas.gameObject); }
        }

        // A teammate's Game view has another size, and so have the places that their Layout Group gives.
        [TestCase(false)]
        [TestCase(true)]
        [Category("Trial")] public void WhatALayoutGroupPlacesStaysWhereTheGroupOfThisEditorPutsIt(bool isRaw)
        {
            var canvas = new GameObject("Canvas", typeof(Canvas));
            try
            {
                canvas.GetComponent<Canvas>().renderMode = RenderMode.ScreenSpaceOverlay;
                var group = new GameObject("Group", typeof(RectTransform), System.Type.GetType("UnityEngine.UI.VerticalLayoutGroup, UnityEngine.UI", true));
                group.transform.SetParent(canvas.transform, false);
                ((RectTransform)group.transform).sizeDelta = new Vector2(300f, 200f);
                var parts = new RectTransform[3];
                for (var index = 0; index < parts.Length; index++)
                {
                    parts[index] = (RectTransform)new GameObject("Part " + index, typeof(RectTransform)).transform;
                    parts[index].SetParent(group.transform, false);
                }
                Canvas.ForceUpdateCanvases();
                Assume.That(parts[1].drivenByObject, Is.Not.Null);
                var here = parts[1].anchoredPosition;
                var theirs = TeamForgeTransformState.Capture(parts[1]);
                theirs.AnchoredPosition += new Vector3(40f, -25f, 0f);
                if (isRaw) parts[1].anchoredPosition3D = theirs.AnchoredPosition;
                else theirs.WritePose(parts[1]);
                Canvas.ForceUpdateCanvases();
                Debug.Log($"~ layout {isRaw}: {here} {parts[1].anchoredPosition}");
                Assert.That(Vector2.Distance(parts[1].anchoredPosition, here), Is.LessThan(0.01f));
            }
            finally { Object.DestroyImmediate(canvas); }
        }

        [Test]
        public void CaptureKeepsTheLayoutOfAUiObjectAndNotOfAPlainOne()
        {
            var canvas = new GameObject("Canvas", typeof(RectTransform));
            var button = new GameObject("Button", typeof(RectTransform));
            var plain = new GameObject("Plain");
            try
            {
                button.transform.SetParent(canvas.transform, false);
                var rect = (RectTransform)button.transform;
                rect.anchorMin = new Vector2(0.1f, 0.2f);
                rect.anchorMax = new Vector2(0.3f, 0.4f);
                rect.pivot = new Vector2(0f, 1f);
                rect.sizeDelta = new Vector2(160f, 30f);
                rect.anchoredPosition3D = new Vector3(12f, -8f, 0f);

                var state = TeamForgeTransformState.Capture(rect);
                Assert.That(state.HasRectLayout, Is.True);
                Assert.That(state.AnchorMin, Is.EqualTo(new Vector2(0.1f, 0.2f)));
                Assert.That(state.AnchorMax, Is.EqualTo(new Vector2(0.3f, 0.4f)));
                Assert.That(state.Pivot, Is.EqualTo(new Vector2(0f, 1f)));
                Assert.That(state.SizeDelta, Is.EqualTo(new Vector2(160f, 30f)));
                Assert.That(state.AnchoredPosition, Is.EqualTo(new Vector3(12f, -8f, 0f)));
                Assert.That(state.Clone().ApproximatelyEquals(state), Is.True);
                Assert.That(TeamForgeTransformState.Capture(plain.transform).HasRectLayout, Is.False);
            }
            finally
            {
                Object.DestroyImmediate(button);
                Object.DestroyImmediate(canvas);
                Object.DestroyImmediate(plain);
            }
        }

        [Test]
        public void TwoLayoutsCompareByLayoutSoAGameViewResizeIsNotAMove()
        {
            var first = Layout(new Vector3(10f, 0f, 0f));
            var resized = first.Clone();
            resized.LocalPosition = new Vector3(240f, -90f, 0f);
            Assert.That(first.ApproximatelyEquals(resized), Is.True);
            Assert.That(resized.ApproximatelyEquals(first), Is.True);

            var moved = first.Clone();
            moved.AnchoredPosition = new Vector3(11f, 0f, 0f);
            Assert.That(first.ApproximatelyEquals(moved), Is.False);
            var stretched = first.Clone();
            stretched.SizeDelta = new Vector2(200f, 30f);
            Assert.That(first.ApproximatelyEquals(stretched), Is.False);
            var reanchored = first.Clone();
            reanchored.AnchorMax = new Vector2(1f, 1f);
            Assert.That(first.ApproximatelyEquals(reanchored), Is.False);

            // Without a layout on one side, localPosition decides as before.
            var legacy = new TeamForgeTransformState { LocalPosition = first.LocalPosition };
            Assert.That(first.ApproximatelyEquals(legacy), Is.True);
            Assert.That(resized.ApproximatelyEquals(legacy), Is.False);
            Assert.That(legacy.ApproximatelyEquals(resized), Is.False);
        }

        [Test]
        public void AMessageLayoutIsReadOnlyWhenItSaysItCarriesOne()
        {
            var message = Message();
            message.rectLayout.anchoredPosition.x = float.NaN;
            Assert.That(TeamForgeTransformState.TryFromMessage(message, out var ignored, out _), Is.True,
                "A layout the message does not claim is never read.");
            Assert.That(ignored.HasRectLayout, Is.False);

            message.hasRectLayout = true;
            Assert.That(TeamForgeTransformState.TryFromMessage(message, out _, out var error), Is.False);
            Assert.That(error, Does.Contain("UI layout"));

            message.rectLayout = null;
            Assert.That(TeamForgeTransformState.TryFromMessage(message, out _, out _), Is.False);

            message = Message();
            message.hasRectLayout = true;
            message.rectLayout.sizeDelta = new TeamForgeVector2Dto { x = 160f, y = 30f };
            message.rectLayout.anchorMax = new TeamForgeVector2Dto { x = 1f, y = 1f };
            Assert.That(TeamForgeTransformState.TryFromMessage(message, out var state, out _), Is.True);
            Assert.That(state.HasRectLayout, Is.True);
            Assert.That(state.SizeDelta, Is.EqualTo(new Vector2(160f, 30f)));
            Assert.That(state.AnchorMax, Is.EqualTo(new Vector2(1f, 1f)));
        }

        [Test]
        public void TheLayoutSurvivesTheWireInBothDirections()
        {
            var state = Layout(new Vector3(4f, 5f, 6f));
            var update = new TransformUpdateMessage
            {
                type = "transform_update",
                localPosition = state.PositionDto(),
                localRotation = state.RotationDto(),
                localScale = state.ScaleDto(),
                hasRectLayout = true,
                rectLayout = state.RectLayoutDto(),
            };
            var applied = JsonUtility.FromJson<TransformAppliedMessage>(JsonUtility.ToJson(update));
            Assert.That(TeamForgeTransformState.TryFromMessage(applied, out var echoed, out _), Is.True);
            Assert.That(echoed.ApproximatelyEquals(state), Is.True);
            Assert.That(echoed.AnchoredPosition, Is.EqualTo(new Vector3(4f, 5f, 6f)));

            var legacy = JsonUtility.FromJson<TransformAppliedMessage>(
                "{\"localPosition\":{\"x\":1,\"y\":2,\"z\":3}," +
                "\"localRotation\":{\"x\":0,\"y\":0,\"z\":0,\"w\":1}," +
                "\"localScale\":{\"x\":1,\"y\":1,\"z\":1}}");
            Assert.That(TeamForgeTransformState.TryFromMessage(legacy, out var plain, out _), Is.True);
            Assert.That(plain.HasRectLayout, Is.False);
        }

        [Test]
        public void ApplyRemoteSetsTheLayoutAndMakesAPlainObjectUi()
        {
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            var canvas = new GameObject("Canvas", typeof(RectTransform));
            var button = new GameObject("Button", typeof(RectTransform));
            var plain = new GameObject("Plain");
            button.transform.SetParent(canvas.transform, false);
            ((RectTransform)canvas.transform).sizeDelta = new Vector2(800f, 600f);
            var state = Layout(new Vector3(20f, -40f, 0f));
            state.LocalPosition = new Vector3(999f, 999f, 0f);

            Assert.That(TeamForgeTransformState.ApplyRemote(button, state), Is.True);
            var rect = (RectTransform)button.transform;
            Assert.That(rect.anchorMin, Is.EqualTo(state.AnchorMin));
            Assert.That(rect.anchorMax, Is.EqualTo(state.AnchorMax));
            Assert.That(rect.pivot, Is.EqualTo(state.Pivot));
            Assert.That(rect.sizeDelta, Is.EqualTo(state.SizeDelta));
            Assert.That(rect.anchoredPosition3D, Is.EqualTo(state.AnchoredPosition));
            Assert.That(rect.localPosition, Is.Not.EqualTo(state.LocalPosition),
                "The sender's screen-sized localPosition is not copied onto a UI object.");
            Assert.That(TeamForgeTransformState.Capture(rect).ApproximatelyEquals(state), Is.True,
                "Once applied, the UI object reads as the shared pose, so nothing is sent back.");

            Assert.That(TeamForgeTransformState.ApplyRemote(plain, state), Is.True);
            Assert.That(plain.transform, Is.InstanceOf<RectTransform>(), "Only its layout tells that a teammate made it UI.");
            Assert.That(TeamForgeTransformState.Capture(plain.transform).ApproximatelyEquals(state), Is.True);

            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
        }

        private static TeamForgeTransformState Layout(Vector3 anchoredPosition)
        {
            return new TeamForgeTransformState
            {
                LocalPosition = new Vector3(10f, 0f, 0f),
                HasRectLayout = true,
                AnchoredPosition = anchoredPosition,
                AnchorMin = new Vector2(0.5f, 0.5f),
                AnchorMax = new Vector2(0.5f, 0.5f),
                Pivot = new Vector2(0.5f, 0.5f),
                SizeDelta = new Vector2(160f, 30f),
            };
        }

        private static TransformAppliedMessage Message()
        {
            return new TransformAppliedMessage
            {
                localPosition = new TeamForgeVector3Dto { x = 1f, y = 2f, z = 3f },
                localRotation = new TeamForgeQuaternionDto { w = 1f },
                localScale = new TeamForgeVector3Dto { x = 1f, y = 1f, z = 1f },
                rectLayout = new TeamForgeRectLayoutDto(),
            };
        }
    }
}
