using System;
using System.Collections;
using System.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace EunSung.TeamForge.Tests
{
    public sealed class TeamForgeIdProbeTests
    {
        private static string Now(GameObject target)
        {
            var roots = SceneManager.GetActiveScene().GetRootGameObjects();
            var text = roots.Count(root => root == null) + " null roots, ";
            if (target == null) return text + "gone";
            var transform = target.transform;
            text += transform == null ? "NO TRANSFORM" : transform.GetType().Name + " at " + transform.localPosition;
            return text + " [" + string.Join(",", target.GetComponents<Component>().Select(one => one == null ? "null" : one.GetType().Name)) + "]" +
                (transform != null && transform.parent != null ? " in " + transform.parent.name : "") + (transform != null ? " with " + transform.childCount : "");
        }

        private static void Clear(GameObject target) { Undo.ClearUndo(target.transform); Undo.ClearUndo(target); }

        // R reparent with Undo, r put back without, C clear, V convert, E a harmless Component, M move remotely, N a new root before it,
        // P the parent is deleted, p the new parent is put in something, S selection, G creation of the group with Undo, U undo.
        [UnityTest, Category("Trial")]
        public IEnumerator Probe([Values("GRVU", "GRVUU", "GRCVU", "GRCrVU", "GRrVU", "GRVCrU", "GRVrU", "GRCEVCMU", "GRCEVSU", "GRCEVSUU", "GRCEVMSUU", "GRVNU", "GRCVNSU", "GRCVpU", "GRCrCEVMSU", "GRCrCEVMSUU", "GCRVMU", "RVU", "RCVU", "VRU", "VRUU", "VRCrUU", "GVMRCrU", "GRCrEVXU", "VXU", "RVXU")] string steps)
        {
            LogAssert.ignoreFailingMessages = true;
            Undo.ClearAll();
            var first = new GameObject("First");
            var place = new GameObject("Place");
            var target = new GameObject("Target");
            var child = new GameObject("Child");
            child.transform.SetParent(target.transform);
            yield return null;
            var text = "DIAG steps " + steps + ":";
            foreach (var step in steps)
            {
                Undo.IncrementCurrentGroup();
                switch (step)
                {
                    case 'G': Undo.RegisterCreatedObjectUndo(target, "Group"); Undo.SetTransformParent(child.transform, target.transform, "Group"); break;
                    case 'R': Undo.SetTransformParent(target.transform, place.transform, "Parent"); break;
                    case 'r': target.transform.SetParent(null, false); break;
                    case 'C': Clear(target); break;
                    case 'V': Undo.AddComponent(target, Type.GetType("UnityEngine.UI.VerticalLayoutGroup, UnityEngine.UI")); break;
                    case 'E': Undo.AddComponent(target, Type.GetType("UnityEngine.EventSystems.EventTrigger, UnityEngine.UI")); break;
                    case 'M': Clear(target); target.transform.localPosition = Vector3.right; break;
                    case 'N': new GameObject("New").transform.SetSiblingIndex(0); break;
                    case 'p': Undo.ClearUndo(place.transform); place.transform.SetParent(first.transform, false); break;
                    case 'S': Selection.activeGameObject = first; break;
                    // Converted there without Undo, as a teammate's Component does here.
                    case 'X': Clear(target); target.transform.SetParent(first.transform, false); target.transform.SetSiblingIndex(0); break;
                    case 'U': if (target != null) Undo.PerformUndo(); break;
                }
                Undo.FlushUndoRecordObjects();
                yield return null;
                text += " " + step + " " + Now(target) + ";";
            }
            Debug.Log(text);
            foreach (var one in new[] { target, place, first }) if (one != null) Object.DestroyImmediate(one);
        }
    }
}
