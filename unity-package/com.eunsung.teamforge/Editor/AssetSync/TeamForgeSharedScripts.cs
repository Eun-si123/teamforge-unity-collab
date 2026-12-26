using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace EunSung.TeamForge
{
    // The scripts that teammates wrote or changed during a Session (#1143). A
    // script runs on the computer of whoever has it, so nothing of one comes
    // into this Project, not even as a download, before the user takes it. That
    // is for the versions they saw: a later one is offered again.
    // TeamForgeMediaAssets fetches and writes what was taken.
    internal static class TeamForgeSharedScripts
    {
        internal sealed class Offer
        {
            // Names one version of one script.
            internal string Version;
            internal string Path;
            // Whoever sent it.
            internal string By;
            internal bool IsNew;
            // Then the user's own is kept as a copy.
            internal bool IsChangedHere;
            // Another file has its place, so it cannot come yet.
            internal bool IsBlocked;
        }

        private const string ToldKey = "TeamForge.SharedScripts.Told";
        private const double CheckSeconds = 0.5;
        private const double NotificationSeconds = 6.0;

        // Versions the user took that are not here yet.
        internal static readonly HashSet<string> Taken = new HashSet<string>(StringComparer.Ordinal);
        // Said once, and not again after each compile.
        private static readonly HashSet<string> Told = new HashSet<string>(SessionState.GetString(ToldKey, string.Empty).Split('\n'), StringComparer.Ordinal);
        private static double _nextCheck;

        internal static IReadOnlyList<Offer> Offers { get; private set; } = Array.Empty<Offer>();
        internal static event Action Changed;

        // Exactly what was shown to the user.
        internal static void Take(IEnumerable<Offer> offers)
        {
            foreach (var offer in offers) if (!offer.IsBlocked) Taken.Add(offer.Version);
            _nextCheck = 0;
            Update();
        }

        internal static void Update()
        {
            if (EditorApplication.timeSinceStartup < _nextCheck) return;
            _nextCheck = EditorApplication.timeSinceStartup + CheckSeconds;
            var offers = TeamForgeMediaAssets.Offers();
            if (IsSame(offers)) return;
            Offers = offers;
            Changed?.Invoke();
            var isAnyNew = false;
            foreach (var offer in offers) isAnyNew |= Told.Add(offer.Version);
            if (!isAnyNew) return;
            SessionState.SetString(ToldKey, string.Join("\n", Told));
            var message = Summary(offers, TeamForgeEditorLanguage.UseKorean());
            TeamForgeDiagnostics.Info(message);
            if (SceneView.lastActiveSceneView is { } view) view.ShowNotification(new GUIContent(message), NotificationSeconds);
        }

        internal static string Summary(IReadOnlyList<Offer> offers, bool isKorean)
        {
            var names = new List<string>();
            foreach (var offer in offers) if (offer.By.Length != 0 && !names.Contains(offer.By)) names.Add(offer.By);
            var who = names.Count == 0 ? (isKorean ? "팀원" : "A teammate") : string.Join(", ", names);
            var count = offers.Count;
            return isKorean ? $"{who}: 스크립트 {count}개를 보냈어요. Window > TeamForge > Collaboration에서 받을 수 있어요."
                : $"{who} sent {count} script{(count == 1 ? string.Empty : "s")}. Get {(count == 1 ? "it" : "them")} in Window > TeamForge > Collaboration.";
        }

        // One line for the list the user takes them from.
        internal static string Describe(Offer offer, bool isKorean)
        {
            var what = offer.IsBlocked ? (isKorean ? "같은 이름의 파일이 이미 있어요. 그 파일의 이름을 바꾸면 받을 수 있어요" : "another file has this name here; rename that one to get it")
                : offer.IsNew ? (isKorean ? "새 파일" : "new")
                : offer.IsChangedHere ? (isKorean ? "내가 바꾼 것은 (mine) 사본으로 남아요" : "yours is kept as a (mine) copy") : (isKorean ? "바뀜" : "changed");
            return offer.By.Length == 0 ? $"{offer.Path} · {what}" : $"{offer.Path} · {offer.By} · {what}";
        }

        private static bool IsSame(List<Offer> offers)
        {
            if (offers.Count != Offers.Count) return false;
            for (var index = 0; index < offers.Count; index++)
                if (offers[index].Version != Offers[index].Version || Describe(offers[index], false) != Describe(Offers[index], false)) return false;
            return true;
        }
    }
}
