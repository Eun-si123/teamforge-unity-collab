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
        private static class LastLook
        {
            private const double GoodForSeconds = 2.0;
            private const int LargeSceneObjects = 500;
            private const double PauseForEachSecond = 4.0;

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
                BindReturnedObjects();
                ApplyMissedRows();
                FollowObjectsToOtherScenes();
                if (!TryCaptureAllLoadedScenes(false, out ByScene, out Objects, out var error))
                {
                    Clear();
                    SetStatus(error);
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
