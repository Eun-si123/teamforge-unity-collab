using System;
using System.Collections;
using System.IO;
using System.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;

namespace EunSung.TeamForge.Tests
{
    // Trial only: which importer Unity gives to kinds of files that are not shared yet.
    public sealed partial class TeamForgeRealServerE2ETests
    {
        [Test, Category("Trial")]
        public void ProbeImporters()
        {
            LogAssert.ignoreFailingMessages = true;
            var folder = "Assets/__ImporterProbe";
            Directory.CreateDirectory(folder);
            var texts = new[]
            {
                ("Star.svg", "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"32\" height=\"32\"><rect width=\"16\" height=\"16\" fill=\"#ff0000\"/></svg>"),
                ("Look.cube", "LUT_3D_SIZE 2\n0 0 0\n1 0 0\n0 1 0\n1 1 0\n0 0 1\n1 0 1\n0 1 1\n1 1 1\n"),
                ("Part.glslinc", "// nothing\n"), ("Rays.raytrace", "// nothing\n"), ("Build.androidlib", ""), ("Link.jslib", "mergeInto(LibraryManager.library, {});\n"), ("Native.mm", "// nothing\n"),
                ("Page.fnt", "info\n"), ("Data.bin", "x"), ("Query.sql", "select 1"), ("Say.lua", "return 1"), ("Line.ink", "Hello"), ("Set.toml", "a = 1"), ("Table.tsv", "a\tb"),
            };
            foreach (var (name, text) in texts) File.WriteAllText(folder + "/" + name, text);
            AssetDatabase.Refresh();
            foreach (var (name, _) in texts)
            {
                var path = folder + "/" + name;
                Debug.Log($"IMPORTER {name}: {AssetDatabase.GetMainAssetTypeAtPath(path)?.FullName} by {AssetImporter.GetAtPath(path)?.GetType().FullName}\n{(File.Exists(path + ".meta") ? File.ReadAllText(path + ".meta") : "no meta")}\n");
            }
            var type = AppDomain.CurrentDomain.GetAssemblies().SelectMany(one => { try { return one.GetTypes(); } catch { return Type.EmptyTypes; } }).FirstOrDefault(one => one.Name == "SVGImporter");
            Debug.Log("IMPORTER SVGImporter is " + type?.AssemblyQualifiedName);
            foreach (var place in new[] { "Resources/PackageManager/BuiltInPackages", "Data/Resources/PackageManager/BuiltInPackages" })
                if (Directory.Exists(EditorApplication.applicationContentsPath + "/" + place))
                    Debug.Log("IMPORTER packages " + string.Join(" ", Directory.GetDirectories(EditorApplication.applicationContentsPath + "/" + place).Select(Path.GetFileName)));
            AssetDatabase.DeleteAsset(folder);
        }

        // What Unity says of a value that changes in the frame in which the object gets a Component.
        [UnityTest, Category("Trial")]
        public IEnumerator ProbeEvents([Values] bool isInstance, [Values("clear", "clear component", "flush clear", "flush clear component", "flush clear add")] string what)
        {
            LogAssert.ignoreFailingMessages = true;
            var above = new GameObject("Above");
            var target = new GameObject("Eventful", typeof(TeamForgeComponentEditProbe));
            var path = "Assets/__EventProbe.prefab";
            if (isInstance) PrefabUtility.SaveAsPrefabAssetAndConnect(target, path, InteractionMode.AutomatedAction);
            new GameObject("Inside").transform.SetParent(target.transform);
            yield return null;
            yield return null;
            var said = "";
            void Note(ref ObjectChangeEventStream stream)
            {
                for (var index = 0; index < stream.length; index++)
                {
                    said += " " + stream.GetEventType(index);
                    if (stream.GetEventType(index) != ObjectChangeKind.ChangeGameObjectOrComponentProperties) continue;
                    stream.GetChangeGameObjectOrComponentPropertiesEvent(index, out var change);
                    said += "(" + TeamForgeHierarchySyncService.ObjectOf(change)?.GetType().Name + ")";
                }
                said += ";";
            }
            UndoPropertyModification[] Modified(UndoPropertyModification[] all)
            {
                foreach (var one in all) said += " undo[" + one.currentValue?.target?.GetType().Name + "." + one.currentValue?.propertyPath + "]";
                return all;
            }
            ObjectChangeEvents.changesPublished += Note;
            Undo.postprocessModifications += Modified;
            try
            {
                Undo.IncrementCurrentGroup();
                var probe = target.GetComponent<TeamForgeComponentEditProbe>();
                if (what == "plain add first") target.AddComponent<BoxCollider>();
                Undo.RecordObject(probe, "Aim");
                probe.anchor = above.transform;
                probe.title = "aims";
                if (what.StartsWith("flush")) Undo.FlushUndoRecordObjects();
                switch (what)
                {
                    case "clear": case "flush clear": Undo.ClearUndo(target); break;
                    case "clear component": case "flush clear component": Undo.ClearUndo(probe); break;
                    case "flush clear add": target.AddComponent<BoxCollider>(); Undo.ClearUndo(target); break;
                    case "undo add": Undo.AddComponent<BoxCollider>(target); break;
                    case "plain add": target.AddComponent<BoxCollider>(); break;
                    case "child add": target.transform.GetChild(0).gameObject.AddComponent<BoxCollider>(); break;
                    case "parent change": above.AddComponent<BoxCollider>(); break;
                    case "reparent": target.transform.SetParent(above.transform); break;
                }
                yield return null;
                yield return null;
                yield return null;
            }
            finally
            {
                ObjectChangeEvents.changesPublished -= Note;
                Undo.postprocessModifications -= Modified;
            }
            Debug.Log($"EVENTS {(isInstance ? "instance" : "plain")} {what}:{said}");
            UnityEngine.Object.DestroyImmediate(target);
            UnityEngine.Object.DestroyImmediate(above);
            AssetDatabase.DeleteAsset(path);
        }
    }
}
