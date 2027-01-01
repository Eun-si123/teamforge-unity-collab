using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using UnityEditor;
using UnityEngine;

namespace EunSung.TeamForge
{
    // The scripts that teammates wrote or changed during a Session (#1143). A
    // script runs on the computer of whoever has it, so nothing of one comes
    // into this Project, not even as a download, before the user takes it. They
    // can look at it first, which leaves it in memory only. Taking is for the
    // versions they saw: a later one is offered again.
    // TeamForgeMediaAssets fetches and writes what was taken, and
    // TeamForgeAssetMoves moves the scripts that a teammate moved.
    internal static class TeamForgeSharedScripts
    {
        internal sealed class Offer
        {
            // Names one version of one script.
            internal string Version;
            internal string Asset;
            internal bool CanLook;
            internal string Path;
            // Where it is here, when a teammate only moved it.
            internal string MovedFrom;
            // Whoever sent it.
            internal string By;
            internal bool IsNew;
            // Then it gets the work of both, or the user's own is kept as a copy.
            internal bool IsChangedHere;
            // Another file has its place, so it cannot come yet.
            internal bool IsBlocked;
        }

        private const string ToldKey = "TeamForge.SharedScripts.Told";
        private const int MaximumLineLetters = 4000;
        private const double CheckSeconds = 0.5;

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
            foreach (var offer in offers)
                if (offer.IsBlocked) continue;
                else if (offer.MovedFrom != null) TeamForgeAssetMoves.Take(offer.Asset, offer.Path);
                else Taken.Add(offer.Version);
            _nextCheck = 0;
            Update();
        }

        internal static void Update()
        {
            if (EditorApplication.timeSinceStartup < _nextCheck) return;
            _nextCheck = EditorApplication.timeSinceStartup + CheckSeconds;
            var offers = TeamForgeMediaAssets.Offers();
            TeamForgeAssetMoves.AddOffers(offers);
            offers.Sort((one, other) => string.CompareOrdinal(one.Path, other.Path));
            if (IsSame(offers)) return;
            Offers = offers;
            Changed?.Invoke();
            var isAnyNew = false;
            foreach (var offer in offers) isAnyNew |= Told.Add(offer.Version);
            if (!isAnyNew) return;
            SessionState.SetString(ToldKey, string.Join("\n", Told));
            TeamForgeTeammateNews.Tell(Summary(offers, TeamForgeEditorLanguage.UseKorean()));
        }

        internal static string Summary(IReadOnlyList<Offer> offers, bool isKorean)
        {
            var who = TeamForgeTeammateNews.Who(offers.Select(offer => offer.By), isKorean);
            var count = offers.Count;
            var isOnlyMoved = true;
            foreach (var offer in offers) isOnlyMoved &= offer.MovedFrom != null;
            if (isOnlyMoved) return isKorean ? $"{who}: 스크립트 {count}개를 옮겼어요. Window > TeamForge > Collaboration에서 똑같이 옮길 수 있어요."
                : $"{who} moved {count} script{(count == 1 ? string.Empty : "s")}. Move {(count == 1 ? "it" : "them")} here too in Window > TeamForge > Collaboration.";
            return isKorean ? $"{who}: 스크립트 {count}개를 보냈어요. Window > TeamForge > Collaboration에서 받을 수 있어요."
                : $"{who} sent {count} script{(count == 1 ? string.Empty : "s")}. Get {(count == 1 ? "it" : "them")} in Window > TeamForge > Collaboration.";
        }

        // One line for the list the user takes them from.
        internal static string Describe(Offer offer, bool isKorean)
        {
            var what = offer.IsBlocked ? (isKorean ? "같은 이름의 파일이 이미 있어요. 그 파일의 이름을 바꾸면 받을 수 있어요" : "another file has this name here; rename that one to get it")
                : offer.MovedFrom != null ? (isKorean ? $"옮김, 지금은 {offer.MovedFrom}" : $"moved, now at {offer.MovedFrom}")
                : offer.IsNew ? (isKorean ? "새 파일" : "new")
                : offer.IsChangedHere ? (isKorean ? "나도 바꿨어요. 합쳐지고, 같은 줄을 고쳤으면 내 것은 (mine) 사본으로 남아요" : "you changed it too; it gets the work of both, or yours is kept as a (mine) copy where both changed the same lines") : (isKorean ? "바뀜" : "changed");
            return offer.By.Length == 0 ? $"{offer.Path} · {what}" : $"{offer.Path} · {offer.By} · {what}";
        }

        // What a teammate's version makes of the one here: their lines, and between them those that
        // go. `Number` is the line in theirs, or 0 for one that goes. Null `own` when there is none here.
        internal static List<(char Mark, int Number, string Text)> ChangesOf(List<string> own, List<string> theirs)
        {
            var lines = new List<(char, int, string)>();
            var next = 0;
            void AddTheirs(int end, char mark)
            {
                for (; next < end; next++) lines.Add((mark, next + 1, theirs[next]));
            }
            // Too different to say line by line.
            var match = own == null ? null : TeamForgeTextMerge.Match(own, theirs);
            for (var index = 0; match != null && index < own.Count; index++)
                if (match[index] < 0) lines.Add(('-', 0, own[index]));
                else
                {
                    AddTheirs(match[index], '+');
                    AddTheirs(match[index] + 1, ' ');
                }
            AddTheirs(theirs.Count, own == null ? ' ' : '+');
            return lines;
        }

        // Hangul fillers, which can even be a name in code.
        private static readonly char[] BlankLetters = { '\u115F', '\u1160', '\u3164', '\uFFA0' };

        // The lines to look at. Marks what does not show, or turns the text around it
        // (as in "Trojan Source"), so that code cannot read as something else.
        internal static List<string> LinesOf(byte[] bytes)
        {
            string text;
            using (var reader = new StreamReader(new MemoryStream(bytes), Encoding.UTF8, true)) text = reader.ReadToEnd();
            var lines = new List<string>();
            foreach (var line in text.Replace("\r\n", "\n").Split('\n', '\r', '\u2028', '\u2029', '\u0085'))
            {
                var shown = new StringBuilder(line.Length);
                for (var index = 0; index < line.Length; index++)
                {
                    var letter = line[index];
                    var isPair = char.IsSurrogatePair(line, index);
                    var isHidden = char.IsControl(letter) || Array.IndexOf(BlankLetters, letter) >= 0 ||
                        CharUnicodeInfo.GetUnicodeCategory(line, index) == UnicodeCategory.Format;
                    if (letter == '\t') shown.Append("    ");
                    else if (isHidden) shown.Append("\\u").Append((isPair ? char.ConvertToUtf32(line, index) : letter).ToString("X4"));
                    else shown.Append(line, index, isPair ? 2 : 1);
                    if (isPair) index++;
                }
                // A label shows only so much.
                for (; shown.Length > MaximumLineLetters; shown.Remove(0, MaximumLineLetters)) lines.Add(shown.ToString(0, MaximumLineLetters));
                lines.Add(shown.ToString());
            }
            return lines;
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
