#if TEAMFORGE_ANIMATION
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEditorInternal;
using UnityEngine;
#endif

namespace EunSung.TeamForge
{
    // An Animation Clip that two people changed before either had the other's (#1143).
    // Its file has most curves twice and a list of all that they move, which have to
    // fit each other. So Unity puts it together: the teammate's clip gets the curves,
    // events and settings that were changed here.
    internal static class TeamForgeClipMerge
    {
        // Null when both changed the same curve or setting, or when it is no file of one clip.
        internal static TeamForgeYamlMerge.Result Merge(string before, string mine, string theirs)
        {
#if TEAMFORGE_ANIMATION
            if (!(Header.Match(theirs) is { Success: true } header)) return null;
            var loaded = new List<UnityEngine.Object>();
            var folder = FileUtil.GetUniqueTempPathInProject();
            AnimationClip Load(string name, string text)
            {
                var path = $"{folder}/{name}.anim";
                File.WriteAllText(path, text);
                var parts = InternalEditorUtility.LoadSerializedFileAndForget(path);
                loaded.AddRange(parts);
                return parts.Length == 1 ? parts[0] as AnimationClip : null;
            }
            try
            {
                Directory.CreateDirectory(folder);
                if (!(Load("before", before) is { } was) || !(Load("mine", mine) is { } own) || !(Load("theirs", theirs) is { } clip) ||
                    !TryAdd(was, own, clip)) return null;
                var path = folder + "/both.anim";
                InternalEditorUtility.SaveToSerializedFileAndForget(new UnityEngine.Object[] { clip }, path, true);
                // Unity numbers the objects of such a file anew.
                var text = Header.Replace(File.ReadAllText(path), header.Value, 1);
                return Load("check", text) is { } check && IsSame(clip, check) ? new TeamForgeYamlMerge.Result { Text = text } : null;
            }
            catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException)
            {
                return null;
            }
            finally
            {
                foreach (var part in loaded) if (part != null) UnityEngine.Object.DestroyImmediate(part, true);
                FileUtil.DeleteFileOrDirectory(folder);
            }
#else
            return null;
#endif
        }

#if TEAMFORGE_ANIMATION
        private static readonly Regex Header = new Regex(@"^--- !u!74 &[^\n]*$", RegexOptions.CultureInvariant | RegexOptions.Multiline);
        private static readonly string[] Switches = { "m_Compressed", "m_UseHighQualityCurve" };

        // Puts what differs in `mine` into `theirs`. False when both changed the same.
        internal static bool TryAdd(AnimationClip before, AnimationClip mine, AnimationClip theirs)
        {
            if (!TryFindMine(Curves(before), Curves(mine), Curves(theirs), IsSame, out var curves) ||
                !TryFindMine(References(before), References(mine), References(theirs), IsSame, out var references) ||
                !TryAddValues(before, mine, theirs)) return false;
            // All parts of a position together, or Unity makes up the others.
            if (curves.Count != 0) AnimationUtility.SetEditorCurves(theirs, new List<EditorCurveBinding>(curves.Keys).ToArray(), new List<AnimationCurve>(curves.Values).ToArray());
            foreach (var pair in references) AnimationUtility.SetObjectReferenceCurve(theirs, pair.Key, pair.Value);
            AddEvents(before, mine, theirs);
            return true;
        }

        private static bool IsSame(AnimationClip left, AnimationClip right) =>
            IsSame(Curves(left), Curves(right), IsSame) && IsSame(References(left), References(right), IsSame) &&
            Array.ConvertAll(AnimationUtility.GetAnimationEvents(left), TextOf) is var events &&
            string.Join("\n\n", events) == string.Join("\n\n", Array.ConvertAll(AnimationUtility.GetAnimationEvents(right), TextOf));

        private static bool IsSame<T>(Dictionary<EditorCurveBinding, T> left, Dictionary<EditorCurveBinding, T> right, Func<T, T, bool> isSame)
        {
            if (left.Count != right.Count) return false;
            foreach (var pair in left)
                if (!right.TryGetValue(pair.Key, out var other) || !isSame(pair.Value, other)) return false;
            return true;
        }

        private static Dictionary<EditorCurveBinding, AnimationCurve> Curves(AnimationClip clip)
        {
            var curves = new Dictionary<EditorCurveBinding, AnimationCurve>();
            foreach (var binding in AnimationUtility.GetCurveBindings(clip)) curves[binding] = AnimationUtility.GetEditorCurve(clip, binding);
            return curves;
        }

        private static Dictionary<EditorCurveBinding, ObjectReferenceKeyframe[]> References(AnimationClip clip)
        {
            var curves = new Dictionary<EditorCurveBinding, ObjectReferenceKeyframe[]>();
            foreach (var binding in AnimationUtility.GetObjectReferenceCurveBindings(clip)) curves[binding] = AnimationUtility.GetObjectReferenceCurve(clip, binding);
            return curves;
        }

