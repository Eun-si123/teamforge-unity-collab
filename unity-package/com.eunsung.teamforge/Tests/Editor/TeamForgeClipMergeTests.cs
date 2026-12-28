#if TEAMFORGE_ANIMATION
using System;
using System.IO;
using System.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;

namespace EunSung.TeamForge.Tests
{
    public sealed class TeamForgeClipMergeTests
    {
        private const string Folder = "Assets/__TeamForgeClipMerge";

        [SetUp]
        public void SetUp() => AssetDatabase.CreateFolder("Assets", Path.GetFileName(Folder));

        [TearDown]
        public void TearDown() => AssetDatabase.DeleteAsset(Folder);

        // The file of a clip in which a door opens, after `work` on it.
        private static string FileOf(Action<AnimationClip> work = null)
        {
            var clip = new AnimationClip { frameRate = 60f };
            foreach (var axis in new[] { "x", "y", "z" }) Move(clip, "Door", "m_LocalPosition." + axis, axis == "x" ? 2f : 0f);
            Move(clip, "Handle", "localEulerAnglesRaw.z", 45f);
            AnimationUtility.SetAnimationEvents(clip, new[] { new AnimationEvent { time = 0.5f, functionName = "Creak" } });
            work?.Invoke(clip);
            var path = $"{Folder}/{Guid.NewGuid():N}.anim";
            AssetDatabase.CreateAsset(clip, path);
            AssetDatabase.SaveAssets();
            return File.ReadAllText(path);
        }

        private static void Move(AnimationClip clip, string path, string property, float to) =>
            AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve(path, typeof(Transform), property), AnimationCurve.Linear(0f, 0f, 1f, to));

        private static float EndOf(AnimationClip clip, string path, string property) =>
            AnimationUtility.GetEditorCurve(clip, EditorCurveBinding.FloatCurve(path, typeof(Transform), property))?.keys.Last().value ?? float.NaN;

        private static AnimationClip Import(string text)
        {
            var path = $"{Folder}/Both.anim";
            File.WriteAllText(path, text);
            AssetDatabase.ImportAsset(path);
            return AssetDatabase.LoadAssetAtPath<AnimationClip>(path);
        }

        [Test]
        [Category("Trial")] public void WhatTwoPeopleAnimatedIsAllThere()
        {
            var before = FileOf();
            var mine = FileOf(clip =>
            {
                foreach (var axis in new[] { "x", "y", "z" }) Move(clip, "Lamp", "m_LocalScale." + axis, 3f);
                AnimationUtility.SetAnimationEvents(clip, new[] { new AnimationEvent { time = 0.2f, functionName = "Click" }, new AnimationEvent { time = 0.5f, functionName = "Creak" } });
                var settings = AnimationUtility.GetAnimationClipSettings(clip);
                settings.loopTime = true;
                AnimationUtility.SetAnimationClipSettings(clip, settings);
            });
            var theirs = FileOf(clip =>
            {
                Move(clip, "Door", "m_LocalPosition.x", 5f);
                AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve("Handle", typeof(Transform), "localEulerAnglesRaw.z"), null);
                AnimationUtility.SetAnimationEvents(clip, new[] { new AnimationEvent { time = 0.5f, functionName = "Creak" }, new AnimationEvent { time = 0.9f, functionName = "Bang" } });
                clip.frameRate = 30f;
            });

            var merged = TeamForgeClipMerge.Merge(before, mine, theirs);
            Assert.That(merged, Is.Not.Null);
            Assert.That(merged.HasOverlap, Is.False);
            var both = Import(merged.Text);
            Assert.That(both, Is.Not.Null, "Other assets refer to it as they did before.");
            Assert.That(EndOf(both, "Lamp", "m_LocalScale.y"), Is.EqualTo(3f));
            Assert.That(EndOf(both, "Door", "m_LocalPosition.x"), Is.EqualTo(5f));
            Assert.That(EndOf(both, "Handle", "localEulerAnglesRaw.z"), Is.NaN);
            Assert.That(AnimationUtility.GetAnimationEvents(both).Select(one => one.functionName), Is.EqualTo(new[] { "Click", "Creak", "Bang" }));
            Assert.That(both.frameRate, Is.EqualTo(30f));
            Assert.That(AnimationUtility.GetAnimationClipSettings(both).loopTime, Is.True);
            Assert.That(merged.Text, Does.Contain("--- !u!74 &7400000\n"));
        }

        [Test]
        [Category("Trial")] public void ACurveThatBothChangedIsNotPutTogether()
        {
            var before = FileOf();
            Assert.That(TeamForgeClipMerge.Merge(before, FileOf(clip => Move(clip, "Door", "m_LocalPosition.x", 3f)), FileOf(clip => Move(clip, "Door", "m_LocalPosition.x", 4f))), Is.Null);
            Assert.That(TeamForgeClipMerge.Merge(before, before, string.Empty), Is.Null);
        }
    }
}
#endif
