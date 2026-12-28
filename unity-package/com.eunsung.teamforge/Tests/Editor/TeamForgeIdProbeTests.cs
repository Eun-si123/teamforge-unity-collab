using System.Collections;
using System.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;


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

        [UnityTest, Category("Trial")]
        public IEnumerator Probe([Values("none", "transform", "object", "both", "all", "old", "both+move", "redo-both", "newer-both")] string how, [Values(false, true)] bool nested)
        {
            LogAssert.ignoreFailingMessages = true;
            var parent = nested ? new GameObject("Parent") : null;
            var target = new GameObject("Target");
            var child = new GameObject("Child");
            child.transform.SetParent(target.transform);
            if (nested) target.transform.SetParent(parent.transform);
            var other = new GameObject("Other");
            yield return null;
            Undo.IncrementCurrentGroup();
            Undo.RecordObject(other.transform, "Move other");
            other.transform.localPosition = Vector3.one;
            Undo.IncrementCurrentGroup();
            var old = target.transform;
            Undo.AddComponent(target, System.Type.GetType("UnityEngine.UI.Image, UnityEngine.UI"));
            Undo.IncrementCurrentGroup();
            yield return null;
            var text = "DIAG undo " + how + " nested " + nested + ": " + Now(target);
            if (how == "redo-both") { Undo.PerformUndo(); text += " / undone " + Now(target); }
            if (how == "newer-both") { Undo.RecordObject(target.transform, "Move"); target.transform.localPosition = Vector3.up; Undo.IncrementCurrentGroup(); }
            if (how == "transform" || how.Contains("both") || how == "all") Undo.ClearUndo(target.transform);
            if (how == "object" || how.Contains("both") || how == "all") Undo.ClearUndo(target);
            if (how == "all") foreach (var one in target.GetComponents<Component>()) Undo.ClearUndo(one);
            if (how == "old") { Undo.ClearUndo(old); }
            if (how == "both+move") target.transform.localPosition = Vector3.right;
            yield return null;
            Debug.Log(text + " / cleared " + Now(target));
            if (how == "redo-both") Undo.PerformRedo(); else Undo.PerformUndo();
            yield return null;
            Debug.Log("DIAG undo " + how + " nested " + nested + " one: " + Now(target) + " other " + other.transform.localPosition);
            if (how == "redo-both") Undo.PerformUndo(); else Undo.PerformUndo();
            yield return null;
            Debug.Log("DIAG undo " + how + " nested " + nested + " two: " + Now(target) + " other " + other.transform.localPosition);
            Undo.PerformRedo(); Undo.PerformRedo();
            yield return null;
            Debug.Log("DIAG undo " + how + " nested " + nested + " redone: " + Now(target) + " other " + other.transform.localPosition);
        }
    }
}
