using UnityEditor;
using UnityEngine.SceneManagement;

namespace EunSung.TeamForge
{
    // Whether unsaved changes in a Scene can be someone's work (#1143). A layout group, a TextMeshPro
    // text or a script that runs in the Editor changes a Scene as soon as it is opened. When the
    // Launcher has just opened a received Project and nobody has done anything in it, that is all
    // there is, and it is no reason to refuse the Session.
    [InitializeOnLoad]
    internal static class TeamForgeSceneEdits
    {
        private const string OpenedKey = "EunSung.TeamForge.OpenedByLauncher";
        private const string EditedKey = "EunSung.TeamForge.SomethingEdited";

        static TeamForgeSceneEdits()
        {
            if (!SomethingEdited) ObjectChangeEvents.changesPublished += NoteEdits;
        }

        // Both last as long as this Editor runs.
        internal static bool OpenedByLauncher
        {
            get => SessionState.GetBool(OpenedKey, false);
            set => SessionState.SetBool(OpenedKey, value);
        }

        internal static bool SomethingEdited
        {
            get => SessionState.GetBool(EditedKey, false);
            set => SessionState.SetBool(EditedKey, value);
        }

        internal static bool CanBeIn(Scene scene) => scene.isDirty && (SomethingEdited || !OpenedByLauncher);

        private static void NoteEdits(ref ObjectChangeEventStream stream)
        {
            for (var index = 0; index < stream.length; index++)
            {
                // A Scene that only says it changed has not been edited by hand.
                if (stream.GetEventType(index) == ObjectChangeKind.ChangeScene) continue;
                SomethingEdited = true;
                ObjectChangeEvents.changesPublished -= NoteEdits;
                return;
            }
        }
    }
}
