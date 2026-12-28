using System;
using System.Collections;
using System.Collections.Generic;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace EunSung.TeamForge.Tests
{
    public sealed class TeamForgeIdProbeTests
    {
        private static string _events = "";

        private static void Note(ref ObjectChangeEventStream stream)
        {
            for (var index = 0; index < stream.length; index++) if (stream.GetEventType(index) != ObjectChangeKind.ChangeScene) _events += " " + stream.GetEventType(index);
        }

        [UnityTest, Category("Trial")]
        public IEnumerator Probe([Values("plain", "ui", "ui in ui", "converted")] string what,
            [Values("localPosition", "position", "anchored", "size", "rotation", "scale")] string change, [Values("flush", "read+flush", "frame", "read+frame")] string end)
        {
            Undo.ClearAll();
            var parent = new GameObject("Parent", typeof(RectTransform));
            var target = what is "plain" or "converted" ? new GameObject("Target") : new GameObject("Target", typeof(RectTransform));
            if (what == "ui in ui") target.transform.SetParent(parent.transform, false);
            if (what == "converted") target.AddComponent<CanvasRenderer>().gameObject.AddComponent(Type.GetType("UnityEngine.UI.Image, UnityEngine.UI"));
            yield return null;
            yield return null;
            Undo.IncrementCurrentGroup();
            _events = "";
            ObjectChangeEvents.changesPublished += Note;
            var place = target.transform;
            var rect = place as RectTransform;
            Undo.RecordObject(place, "Probe");
            switch (change)
            {
                case "localPosition": place.localPosition = new Vector3(3f, 4f, 0f); break;
                case "position": place.position = new Vector3(3f, 4f, 0f); break;
                case "anchored": if (rect != null) rect.anchoredPosition = new Vector2(3f, 4f); break;
                case "size": if (rect != null) rect.sizeDelta = new Vector2(3f, 4f); break;
                case "rotation": place.localRotation = Quaternion.Euler(10f, 20f, 30f); break;
                case "scale": place.localScale = Vector3.one * 2f; break;
            }
            if (end.StartsWith("read") && rect != null) _ = rect.anchoredPosition;
            if (end.EndsWith("flush")) Undo.FlushUndoRecordObjects();
            yield return null;
            yield return null;
            ObjectChangeEvents.changesPublished -= Note;
            var (undo, redo) = (new List<string>(), new List<string>());
            typeof(Undo).GetMethod("GetRecords", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic, null, new[] { undo.GetType(), redo.GetType() }, null)?.Invoke(null, new object[] { undo, redo });
            Debug.Log($"DIAG probe {what} | {change} | {end}: records {undo.Count}, events{_events}, now {place.localPosition} {(rect != null ? rect.anchoredPosition.ToString() : "")}");
            Object.DestroyImmediate(target);
            Object.DestroyImmediate(parent);
        }
    }
}
