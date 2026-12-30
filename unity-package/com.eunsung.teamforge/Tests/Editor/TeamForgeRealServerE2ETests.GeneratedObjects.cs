using System;
using System.Collections;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;

namespace EunSung.TeamForge.Tests
{
    // A TextMesh Pro text with a second font makes an object for it that Unity
    // never saves, in every Editor its own (#1143).
    public sealed partial class TeamForgeRealServerE2ETests
    {
        private static Type TextMeshPro => Type.GetType("TMPro.TextMeshProUGUI, Unity.TextMeshPro", true);

        private static GameObject NewText(string name, Transform parent)
        {
            var text = new GameObject(name, typeof(RectTransform), typeof(CanvasRenderer), TextMeshPro);
            text.transform.SetParent(parent, false);
            return text;
        }

        // As TextMesh Pro does. Its fonts are not in this Project.
        private static GameObject NewTextPart(GameObject text)
        {
            var part = new GameObject("TMP UI SubObject [Korean]", typeof(RectTransform), typeof(CanvasRenderer)) { hideFlags = HideFlags.DontSave };
            part.transform.SetParent(text.transform, false);
            part.transform.SetAsFirstSibling();
            return part;
        }

        private static void SetText(GameObject text, string value)
        {
            using (var serialized = new SerializedObject(text.GetComponent(TextMeshPro)))
            {
                serialized.FindProperty("m_text").stringValue = value;
                serialized.ApplyModifiedProperties();
            }
        }

        private static string TextOf(GameObject text)
        {
            using (var serialized = new SerializedObject(text.GetComponent(TextMeshPro))) return serialized.FindProperty("m_text").stringValue;
        }

        [UnityTest]
        [Category("Trial")] public IEnumerator RealServer_TextWithASecondFontIsSharedLikeAnyOther()
        {
            // It asks for its resources.
            LogAssert.ignoreFailingMessages = true;
            try
            {
                using (var live = new SavedSceneSession(() =>
                {
                    var made = NewText("Title", new GameObject("Canvas", typeof(Canvas)).transform);
                    new GameObject("Icon", typeof(RectTransform)).transform.SetParent(made.transform, false);
                }, delayMilliseconds: 60))
                {
                    var teammate = live.Teammate;
                    var canvas = GameObject.Find("Canvas");
                    var title = GameObject.Find("Title");
                    var icon = GameObject.Find("Icon");
                    var part = NewTextPart(title);
                    yield return live.JoinTeammate();
                    yield return live.Connect("ci-text");
                    yield return Until(() => SharedRow(icon) != null && teammate.Rows.Count != 0, "the saved Scene to be shared");
                    Assert.That(teammate.Rows, Has.Count.EqualTo(3), "Nobody else gets the part.");
                    Assert.That(SharedRow(icon).SiblingIndex, Is.Zero);
                    var titleRow = SharedRow(title);
                    teammate.SceneId = titleRow.SceneId;

                    SetText(title, "점수 10");
                    yield return Until(() => HasShared(titleRow.SceneId, titleRow.ObjectId, "m_text", "점수 10"), "the new text");
                    teammate.SetText(titleRow.ObjectId, TextMeshPro, "m_text", "Theirs");
                    yield return Until(() => TextOf(title) == "Theirs", "the teammate's text");

                    // New ones, on both sides and next to a part.
                    var score = NewText("Score", canvas.transform);
                    SetText(score, "가나다");
                    NewTextPart(score);
                    Undo.RegisterCreatedObjectUndo(score, "Create Text");
                    var mark = new GameObject("Mark", typeof(RectTransform));
                    mark.transform.SetParent(title.transform, false);
                    Undo.RegisterCreatedObjectUndo(mark, "Create");
                    teammate.Create("First", titleRow.ObjectId, (message, _) => message.siblingIndex = 0);
                    yield return Until(() => SharedRow(score)?.ComponentEdits != null && SharedRow(mark) != null && title.transform.Find("First") != null, "the new objects");
                    yield return live.UntilSameAsServer(title.scene);
                    Assert.That(HasShared(titleRow.SceneId, SharedRow(score).ObjectId, "m_text", "가나다"), Is.True);
                    Assert.That(part != null && part.transform.GetSiblingIndex() == 0, Is.True, "It stays in front.");

                    // Joining again with unsaved changes, and another part made by then.
                    yield return live.Leave();
                    NewTextPart(title);
                    yield return live.Connect("ci-text");
                    yield return Until(() => TeamForgeHierarchySyncService.SnapshotReady, "the Session again");
                    yield return live.UntilSameAsServer(title.scene);

                    teammate.Delete(titleRow.ObjectId);
                    yield return Until(() => title == null, "the teammate's deletion");
                    Undo.DestroyObjectImmediate(score);
                    yield return Until(() => teammate.Rows.Count == 1, "this Editor's deletion");
                    Assert.That(TeamForgeHierarchySyncService.SnapshotReady, Is.True, TeamForgeHierarchySyncService.Status);
                    Assert.That(teammate.Refusals, Is.Empty);
                }
            }
            finally { LogAssert.ignoreFailingMessages = false; }
        }
    }
}
