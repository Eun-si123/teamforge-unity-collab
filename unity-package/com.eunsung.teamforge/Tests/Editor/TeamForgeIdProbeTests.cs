using System.Collections;
using System.Collections.Generic;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;

namespace EunSung.TeamForge.Tests
{
    public sealed class TeamForgeIdProbeTests
    {
        [UnityTest, Category("Trial")]
        public IEnumerator Probe([Values("undo", "gone", "cleared", "created+undo", "undo+redo")] string how, [Values(0, 1, 10)] int frames)
        {
            var text = "DIAG ids " + how + " after " + frames + " frames:";
            for (var round = 0; round < 5; round++)
            {
                var before = new GameObject("Before");
                if (how == "created+undo") Undo.RegisterCreatedObjectUndo(before, "Create");
                Undo.IncrementCurrentGroup();
                yield return null;
                var (id, place) = (before.GetEntityId(), before.transform.GetEntityId());
                if (how == "gone") Object.DestroyImmediate(before);
                else Undo.DestroyObjectImmediate(before);
                if (how == "cleared") Undo.ClearAll();
                if (how == "undo+redo") { Undo.PerformUndo(); Undo.PerformRedo(); }
                for (var frame = 0; frame < frames; frame++) yield return null;
                var made = new List<GameObject>();
                var (same, samePlace) = (-1, -1);
                for (var index = 0; index < 200; index++)
                {
                    made.Add(new GameObject("After " + index));
                    if (same < 0 && made[index].GetEntityId() == id) same = index;
                    if (samePlace < 0 && made[index].transform.GetEntityId() == place) samePlace = index;
                }
                text += $" {id} {(same < 0 ? "new" : "again at " + same)} {(samePlace < 0 ? "new" : "again at " + samePlace)} old {(before == null ? "gone" : "back as " + before.name)};";
                foreach (var one in made) Object.DestroyImmediate(one);
            }
            Debug.Log(text);
        }
    }
}
