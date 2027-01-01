using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEngine;

namespace EunSung.TeamForge
{
    // An asset someone renames or moves in the Project window during a Session,
    // alone or with its folder, moves in every teammate's Project too (#1143).
    // It is known by its GUID, so also a file of the Project Baseline can be
    // moved, and the last place that reaches the Coordinator counts. Nothing is
    // written over: where another file has the place, the asset gets a number.
    // Another place can put a script into another assembly, so the user is asked
    // first, together with new scripts (TeamForgeSharedScripts).
    // TeamForgeNewAssets notices the moves and calls this.
    internal static class TeamForgeAssetMoves
    {
        private const int MaximumInMessage = 50;
        // More at once is a new order of the whole Project.
        private const int MaximumAtOnce = 1000;
        private const double RetrySeconds = 1.0;

        // Mirrors server/src/asset-moves.mjs.
        private static readonly Regex OtherData = new Regex(@"\.(?:txt|json|xml|ya?ml|csv|md|bytes|html?|shadergraph|shadersubgraph|vfx|spriteatlas|spriteatlasv2|cubemap|" +
            @"flare|guiskin|fontsettings|brush|preset|signal|uxml|uss|tss|inputactions|blend|dae|3ds|max|m[ab]|svg|mp4|m4v|mov|webm|avi)\z",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        // By GUID: where the Session has an asset that was moved.
        private static readonly Dictionary<string, string> Paths = new Dictionary<string, string>(StringComparer.Ordinal);
        private static readonly List<string> ToSend = new List<string>();
        // Moved before, and now to where teammates cannot follow.
        private static readonly List<string> ToForget = new List<string>();
        private static readonly List<TeamForgeAssetMoveDto> InFlight = new List<TeamForgeAssetMoveDto>();
        private static string _requestId;
        // Sent when the connection was lost. The next snapshot says which of them arrived.
        private static readonly Dictionary<string, string> Unanswered = new Dictionary<string, string>(StringComparer.Ordinal);
        // Teammates' moves to be done here.
        private static readonly HashSet<string> ToPlace = new HashSet<string>(StringComparer.Ordinal);
        // By GUID: where one is instead of its shared place.
        private static readonly Dictionary<string, string> Elsewhere = new Dictionary<string, string>(StringComparer.Ordinal);
        // By GUID: the shared place of a new one that nobody moved, when another file was there.
        private static readonly Dictionary<string, string> Named = new Dictionary<string, string>(StringComparer.Ordinal);
        // Under another name beside their place, until the file that is there leaves.
        private static readonly HashSet<string> Beside = new HashSet<string>(StringComparer.Ordinal);
        private static readonly HashSet<string> Placing = new HashSet<string>(StringComparer.Ordinal);
        private static double _nextTry;
        private static double _nextLook;

        internal static bool IsPlacing(string guid) => Placing.Contains(guid);

        internal static void Clear()
        {
            Paths.Clear();
            ToSend.Clear();
            ToForget.Clear();
            InFlight.Clear();
            Unanswered.Clear();
            _requestId = null;
            ToPlace.Clear();
            Elsewhere.Clear();
            Named.Clear();
            Beside.Clear();
            _nextTry = 0;
            _nextLook = 0;
        }

        // It is sent again in any case, and what a teammate did after it is news then.
        internal static void Lost()
        {
            foreach (var move in InFlight) Unanswered[move.asset] = move.path;
            Queue(InFlight);
            InFlight.Clear();
            _requestId = null;
        }

        // All that the Session has came.
        internal static void ForgetUnanswered() => Unanswered.Clear();

        private static void Queue(List<TeamForgeAssetMoveDto> moves)
        {
            foreach (var move in moves)
                if (!ToSend.Contains(move.asset) && !ToForget.Contains(move.asset)) (move.path.Length != 0 ? ToSend : ToForget).Add(move.asset);
        }

        [Serializable]
        internal sealed class Kept
        {
            public List<string> moved = new List<string>();
            public List<string> paths = new List<string>();
            public List<string> toSend = new List<string>();
            public List<string> toForget = new List<string>();
            public List<string> toPlace = new List<string>();
            public List<string> elsewhere = new List<string>();
            public List<string> elsewherePaths = new List<string>();
            public List<string> named = new List<string>();
            public List<string> namedPaths = new List<string>();
            public List<string> beside = new List<string>();
            public List<string> unanswered = new List<string>();
            public List<string> unansweredPaths = new List<string>();
        }

        internal static Kept Keep()
        {
            Lost();
            var kept = new Kept();
            kept.moved.AddRange(Paths.Keys);
            kept.paths.AddRange(Paths.Values);
            kept.toSend.AddRange(ToSend);
            kept.toForget.AddRange(ToForget);
            kept.toPlace.AddRange(ToPlace);
            kept.elsewhere.AddRange(Elsewhere.Keys);
            kept.elsewherePaths.AddRange(Elsewhere.Values);
            kept.named.AddRange(Named.Keys);
            kept.namedPaths.AddRange(Named.Values);
            kept.beside.AddRange(Beside);
            kept.unanswered.AddRange(Unanswered.Keys);
            kept.unansweredPaths.AddRange(Unanswered.Values);
            return kept;
        }

        internal static void Restore(Kept kept)
        {
            if (kept == null) return;
            for (var index = 0; index < kept.moved.Count; index++) Paths[kept.moved[index]] = kept.paths[index];
            ToSend.AddRange(kept.toSend);
            ToForget.AddRange(kept.toForget);
            ToPlace.UnionWith(kept.toPlace);
            for (var index = 0; index < kept.elsewhere.Count; index++) Elsewhere[kept.elsewhere[index]] = kept.elsewherePaths[index];
            for (var index = 0; index < kept.named.Count; index++) Named[kept.named[index]] = kept.namedPaths[index];
            Beside.UnionWith(kept.beside);
            for (var index = 0; index < kept.unanswered.Count; index++) Unanswered[kept.unanswered[index]] = kept.unansweredPaths[index];
        }

        // Where a teammate's file belongs that is made here only now.
        internal static string PathOf(string guid, string path) =>
            Paths.TryGetValue(guid, out var moved) && IsSameKind(moved, path) ? moved : path;

        // One that nobody else is told of. Empty when it is at `to` now.
        internal static string MoveHere(string guid, string from, string to)
        {
            Placing.Add(guid);
            try { return AssetDatabase.MoveAsset(from, to); }
            finally { Placing.Remove(guid); }
        }

        internal static void PlaceLater(string guid) => ToPlace.Add(guid);

        // Made here as `path`, because this Project has another file at `place`. A script would compile again.
        internal static void NoteBeside(string guid, string place, string path)
        {
            if (TeamForgeMediaFiles.IsCode(path)) return;
            Named[guid] = place;
            Elsewhere[guid] = path;
            Beside.Add(guid);
        }

        private static bool TryGetPlace(string guid, out string place) => Paths.TryGetValue(guid, out place) || Named.TryGetValue(guid, out place);

        // Below Assets, at a place every computer has.
        internal static bool IsMovedPath(string path) => TeamForgeNewAssets.IsAssetPath(path) && TeamForgeMediaFiles.IsPortablePath(path) &&
            (TeamForgeNewAssets.IsNewAssetPath(path) || TeamForgeMediaFiles.IsMediaPath(path) || OtherData.IsMatch(path));

        private static bool IsSameKind(string path, string other) =>
            string.Equals(Path.GetExtension(path), Path.GetExtension(other), StringComparison.OrdinalIgnoreCase);

        private static string FolderOf(string path) => path.Substring(0, path.LastIndexOf('/'));

        // What Unity says was moved in this Project, by whoever.
        internal static void Note(string[] moved, string[] movedFrom)
        {
            var mine = new List<(string Guid, string Path)>();
            // What teammates cannot follow: a file, or the outermost folder that was moved with it.
            var held = new HashSet<string>(StringComparer.Ordinal);
            for (var index = 0; index < moved.Length; index++)
            {
                var path = moved[index];
                if (!movedFrom[index].StartsWith("Assets/", StringComparison.Ordinal) || AssetDatabase.IsValidFolder(path)) continue;
                var guid = AssetDatabase.AssetPathToGUID(path);
                if (Placing.Contains(guid) || (Elsewhere.TryGetValue(guid, out var here) && here == path)) continue;
                var isQueued = ToSend.Remove(guid) | ToForget.Remove(guid) | IsInFlight(guid);
                ToPlace.Remove(guid);
                Elsewhere.Remove(guid);
                Named.Remove(guid);
                Beside.Remove(guid);
                if (!isQueued && Paths.TryGetValue(guid, out var shared) && shared == path) continue;
                mine.Add((guid, path));
                if (IsMovedPath(path) && IsSameKind(path, movedFrom[index]) && (!TeamForgeMediaFiles.IsCode(path) || IsCodeShared)) continue;
                var outermost = path;
                foreach (var folder in moved)
                    if (folder.Length < outermost.Length && path.StartsWith(folder + "/", StringComparison.Ordinal)) outermost = folder;
                held.Add(outermost);
            }
            foreach (var place in held)
            {
                if (AssetDatabase.IsValidFolder(place)) TeamForgeAssetEditService.Notice("move " + place,
                    $"The new place or name of '{place}' is not shared, because it holds a file that TeamForge does not move. Teammates get it with the next Project Baseline.",
                    $"'{place}'의 새 위치나 이름은 공유되지 않습니다. 안에 TeamForge가 옮기지 않는 파일이 있습니다. Host가 Project를 다시 올리면 전달됩니다.");
                else TeamForgeAssetEditService.Notice("move",
                    $"The new place or name of '{place}' is not shared: some kinds of files and names that not every computer takes are not. Teammates get it with the next Project Baseline.",
                    $"'{place}'의 새 위치나 이름은 공유되지 않습니다. 옮길 수 없는 종류이거나, 모든 컴퓨터에서 쓸 수 있는 이름이 아닙니다. Host가 Project를 다시 올리면 전달됩니다.");
            }
            if (mine.Count > MaximumAtOnce) TeamForgeAssetEditService.Notice("moves",
                $"{mine.Count} assets were moved together. Teammates get their new places with the next Project Baseline.",
                $"asset {mine.Count}개를 한꺼번에 옮겨서 새 위치가 공유되지 않습니다. Host가 Project를 다시 올리면 전달됩니다.");
            foreach (var (guid, path) in mine)
            {
                var isHeld = mine.Count > MaximumAtOnce || held.Contains(path);
                foreach (var place in held) isHeld |= path.StartsWith(place + "/", StringComparison.Ordinal);
                if (!isHeld) ToSend.Add(guid);
                // Or whoever joins next would get it back to where it was.
                else if (Paths.ContainsKey(guid) || IsInFlight(guid) || Unanswered.ContainsKey(guid)) ToForget.Add(guid);
            }
        }

        // While the connection is away it shows later.
        private static bool IsCodeShared => TeamForgeConnectionService.State != TeamForgeConnectionState.Connected || TeamForgeConnectionService.AssetScriptsAvailable;

        // The scripts that teammates moved and the user did not take yet.
        internal static void AddOffers(List<TeamForgeSharedScripts.Offer> offers)
        {
            if (!TeamForgeConnectionService.AssetScriptsAvailable || !TeamForgeConnectionService.AssetMovesAvailable) return;
            foreach (var pair in Paths)
            {
                var (guid, path) = (pair.Key, pair.Value);
                if (!TeamForgeMediaFiles.IsCode(path) || ToPlace.Contains(guid) || ToSend.Contains(guid) || ToForget.Contains(guid) || IsInFlight(guid) ||
                    !TeamForgeNewAssets.IsHere(guid)) continue;
                var here = AssetDatabase.GUIDToAssetPath(guid);
                if (here == path || !IsSameKind(here, path) || (Elsewhere.TryGetValue(guid, out var stays) && stays == here)) continue;
                offers.Add(new TeamForgeSharedScripts.Offer { Version = $"move:{guid}:{here}:{path}", Asset = guid, Path = path, MovedFrom = here, By = string.Empty,
                    // One in its place that was moved too is taken together with it.
                    IsBlocked = IsTaken(guid, path) && !(Paths.TryGetValue(GuidAt(path), out var next) && next != path) });
            }
        }

        // Exactly the place that was shown to the user.
        internal static void Take(string guid, string path)
        {
            if (Paths.TryGetValue(guid, out var now) && now == path) ToPlace.Add(guid);
            _nextTry = 0;
        }

        // By another file that does not leave.
        private static bool IsTaken(string guid, string path) => GuidAt(path) is var other && other != guid && !ToPlace.Contains(other) &&
            (File.Exists(path) || File.Exists(path + ".meta"));

        private static bool IsInFlight(string guid) => InFlight.Exists(move => move.asset == guid);

        // Outside Play Mode, once this Session's assets are known.
        internal static void Update()
        {
            if (!TeamForgeConnectionService.AssetMovesAvailable)
            {
                ToSend.Clear();
                ToForget.Clear();
                return;
            }
            Send();
            LookForFreed();
            Place();
        }

        private static void Send()
        {
            if (_requestId != null || ToSend.Count + ToForget.Count == 0) return;
            var moves = new List<TeamForgeAssetMoveDto>();
            for (; moves.Count < MaximumInMessage && ToForget.Count != 0; ToForget.RemoveAt(0))
                moves.Add(new TeamForgeAssetMoveDto { asset = ToForget[0], path = string.Empty });
            // What is taken back is for everyone, also for an Editor that gets no scripts.
            var isCode = moves.Count != 0 ? false : (bool?)null;
            foreach (var guid in ToSend.ToArray())
            {
                if (moves.Count == MaximumInMessage) break;
                var path = AssetDatabase.GUIDToAssetPath(guid);
                var isThisCode = TeamForgeMediaFiles.IsCode(path);
                if (guid == TeamForgeConnectionService.RequiredComponentSceneId)
                {
                    ToSend.Remove(guid);
                    TeamForgeAssetEditService.Notice("move " + guid, $"The new place or name of '{path}' is not shared: this Session shares the Colliders of that Scene " +
                        "as an earlier version did, by where the Scene is. Teammates get it with the next Project Baseline.",
                        $"'{path}'의 새 위치나 이름은 공유되지 않습니다. 이 Session은 이전 방식으로 그 Scene의 Collider를 공유하고 있습니다. Host가 Project를 다시 올리면 전달됩니다.");
                    continue;
                }
                // Or it was deleted since.
                var isShared = TeamForgeNewAssets.IsHere(guid) && IsMovedPath(path) && (!isThisCode || TeamForgeConnectionService.AssetScriptsAvailable);
                // A script goes once this Project compiles with it there, and scripts go in a message of their own.
                if (isShared && ((isThisCode && (EditorApplication.isCompiling || EditorUtility.scriptCompilationFailed)) || (isCode ?? isThisCode) != isThisCode)) continue;
                ToSend.Remove(guid);
                if (!isShared) continue;
                isCode = isThisCode;
                TeamForgeSharedFolders.ShareFor(path);
                moves.Add(new TeamForgeAssetMoveDto { asset = guid, path = path });
            }
            if (moves.Count == 0) return;
            var message = new AssetMovesMessage
            {
                type = "asset_moves",
                protocolVersion = TeamForgeProtocol.Version,
                requestId = Guid.NewGuid().ToString("N"),
                userId = TeamForgeConnectionService.Settings.UserId.Trim(),
                moves = moves.ToArray(),
            };
            if (TeamForgeConnectionService.SendAssetMoves(message))
            {
                _requestId = message.requestId;
                InFlight.AddRange(moves);
            }
            else Queue(moves);
        }

        internal static void OnMessage(string type, string json, string connection)
        {
            if (type == "asset_moves_snapshot")
            {
                foreach (var move in TeamForgeProtocol.Deserialize<AssetMovesSnapshotMessage>(json)?.moves ?? Array.Empty<TeamForgeAssetMoveDto>()) Receive(move, true);
                return;
            }
            var applied = TeamForgeProtocol.Deserialize<AssetMovesAppliedMessage>(json);
            if (applied?.moves == null) return;
            if (applied.connectionId != connection)
            {
                foreach (var move in applied.moves) Receive(move, false);
                // More of the same folder can follow.
                if (applied.moves.Length == MaximumInMessage) _nextTry = EditorApplication.timeSinceStartup + RetrySeconds;
            }
            else if (applied.requestId == _requestId)
            {
                foreach (var move in InFlight) Put(move);
                InFlight.Clear();
                _requestId = null;
            }
        }

        // The assets stay where the user put them.
        internal static void OnRefused(ProtocolErrorMessage error)
        {
            if (error?.requestId == null || error.requestId != _requestId) return;
            var path = AssetDatabase.GUIDToAssetPath(InFlight[0].asset);
            foreach (var move in InFlight) Elsewhere[move.asset] = AssetDatabase.GUIDToAssetPath(move.asset);
            InFlight.Clear();
            _requestId = null;
            TeamForgeAssetEditService.Notice("moves refused", $"The new place or name of '{path}' is not shared: " +
                (error.code == "asset_moves_limit" ? "this Session cannot hold more moved assets" : "the Coordinator did not take it") +
                ". Teammates get it with the next Project Baseline.",
                $"'{path}'의 새 위치나 이름은 공유되지 않습니다. " + (error.code == "asset_moves_limit" ? "이 Session에서 옮길 수 있는 수를 넘었습니다." : "Session이 받지 않았습니다.") +
                " Host가 Project를 다시 올리면 전달됩니다.");
        }

        private static void Put(TeamForgeAssetMoveDto move)
        {
            if (move.path.Length != 0) Paths[move.asset] = move.path;
            else Paths.Remove(move.asset);
        }

        // Checked again although the Coordinator did: this moves the user's own files.
        private static void Receive(TeamForgeAssetMoveDto move, bool isSnapshot)
        {
            if (!TeamForgeMediaFiles.IsGuid(move?.asset) || move.path == null || (move.path.Length != 0 && !IsMovedPath(move.path)))
            {
                TeamForgeDiagnostics.Warning("Rejected an invalid move of an asset.");
                return;
            }
            var guid = move.asset;
            var isNews = !(Paths.TryGetValue(guid, out var before) && before == move.path) &&
                !(isSnapshot && Unanswered.TryGetValue(guid, out var mine) && mine == move.path);
            Put(move);
            // Mine reaches the Coordinator after this one, unless a teammate moved it while this Editor was away.
            if (!isNews || IsInFlight(guid) || (!isSnapshot && (ToSend.Contains(guid) || ToForget.Contains(guid)))) return;
            ToSend.Remove(guid);
            ToForget.Remove(guid);
            Elsewhere.Remove(guid);
            Named.Remove(guid);
            Beside.Remove(guid);
            // A script waits for the user, also when they took it for another place before.
            if (move.path.Length != 0 && !TeamForgeMediaFiles.IsCode(move.path)) ToPlace.Add(guid);
            else ToPlace.Remove(guid);
        }

        // The user gave the other file another name, or deleted it.
        private static void LookForFreed()
        {
            var now = EditorApplication.timeSinceStartup;
            if (Beside.Count == 0 || now < _nextLook) return;
            _nextLook = now + RetrySeconds;
            Beside.RemoveWhere(guid =>
            {
                if (!Elsewhere.TryGetValue(guid, out var here) || AssetDatabase.GUIDToAssetPath(guid) != here || !TryGetPlace(guid, out var place)) return true;
                if (File.Exists(place) || File.Exists(place + ".meta") || Directory.Exists(place) || GuidAt(place).Length != 0) return false;
                ToPlace.Add(guid);
                return true;
            });
        }

        // Never while a script compiles or in the middle of a drag.
        private static void Place()
        {
            var now = EditorApplication.timeSinceStartup;
            if (ToPlace.Count == 0 || now < _nextTry || GUIUtility.hotControl != 0 || EditorApplication.isCompiling) return;
            _nextTry = now + RetrySeconds;
            var steps = new List<(string Guid, string From, string To, bool IsLast)>();
            var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var guid in new List<string>(ToPlace))
            {
                var from = AssetDatabase.GUIDToAssetPath(guid);
                // One that is not here yet is made at its place.
                if (!TeamForgeNewAssets.IsHere(guid) || !TryGetPlace(guid, out var path) || from == path)
                {
                    ToPlace.Remove(guid);
                    continue;
                }
                if (!from.StartsWith("Assets/", StringComparison.Ordinal) || !IsSameKind(from, path) || TeamForgeMediaFiles.IsBehindLink(from) || TeamForgeMediaFiles.IsBehindLink(path))
                {
                    GiveUp(guid, from, "it is another kind of asset here, or its folder is a link to another place");
                    continue;
                }
                // Under another name Unity would not find its class. The user is asked again once the place is free.
                if (TeamForgeMediaFiles.IsCode(path) && IsTaken(guid, path))
                {
                    ToPlace.Remove(guid);
                    continue;
                }
                // Unity would ask what to do with the unsaved changes.
                if (TeamForgeNewAssets.IsBeingEdited(guid, from) || (AssetImporter.GetAtPath(from) is { } importer && EditorUtility.IsDirty(importer))) continue;
                var to = StepOf(guid, from, path, out var isLast);
                if (to == from)
                {
                    ToPlace.Remove(guid);
                    Elsewhere[guid] = from;
                    Beside.Add(guid);
                }
                else if (to != null && taken.Add(to)) steps.Add((guid, from, to, isLast));
            }
            if (steps.Count == 0) return;
            Move(steps);
            _nextTry = 0;
        }

