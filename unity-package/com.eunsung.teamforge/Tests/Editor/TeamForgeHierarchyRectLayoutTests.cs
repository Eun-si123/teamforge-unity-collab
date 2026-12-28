using NUnit.Framework;
using UnityEngine;

namespace EunSung.TeamForge.Tests
{
    // A UI object created or moved to another parent through the Hierarchy
    // lands at its anchored layout, not at a localPosition that depends on the
    // sender's Game view size (#1143).
    public sealed class TeamForgeHierarchyRectLayoutTests
    {
        [Test]
        public void AHierarchyRowKeepsAUiLayoutAndAPlainRowHasNone()
        {
            var ui = State(Layout());
            var row = ui.ToRecord();
            Assert.That(row.hasRectLayout, Is.True);
            Assert.That(TeamForgeHierarchyState.TryFromRecord(row, out var read, out var error), Is.True, error);
            Assert.That(read.Transform.HasRectLayout, Is.True);
            Assert.That(read.Transform.SameAuthoredLayout(ui.Transform), Is.True);

            row.hasRectLayout = false;
            row.rectLayout.sizeDelta.x = float.NaN;
            Assert.That(TeamForgeHierarchyState.TryFromRecord(row, out read, out error), Is.True,
                "a row that does not claim a layout is read as before");
            Assert.That(read.Transform.HasRectLayout, Is.False);

            row.hasRectLayout = true;
            Assert.That(TeamForgeHierarchyState.TryFromRecord(row, out _, out _), Is.False,
                "a claimed layout must be finite");
        }

        [Test]
        public void AnOperationCarriesALayoutOnlyWhenItSaysSo()
        {
            var operation = new HierarchyOperationMessage
            {
                type = "hierarchy_operation", protocolVersion = 1, kind = "reparent_object", sceneId = "scene",
                objectId = "tf:0123456789abcdef0123456789abcdef", parentObjectId = string.Empty,
                localPosition = new TeamForgeVector3Dto(), localRotation = new TeamForgeQuaternionDto { w = 1f },
                localScale = new TeamForgeVector3Dto { x = 1f, y = 1f, z = 1f },
                rectLayout = Layout().RectLayoutDto(),
            };
            Assert.That(TeamForgePrimitiveHierarchyWire.SerializeOperation(operation),
                Does.Not.Contain("rectLayout").And.Not.Contain("hasRectLayout"),
                "an Editor without the capability keeps the original shape");

            operation.hasRectLayout = true;
            var sent = JsonUtility.FromJson<HierarchyOperationMessage>(
                TeamForgePrimitiveHierarchyWire.SerializeOperation(operation));
            Assert.That(sent.hasRectLayout, Is.True);
            Assert.That(sent.rectLayout.sizeDelta.x, Is.EqualTo(160f));
            Assert.That(sent.rectLayout.anchorMin.x, Is.EqualTo(0.25f));
        }

        [Test]
        [Category("Trial")] public void WritingAPosePlacesAUiObjectByItsLayoutAndMakesAPlainOneUi()
        {
            var canvas = new GameObject("Canvas", typeof(RectTransform));
            var button = new GameObject("Button", typeof(RectTransform));
            var plain = new GameObject("Plain");
            try
            {
                button.transform.SetParent(canvas.transform, false);
                ((RectTransform)canvas.transform).sizeDelta = new Vector2(1920f, 1080f);
                var pose = Layout();
                pose.WritePose(button.transform);
                var written = TeamForgeTransformState.Capture(button.transform);
                Assert.That(written.SameAuthoredLayout(pose), Is.True);
                Assert.That(written.LocalPosition, Is.Not.EqualTo(pose.LocalPosition),
                    "the sender's Game-view position is not copied over the layout");

                pose.WritePose(plain.transform);
                Assert.That(TeamForgeTransformState.Capture(plain.transform).SameAuthoredLayout(pose), Is.True);
                Assert.That(plain.transform.localScale, Is.EqualTo(pose.LocalScale));
                // Also when it is at the same place already, and with what is in it.
                Object.DestroyImmediate(plain);
                plain = new GameObject("Plain");
                new GameObject("Child").transform.SetParent(plain.transform);
                Assert.That(TeamForgeTransformState.ApplyRemote(plain, TeamForgeTransformState.Capture(plain.transform).WithNewLayout()), Is.True);
                Assert.That(plain.transform, Is.InstanceOf<RectTransform>());
                Assert.That(plain.transform.childCount, Is.EqualTo(1));
            }
            finally
            {
                Object.DestroyImmediate(button);
                Object.DestroyImmediate(canvas);
                Object.DestroyImmediate(plain);
            }
        }

        private static TeamForgeTransformState Layout()
        {
            return new TeamForgeTransformState
            {
                LocalPosition = new Vector3(900f, 700f, 0f),
                LocalScale = new Vector3(1f, 1f, 1f),
                HasRectLayout = true,
                AnchoredPosition = new Vector3(-40f, 12f, 0f),
                AnchorMin = new Vector2(0.25f, 0.5f),
                AnchorMax = new Vector2(0.25f, 0.5f),
                Pivot = new Vector2(0.5f, 0.5f),
                SizeDelta = new Vector2(160f, 30f),
            };
        }

        private static TeamForgeHierarchyState State(TeamForgeTransformState transform)
        {
            return new TeamForgeHierarchyState
            {
                SceneId = "scene", ObjectId = "tf:0123456789abcdef0123456789abcdef", Name = "Button",
                ParentObjectId = string.Empty, SiblingIndex = 0, Transform = transform,
            };
        }
    }
}
