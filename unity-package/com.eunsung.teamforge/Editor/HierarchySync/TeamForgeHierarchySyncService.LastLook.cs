using System;
using System.Collections.Generic;
using System.Diagnostics;
using UnityEditor;
using UnityEngine;

namespace EunSung.TeamForge
{
    // Finding what changed means looking at every object of the open Scenes,
    // which takes a while in a large one, and one change is sent at a time
    // (#1143). So one look serves all the new objects of a paste, all that were moved or edited together, and
    // those that are shared anew because their Prefab changed, as long as nothing else happens here,
    // and a look that found nothing is not followed by the next at once while teammates change one
    // thing after another.
    public static partial class TeamForgeHierarchySyncService
    {
        // With more than these a look takes long enough to notice. A test can have it at once.
        internal static int LargeSceneObjects = 500;

        private static class LastLook
        {
            private const double GoodForSeconds = 2.0;
            private const double PauseForEachSecond = 4.0;
            private const double SecondsAfterTeammate = 5.0;
            private const double SecondsUntilTold = 1.0;

            internal static Dictionary<string, List<TeamForgeHierarchyState>> ByScene;
            internal static Dictionary<string, GameObject> Objects;
            // False once rows were changed to what teammates have.
            internal static bool IsAsFound;
            // The next change can be sent without another look.
            internal static bool GoesOn;
            internal static double NextAt;
            internal static int Count;
            private static double _at;
            private static double _took;
            private static double _theirsUntil;
            private static double _laterAt;

            // Unity says after a frame that the Hierarchy changed, but not who did it. When a teammate's
            // change was just made here it was that one. Unity tells of what the user does in another
            // way too, and what a tool did at the same moment is found a little later.
            internal static bool WaitsAfterTeammate()
            {
                // More of this user's change is still to go, which needs a new look now.
                if (Authoritative.Count <= LargeSceneObjects || GoesOn) return false;
                // What was found before does not have it, which is no deletion made here.
                IsAsFound = false;
                var now = EditorApplication.timeSinceStartup;
                _theirsUntil = now + SecondsUntilTold;
                if (_laterAt == 0.0) _laterAt = now + SecondsAfterTeammate;
                return true;
            }

            internal static bool IsToldOfTeammate()
            {
                var isTheirs = EditorApplication.timeSinceStartup < _theirsUntil;
                _theirsUntil = 0.0;
                return isTheirs;
            }

            internal static bool IsDue => _laterAt != 0.0 && EditorApplication.timeSinceStartup >= _laterAt;

            // A script can destroy one that it found. Unity tells of that later.
            internal static bool IsRecent
            {
                get
                {
                    if (!GoesOn || EditorApplication.timeSinceStartup - _at >= GoodForSeconds) return false;
                    foreach (var target in Objects.Values) if (target == null) return false;
                    return true;
                }
            }

            internal static bool Take()
            {
                var watch = Stopwatch.StartNew();
                Count++;
                _laterAt = _theirsUntil = 0.0;
                BindReturnedObjects();
                ApplyMissedRows();
                FollowObjectsToOtherScenes();
                if (!TryCaptureAllLoadedScenes(false, out ByScene, out Objects, out var error))
                {
                    Clear();
                    SetStatus(error, "지금 바꾸는 것을 아직 공유하지 못하고 있어요. 자세한 이유는 고급 창에 있어요.");
                    return false;
                }
                IsAsFound = true;
                _at = EditorApplication.timeSinceStartup;
                _took = watch.Elapsed.TotalSeconds;
                return true;
            }

            // After an object made, moved or edited here was accepted, or one that is shared anew was
            // deleted for that, and nothing else came in between.
            internal static bool CanGoOn(HierarchyAppliedMessage message, bool isRenewal) => ByScene != null && IsAsFound &&
                (isRenewal || (IsOneOfMany(message.kind) && message.deletedObjectIds.Length == 0)) &&
                !message.componentTopologyChanged && !message.replayed && _nativePrimitiveOrigin == null;

            private static bool IsOneOfMany(string kind) => kind is "create_object" or "reparent_object" or "reorder_sibling" or
                "rename_object" or "set_active_state" or "set_object_settings";

            internal static void Finish()
            {
                if (IsOneOfMany(_pendingOperation?.Kind) ||
                    (_pendingOperation?.Kind == "delete_object" && IsRetired(_pendingOperation.SceneId, _pendingOperation.ObjectId))) return;
                if (_pendingOperation == null && Objects?.Count > LargeSceneObjects) NextAt = _at + _took * PauseForEachSecond;
                Clear();
            }

            internal static void Forget()
            {
                Clear();
                NextAt = 0.0;
                _laterAt = _theirsUntil = 0.0;
            }

            private static void Clear()
            {
                (ByScene, Objects) = (null, null);
                GoesOn = false;
                _took = 0.0;
            }
        }
    }
}