        private static void GiveUp(string guid, string from, string reason)
        {
            ToPlace.Remove(guid);
            Elsewhere[guid] = from;
            if (!Paths.ContainsKey(guid)) return;
            TeamForgeDifferences.Warn("move " + guid, $"A teammate moved '{from}' to '{Paths[guid]}'. It stays where it is in your Project: {reason}.",
                $"팀원이 '{from}'을(를) '{Paths[guid]}'(으)로 옮겼지만, 내 프로젝트에서는 옮기지 못해 그대로 뒀습니다.");
        }

        // Where it can go now: null to wait, or `from` to stay.
        private static string StepOf(string guid, string from, string path, out bool isLast)
        {
            isLast = true;
            if (string.Equals(from, path, StringComparison.OrdinalIgnoreCase))
            {
                // Not worth a second folder where the letters' case does not count.
                if (Path.GetFileName(from) == Path.GetFileName(path)) return from;
            }
            else
            {
                if (!File.Exists(path) && !File.Exists(path + ".meta") && !Directory.Exists(path)) return path;
                if (!ToPlace.Contains(GuidAt(path))) return IsBeside(from, path) ? from : FreePathFor(path);
                // The one that has the place leaves too, unless it waits for this one.
                if (!IsInCircle(guid)) return null;
            }
            // Aside first, and from there to its place.
            isLast = false;
            return FreePathFor(path.Insert(path.LastIndexOf('.'), " 1"));
        }

