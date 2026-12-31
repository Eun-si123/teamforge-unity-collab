using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using NUnit.Framework;
using UnityEditor;
using Debug = UnityEngine.Debug;

namespace EunSung.TeamForge.Tests
{
    public sealed partial class TeamForgeRealServerE2ETests
    {
        [Test, Category("Trial")]
        public void ImportCost()
        {
            var path = "Assets/ImportCost.txt";
            var lines = new List<string>();
            for (var index = 0; index < 8; index++)
            {
                File.WriteAllText(path, "x" + index);
                var watch = Stopwatch.StartNew();
                AssetDatabase.ImportAsset(path);
                lines.Add($"import {watch.Elapsed.TotalMilliseconds:0.0}");
            }
            for (var index = 0; index < 3; index++)
            {
                var watch = Stopwatch.StartNew();
                AssetDatabase.Refresh();
                lines.Add($"refresh {watch.Elapsed.TotalMilliseconds:0.0}");
            }
            foreach (var type in TypeCache.GetTypesDerivedFrom<AssetPostprocessor>())
            {
                var method = type.GetMethod("OnPostprocessAllAssets", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                if (method == null || method.ContainsGenericParameters) continue;
                var args = new object[method.GetParameters().Length];
                for (var index = 0; index < args.Length; index++) args[index] = index == 0 ? new[] { path } : index < 4 ? Array.Empty<string>() : (object)false;
                var watch = Stopwatch.StartNew();
                try { for (var time = 0; time < 5; time++) method.Invoke(null, args); }
                catch (Exception exception) { lines.Add(type.FullName + " " + exception.InnerException?.Message); }
                lines.Add($"{watch.Elapsed.TotalMilliseconds / 5:0.00} {type.FullName}");
            }
            foreach (var name in new[] { "projectChanged", "delayCall", "update", "hierarchyChanged" })
            {
                var field = typeof(EditorApplication).GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic).FirstOrDefault(item => item.Name.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0 && typeof(Delegate).IsAssignableFrom(item.FieldType));
                if (field?.GetValue(null) is Delegate all)
                    foreach (var one in all.GetInvocationList()) lines.Add($"handler {name} {one.Method.DeclaringType?.FullName}.{one.Method.Name}");
            }
            AssetDatabase.DeleteAsset(path);
            foreach (var line in lines) Debug.LogFormat(UnityEngine.LogType.Log, UnityEngine.LogOption.NoStacktrace, null, "COST {0}", line);
        }
    }
}
