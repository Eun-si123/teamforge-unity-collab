using System.Diagnostics;
using System.IO;
using System.Linq;
using NUnit.Framework;
using UnityEditor;

namespace EunSung.TeamForge.Tests
{
    public sealed class TeamForgeLibraryProbeTests
    {
        private static void Bash(string script)
        {
            File.WriteAllText("/tmp/probe.sh", "set -e\n" + script);
            using (var process = Process.Start(new ProcessStartInfo("bash", "/tmp/probe.sh") { UseShellExecute = false }))
            {
                process.WaitForExit();
                Assert.That(process.ExitCode, Is.Zero, script);
            }
        }

        private static string Open(string project, string what)
        {
            var log = $"/tmp/{what}.log";
            var watch = Stopwatch.StartNew();
            using (var process = Process.Start(new ProcessStartInfo(EditorApplication.applicationPath,
                $"-batchmode -nographics -quit -projectPath \"{project}\" -logFile \"{log}\"") { UseShellExecute = false }))
            {
                process.WaitForExit();
                var lines = File.ReadAllLines(log);
                var imports = lines.Where(line => line.StartsWith("Start importing ")).ToArray();
                return $"PROBE {what}: {watch.Elapsed.TotalSeconds:0.0} s, exit {process.ExitCode}, {imports.Length} imports\n  " +
                    string.Join("\n  ", imports.Take(12).Select(line => line.Substring(0, System.Math.Min(170, line.Length)))) + "\n  " +
                    string.Join("\n  ", lines.Where(line => line.Contains("ebuild") || line.Contains("Library") && line.Contains("rror") || line.Contains("Refresh:") || line.Contains("sset Pipeline Refresh")).Take(12)
                        .Select(line => line.Substring(0, System.Math.Min(200, line.Length)))) + "\n";
            }
        }

        [Test, Timeout(3600000), Category("Trial")]
        public void WhatANewFolderImportsWithTheLibraryOfAnother()
        {
            Bash("rm -rf /tmp/p1 /tmp/p2 /tmp/p3 /tmp/p4; mkdir /tmp/p1; cp -r Assets Packages ProjectSettings /tmp/p1/; " +
                "if [ -d ../unity-package ]; then ln -s \"$(realpath ../unity-package)\" /tmp/unity-package; fi\n" +
                "mkdir -p /tmp/p1/Assets/Pack; for i in $(seq 1 150); do head -c 3000000 /dev/urandom > /tmp/raw; " +
                "printf 'P6\\n1000 1000\\n255\\n' > /dev/null; { printf 'BM'; printf '\\x36\\xc6\\x2d\\x00\\x00\\x00\\x00\\x00\\x36\\x00\\x00\\x00\\x28\\x00\\x00\\x00\\xe8\\x03\\x00\\x00\\xe8\\x03\\x00\\x00\\x01\\x00\\x18\\x00\\x00\\x00\\x00\\x00\\x00\\xc6\\x2d\\x00\\x00\\x00\\x00\\x00\\x00\\x00\\x00\\x00\\x00\\x00\\x00\\x00\\x00\\x00\\x00\\x00'; cat /tmp/raw; } > /tmp/p1/Assets/Pack/T$i.bmp; done; ls /tmp/p1/Packages; cat /tmp/p1/Packages/manifest.json");
            var text = Open("/tmp/p1", "first");
            text += Open("/tmp/p1", "first-again");
            Bash("ls -la /tmp/p1/Library > /tmp/library.txt; sleep 2\n" +
                "for p in p2 p3 p4; do mkdir /tmp/$p; cp -r /tmp/p1/Assets /tmp/p1/Packages /tmp/p1/ProjectSettings /tmp/$p/; printf 'x' >> /tmp/$p/Assets/Pack/T7.bmp; done\n" +
                "mkdir /tmp/p2/Library; for n in SourceAssetDB ArtifactDB Artifacts PackageCache ShaderCache ShaderCache.db EditorUserBuildSettings.asset BuildProfileContext.asset BuildProfiles; do if [ -e /tmp/p1/Library/$n ]; then cp -r /tmp/p1/Library/$n /tmp/p2/Library/; fi; done\n" +
                "cp -r /tmp/p1/Library /tmp/p3/Library");
            text += Open("/tmp/p2", "moved");
            text += Open("/tmp/p3", "whole-library");
            text += Open("/tmp/p4", "nothing");
            Bash("grep -c . /tmp/library.txt; for a in first moved; do for f in T1 T7 T100; do :; done; done");
            UnityEngine.Debug.Log(text + File.ReadAllText("/tmp/library.txt"));
        }
    }
}