        // Null while Unity has not noticed a file that is there.
        private static string FreePathFor(string path) => AssetDatabase.GenerateUniqueAssetPath(path) is var free && !File.Exists(free) ? free : null;

        private static string GuidAt(string path) => AssetDatabase.AssetPathToGUID(path, AssetPathToGUIDOptions.OnlyExistingAssets);

        // Such as two that change names with each other.
        private static bool IsInCircle(string guid)
        {
            var next = guid;
            for (var count = 0; count < ToPlace.Count; count++)
            {
                next = Paths.TryGetValue(next, out var path) ? GuidAt(path) : string.Empty;
                if (next == guid) return true;
                if (!ToPlace.Contains(next)) return false;
            }
            return false;
        }

        // It has a number already because its place was taken.
        private static bool IsBeside(string from, string path)
        {
            var extension = Path.GetExtension(path);
            var name = path.Substring(0, path.Length - extension.Length) + " ";
            return from.Length > name.Length + extension.Length && from.StartsWith(name, StringComparison.Ordinal) &&
                int.TryParse(from.Substring(name.Length, from.Length - name.Length - extension.Length), out _);
        }

        private static void Move(List<(string Guid, string From, string To, bool IsLast)> steps)
        {
            var before = steps.ConvertAll(step =>
            {
                // A Material's values are shared already and only wait for the user to save the Project.
                if (!TeamForgeNewAssets.IsWhole(step.From)) AssetDatabase.SaveAssetIfDirty(new GUID(step.Guid));
                return (Version: TeamForgeNewAssets.VersionToMove(step.Guid, step.From), Stamp: TeamForgeMediaFiles.StampOf(step.From),
                    IsUnsent: TeamForgeMediaAssets.IsUnsentData(step.Guid, step.From));
            });
            var errors = new string[steps.Count];
            foreach (var step in steps) Placing.Add(step.Guid);
            var done = new List<string>();
            try
            {
                MoveFolders(steps);
                foreach (var step in steps) TeamForgeNewAssets.EnsureFolder(FolderOf(step.To));
                AssetDatabase.StartAssetEditing();
                try
                {
                    for (var index = 0; index < steps.Count; index++)
                        if (AssetDatabase.GUIDToAssetPath(steps[index].Guid) != steps[index].To) errors[index] = AssetDatabase.MoveAsset(steps[index].From, steps[index].To);
                }
                finally { AssetDatabase.StopAssetEditing(); }
                for (var index = 0; index < steps.Count; index++)
                {
                    var (guid, from, _, isLast) = steps[index];
                    if (!string.IsNullOrEmpty(errors[index]))
                    {
                        GiveUp(guid, from, errors[index]);
                        continue;
                    }
                    var here = AssetDatabase.GUIDToAssetPath(guid);
                    TeamForgeNewAssets.NoteRenamed(guid, here, before[index].Version);
                    if (!before[index].IsUnsent) TeamForgeMediaAssets.NoteMoved(guid, here, before[index].Stamp);
                    if (!TryGetPlace(guid, out var place) || here != place)
                    {
                        Elsewhere[guid] = here;
                        if (isLast) Beside.Add(guid);
                    }
                    else
                    {
                        Elsewhere.Remove(guid);
                        // It says that the name is another one.
                        if (Named.Remove(guid)) TeamForgeDifferences.Remove(guid);
                    }
                    if (!isLast) continue;
                    ToPlace.Remove(guid);
                    done.Add($"'{from}' to '{here}'");
                }
                foreach (var step in steps) RemoveEmptied(FolderOf(step.From));
            }
            finally { Placing.Clear(); }
            if (done.Count != 0) TeamForgeDiagnostics.Info($"Moved {done.Count} asset(s) as a teammate did: {string.Join(", ", done)}");
        }

