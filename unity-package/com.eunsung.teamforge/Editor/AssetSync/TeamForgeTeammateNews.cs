using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace EunSung.TeamForge
{
    // What the user is told about scripts, packages and files of teammates (#1143),
    // in the Console and where they look.
    internal static class TeamForgeTeammateNews
    {
        private const double NotificationSeconds = 6.0;

        internal static void Tell(string message, bool isProblem = false)
        {
            if (isProblem) TeamForgeDiagnostics.Warning(message);
            else TeamForgeDiagnostics.Info(message);
            if (SceneView.lastActiveSceneView is { } view) view.ShowNotification(new GUIContent(message), NotificationSeconds);
        }

        internal static void Tell(string english, string korean, bool isProblem = true) => Tell(TeamForgeEditorLanguage.T(english, korean), isProblem);

        internal static void TellMerged(string path) => Tell($"A teammate changed '{path}' while you did. It has the work of both now.",
            $"'{path}'을(를) 팀원도 동시에 바꿨어요. 두 사람이 한 것을 모두 넣었어요.", false);

        // Each name once.
        internal static string Who(IEnumerable<string> senders, bool isKorean)
        {
            var names = new List<string>();
            foreach (var name in senders) if (name.Length != 0 && !names.Contains(name)) names.Add(name);
            return names.Count == 0 ? (isKorean ? "팀원" : "A teammate") : string.Join(", ", names);
        }
    }
}