        // With null for one that was removed.
        private static bool TryFindMine<T>(Dictionary<EditorCurveBinding, T> before, Dictionary<EditorCurveBinding, T> mine, Dictionary<EditorCurveBinding, T> theirs,
            Func<T, T, bool> isSame, out Dictionary<EditorCurveBinding, T> changed) where T : class
        {
            changed = new Dictionary<EditorCurveBinding, T>();
            var all = new HashSet<EditorCurveBinding>(before.Keys);
            all.UnionWith(mine.Keys);
            foreach (var binding in all)
            {
                before.TryGetValue(binding, out var was);
                mine.TryGetValue(binding, out var own);
                theirs.TryGetValue(binding, out var other);
                if (isSame(own, was) || isSame(own, other)) continue;
                // Without its script, Unity cannot say what it moves.
                if (!isSame(other, was) || binding.type == null) return false;
                changed[binding] = own;
            }
            return true;
        }

        private static bool IsSame(AnimationCurve left, AnimationCurve right)
        {
            if (left == null || right == null) return left == right;
            if (left.length != right.length || left.preWrapMode != right.preWrapMode || left.postWrapMode != right.postWrapMode) return false;
            var (keys, others) = (left.keys, right.keys);
            for (var index = 0; index < keys.Length; index++)
                if (!keys[index].Equals(others[index])) return false;
            return true;
        }

        private static bool IsSame(ObjectReferenceKeyframe[] left, ObjectReferenceKeyframe[] right)
        {
            if (left == null || right == null) return left == right;
            if (left.Length != right.Length) return false;
            for (var index = 0; index < left.Length; index++)
                if (left[index].time != right[index].time || left[index].value != right[index].value) return false;
            return true;
        }

        private static bool TryAddValues(AnimationClip before, AnimationClip mine, AnimationClip theirs)
        {
            if (!TryAdd(before, mine, theirs, clip => clip.frameRate, (clip, value) => clip.frameRate = value) ||
                !TryAdd(before, mine, theirs, clip => clip.legacy, (clip, value) => clip.legacy = value) ||
                !TryAdd(before, mine, theirs, clip => clip.wrapMode, (clip, value) => clip.wrapMode = value) ||
                !TryAdd(before, mine, theirs, clip => clip.localBounds, (clip, value) => clip.localBounds = value)) return false;
            foreach (var path in Switches)
                if (!TryAdd(before, mine, theirs, clip => new SerializedObject(clip).FindProperty(path)?.boolValue, (clip, value) =>
                {
                    var serialized = new SerializedObject(clip);
                    serialized.FindProperty(path).boolValue = value == true;
                    serialized.ApplyModifiedPropertiesWithoutUndo();
                })) return false;
            var (was, own, other) = (AnimationUtility.GetAnimationClipSettings(before), AnimationUtility.GetAnimationClipSettings(mine), AnimationUtility.GetAnimationClipSettings(theirs));
            // Both can have made it longer.
            if (own.stopTime != was.stopTime && other.stopTime != was.stopTime) own.stopTime = other.stopTime = Math.Max(own.stopTime, other.stopTime);
            foreach (var member in typeof(AnimationClipSettings).GetMembers(BindingFlags.Instance | BindingFlags.Public))
            {
                object Get(AnimationClipSettings settings) => member is FieldInfo field ? field.GetValue(settings) : ((PropertyInfo)member).GetValue(settings);
                if (!(member is FieldInfo || member is PropertyInfo { CanRead: true, CanWrite: true }) || Equals(Get(own), Get(was)) || Equals(Get(own), Get(other))) continue;
                if (!Equals(Get(other), Get(was))) return false;
                if (member is FieldInfo changed) changed.SetValue(other, Get(own));
                else ((PropertyInfo)member).SetValue(other, Get(own));
            }
            AnimationUtility.SetAnimationClipSettings(theirs, other);
            return true;
        }

        private static bool TryAdd<T>(AnimationClip before, AnimationClip mine, AnimationClip theirs, Func<AnimationClip, T> get, Action<AnimationClip, T> set)
        {
            var (was, own, other) = (get(before), get(mine), get(theirs));
            if (Equals(own, was) || Equals(own, other)) return true;
            if (!Equals(other, was)) return false;
            set(theirs, own);
            return true;
        }

        private static string TextOf(AnimationEvent one) => string.Join("\n", one.time.ToString("R", CultureInfo.InvariantCulture), one.functionName, one.stringParameter,
            one.floatParameter.ToString("R", CultureInfo.InvariantCulture), one.intParameter, one.messageOptions,
            one.objectReferenceParameter == null ? string.Empty : one.objectReferenceParameter.GetEntityId().ToString());

        // An event that both moved is there twice: which place is right, only they know.
        private static void AddEvents(AnimationClip before, AnimationClip mine, AnimationClip theirs)
        {
            var (was, own) = (new List<string>(Array.ConvertAll(AnimationUtility.GetAnimationEvents(before), TextOf)), AnimationUtility.GetAnimationEvents(mine));
            var events = new List<AnimationEvent>(AnimationUtility.GetAnimationEvents(theirs));
            var (isMine, isTheirs) = (new HashSet<string>(Array.ConvertAll(own, TextOf)), new HashSet<string>(events.ConvertAll(TextOf)));
            var changes = events.RemoveAll(one => was.Contains(TextOf(one)) && !isMine.Contains(TextOf(one)));
            foreach (var one in own)
            {
                if (was.Contains(TextOf(one)) || isTheirs.Contains(TextOf(one))) continue;
                var after = events.FindIndex(other => other.time > one.time);
                events.Insert(after < 0 ? events.Count : after, one);
                changes++;
            }
            if (changes != 0) AnimationUtility.SetAnimationEvents(theirs, events.ToArray());
        }
#endif
    }
}
