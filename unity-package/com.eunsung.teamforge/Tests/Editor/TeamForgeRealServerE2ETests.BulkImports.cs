using System;
using System.Collections;
using System.IO;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;

namespace EunSung.TeamForge.Tests
{
    public sealed partial class TeamForgeRealServerE2ETests
    {
        [UnityTest]
        [Category("Trial")] public IEnumerator RealServer_BulkImportKeepsExistingEditAndSharesOnlySelectedNewFiles()
        {
            string folder = null;
            try
            {
                using (var live = new SavedSceneSession(() => new GameObject("Ground"), delayMilliseconds: 60))
                {
                    var peer = live.Teammate;
                    yield return live.JoinTeammate();
                    yield return live.Connect("ci-bulk-recovery");
                    yield return Until(() => TeamForgeAssetEditService.IsReady &&
                        SharedRow(GameObject.Find("Ground")) != null, "the Session");
                    folder = AssetDatabase.GUIDToAssetPath(AssetDatabase.CreateFolder(live.Folder,
                        "Bulk" + Guid.NewGuid().ToString("N").Substring(0, 8)));
                    var trackedPath = folder + "/Tracked.anim";
                    var tracked = new AnimationClip { frameRate = 60f };
                    AssetDatabase.CreateAsset(tracked, trackedPath);
                    var trackedId = TeamForgeAssetReference.Of(tracked);
                    string Received(string id) => peer.Files.FindLast(file => file.asset == id) is { } last
                        ? TeamForgeNewAssets.Unpack(last.data) : string.Empty;
                    yield return Until(() => Received(trackedId).Contains("m_SampleRate: 60") &&
                        !TeamForgeNewAssets.HasUnsent, "the initial saved animation");

                    const int count = TeamForgeNewAssets.MaximumAtOnce + 1;
                    string PathOf(int index) => folder + "/Imported " + index + ".anim";
                    AssetDatabase.StartAssetEditing();
                    try
                    {
                        for (int index = 0; index < count; index++)
                            AssetDatabase.CreateAsset(new AnimationClip { frameRate = 30f }, PathOf(index));
                        tracked.frameRate = 24f;
                        EditorUtility.SetDirty(tracked);
                        AssetDatabase.SaveAssetIfDirty(tracked);
                        AssetDatabase.ImportAsset(trackedPath);
                    }
                    finally { AssetDatabase.StopAssetEditing(); }

                    yield return Until(() => Received(trackedId).Contains("m_SampleRate: 24") &&
                        !TeamForgeNewAssets.HasUnsent, "the tracked save during the import");
                    Assert.That(peer.Files.FindAll(file => file.path.StartsWith(folder + "/Imported ", StringComparison.Ordinal)),
                        Is.Empty, "a package-sized new batch did not automatically publish");
                    Assert.That(AssetDatabase.FindAssets("t:AnimationClip", new[] { folder }).Length, Is.EqualTo(count + 1));

                    // An ordinary reimport alone does not change the held decision.
                    var chosen = new[] { AssetDatabase.AssetPathToGUID(PathOf(3)), AssetDatabase.AssetPathToGUID(PathOf(count - 1)) };
                    AssetDatabase.ImportAsset(PathOf(3), ImportAssetOptions.ForceUpdate);
                    Assert.That(TeamForgeNewAssets.QueueSelectedImports(new[] { chosen[0], chosen[1], chosen[0] }), Is.EqualTo(2));
                    Assert.That(TeamForgeNewAssets.QueueSelectedImports(chosen), Is.Zero, "selected files already queued");
                    yield return Until(() => peer.Files.Exists(file => file.path == PathOf(3)) &&
                        peer.Files.Exists(file => file.path == PathOf(count - 1)) && !TeamForgeNewAssets.HasUnsent,
                        "exactly the chosen files");
                    Assert.That(peer.Files.FindAll(file => file.path.StartsWith(folder + "/Imported ", StringComparison.Ordinal)).Count, Is.EqualTo(2));
                    Assert.That(TeamForgeNewAssets.QueueSelectedImports(chosen), Is.Zero);
                    Assert.That(peer.Refusals, Is.Empty);
                    // A collaborator joining after the import receives the same latest saved
                    // version and only the explicitly selected new files, not all 501.
                    using (var late = new ProtocolTeammate("ci-bulk-late", readAssetSnapshots: true))
                    {
                        yield return live.Join(late);
                        yield return Until(() => late.Files.Exists(file => file.asset == trackedId &&
                            TeamForgeNewAssets.Unpack(file.data).Contains("m_SampleRate: 24")) &&
                            late.Files.Exists(file => file.path == PathOf(3)) &&
                            late.Files.Exists(file => file.path == PathOf(count - 1)), "the late collaborator's files");
                        Assert.That(late.Files.FindAll(file => file.path.StartsWith(folder + "/Imported ", StringComparison.Ordinal)).Count,
                            Is.EqualTo(2));
                        Assert.That(late.Refusals, Is.Empty);
                    }
                    Assert.That(TeamForgeNewAssets.QueueSelectedImports(new[] { AssetDatabase.AssetPathToGUID(folder) }), Is.EqualTo(count - 2), "all others, by their folder");
                }
            }
            finally
            {
                if (!string.IsNullOrEmpty(folder)) AssetDatabase.DeleteAsset(folder);
            }
        }
        [UnityTest]
        [Category("Trial")] public IEnumerator RealServer_BulkMediaKeepsExistingChangeAndSharesSelectedLatestBytes()
        {
            string folder = null;
            try
            {
                using (var live = new SavedSceneSession(() => new GameObject("Ground"), delayMilliseconds: 60))
                {
                    var peer = live.Teammate;
                    yield return live.JoinTeammate();
                    yield return live.Connect("ci-bulk-media");
                    yield return Until(() => TeamForgeAssetEditService.IsReady &&
                        SharedRow(GameObject.Find("Ground")) != null, "the Session");
                    folder = AssetDatabase.GUIDToAssetPath(AssetDatabase.CreateFolder(live.Folder,
                        "BulkMedia" + Guid.NewGuid().ToString("N").Substring(0, 8)));
                    var trackedPath = folder + "/Tracked.tga";
                    var first = Image(8, 10);
                    var revised = Image(16, 11);
                    File.WriteAllBytes(trackedPath, first);
                    AssetDatabase.ImportAsset(trackedPath, ImportAssetOptions.ForceSynchronousImport);
                    var trackedGuid = AssetDatabase.AssetPathToGUID(trackedPath);
                    yield return Until(() => peer.ContentsOf(trackedGuid) is { } received &&
                        received.Length == first.Length && !TeamForgeNewAssets.IsOnlyHere(trackedGuid),
                        "initial tracked image");
                    Assert.That(peer.ContentsOf(trackedGuid), Is.EqualTo(first));

                    // A common external asset-pack import, alongside a save to an existing asset.
                    const int count = TeamForgeNewAssets.MaximumAtOnce + 1;
                    string PathOf(int index) => folder + "/Imported " + index + ".tga";
                    for (var index = 0; index < count; index++) File.WriteAllBytes(PathOf(index), Image(4, 100 + index));
                    File.WriteAllBytes(trackedPath, revised);
                    AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
                    yield return Until(() => peer.ContentsOf(trackedGuid) is { } received &&
                        received.Length == revised.Length && !TeamForgeNewAssets.IsOnlyHere(trackedGuid),
                        "the existing image change during a bulk import");
                    Assert.That(peer.ContentsOf(trackedGuid), Is.EqualTo(revised));
                    Assert.That(peer.Media.Count, Is.EqualTo(1), "new files remain local");

                    // A smaller later import is not consent to share. The explicit selection
                    // sends the latest file contents, not its earlier import version.
                    const int chosenIndex = 3;
                    var chosenPath = PathOf(chosenIndex);
                    var chosenGuid = AssetDatabase.AssetPathToGUID(chosenPath);
                    var selectedBytes = Image(12, 54);
                    File.WriteAllBytes(chosenPath, selectedBytes);
                    AssetDatabase.ImportAsset(chosenPath, ImportAssetOptions.ForceSynchronousImport);
                    Assert.That(TeamForgeNewAssets.QueueSelectedImports(new[] { chosenGuid, chosenGuid }), Is.EqualTo(1));
                    Assert.That(TeamForgeNewAssets.QueueSelectedImports(new[] { chosenGuid }), Is.Zero);
                    yield return Until(() => peer.ContentsOf(chosenGuid) != null &&
                        !TeamForgeNewAssets.IsOnlyHere(chosenGuid), "selected updated image");
                    Assert.That(peer.ContentsOf(chosenGuid), Is.EqualTo(selectedBytes));
                    Assert.That(peer.Media.Count, Is.EqualTo(2));
                    Assert.That(TeamForgeNewAssets.QueueSelectedImports(new[] { chosenGuid }), Is.Zero);
                    Assert.That(peer.Refusals, Is.Empty);
                    Assert.That(AssetDatabase.FindAssets("t:Texture2D", new[] { folder }).Length, Is.EqualTo(count + 1));

                    using (var late = new ProtocolTeammate("ci-bulk-media-late", readAssetSnapshots: true))
                    {
                        yield return live.Join(late);
                        yield return Until(() => late.ContentsOf(trackedGuid) != null &&
                            late.ContentsOf(chosenGuid) != null, "the late collaborator's images");
                        Assert.That(late.ContentsOf(trackedGuid), Is.EqualTo(revised));
                        Assert.That(late.ContentsOf(chosenGuid), Is.EqualTo(selectedBytes));
                        Assert.That(late.Media.Count, Is.EqualTo(2));
                        Assert.That(late.Refusals, Is.Empty);
                    }
                }
            }
            finally
            {
                if (!string.IsNullOrEmpty(folder)) AssetDatabase.DeleteAsset(folder);
            }
        }
    }
}