        // One whose files all go to one new place goes there itself, and keeps its GUID: a Sprite Atlas can name folders.
        private static void MoveFolders(List<(string Guid, string From, string To, bool IsLast)> steps)
        {
            var places = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var step in steps) if (step.IsLast) places[step.From] = step.To;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var place in places)
            {
                // The one that was moved can be further up.
                var folders = new Stack<(string From, string To)>();
                for (var (from, to) = (FolderOf(place.Key), FolderOf(place.Value)); from != "Assets" && to != "Assets" && from != to; (from, to) = (FolderOf(from), FolderOf(to)))
                {
                    folders.Push((from, to));
                    if (Path.GetFileName(from) != Path.GetFileName(to)) break;
                }
                while (folders.Count != 0)
                {
                    var (from, to) = folders.Pop();
                    if (!seen.Add(from) || Directory.Exists(to) || !AssetDatabase.IsValidFolder(from) || to.StartsWith(from + "/", StringComparison.Ordinal) ||
                        !GoesAsAWhole(from, to, places)) continue;
                    TeamForgeNewAssets.EnsureFolder(FolderOf(to));
                    // When it cannot, its files still go one by one.
                    AssetDatabase.MoveAsset(from, to);
                    break;
                }
            }
        }

        private static bool GoesAsAWhole(string from, string to, Dictionary<string, string> places)
        {
            foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
            {
                var path = file.Replace('\\', '/');
                if (path.EndsWith(".meta", StringComparison.OrdinalIgnoreCase) || Path.GetFileName(path).StartsWith(".", StringComparison.Ordinal)) continue;
                if (!places.TryGetValue(path, out var target) || target != to + path.Substring(from.Length)) return false;
            }
            return true;
        }

        // The folder that was moved is gone for the teammate too.
        internal static void RemoveEmptied(string folder)
        {
            for (; folder != "Assets" && !TeamForgeSharedFolders.IsShared(folder) && Directory.Exists(folder) && Directory.GetFileSystemEntries(folder).Length == 0; folder = FolderOf(folder))
                if (!AssetDatabase.DeleteAsset(folder)) return;
        }
    }
}
