using System;
using UnityEditor;
using UnityEngine;

namespace EunSung.TeamForge
{
    // While someone scrubs or records in the Animation window, or previews a
    // Timeline, Unity shows the animated values in the Scene and puts the real
    // ones back afterwards (#1143). What it shows until then is not an edit,
    // and what a teammate changes meanwhile would be undone with it.
    internal static class TeamForgeAnimationPreview
    {
        private static readonly string[] PoseValues =
        {
            "m_LocalPosition.x", "m_LocalPosition.y", "m_LocalPosition.z",
            "m_LocalRotation.x", "m_LocalRotation.y", "m_LocalRotation.z", "m_LocalRotation.w",
            "m_LocalEulerAnglesHint.x", "m_LocalEulerAnglesHint.y", "m_LocalEulerAnglesHint.z",
            "m_LocalScale.x", "m_LocalScale.y", "m_LocalScale.z",
        };
        private static readonly string[] LayoutValues =
        {
            "m_AnchoredPosition.x", "m_AnchoredPosition.y", "m_SizeDelta.x", "m_SizeDelta.y", "m_Pivot.x", "m_Pivot.y",
            "m_AnchorMin.x", "m_AnchorMin.y", "m_AnchorMax.x", "m_AnchorMax.y",
        };
        private static bool _followed;

        // Each look at it makes sure that its end is noticed.
        internal static bool IsOn => AnimationMode.InAnimationMode() && (_followed = true);

        internal static bool DrivesPose(GameObject target)
        {
            if (target == null || !IsOn) return false;
            var transform = target.transform;
            return Array.Exists(PoseValues, path => AnimationMode.IsPropertyAnimated(transform, path)) ||
                (transform is RectTransform && Array.Exists(LayoutValues, path => AnimationMode.IsPropertyAnimated(transform, path)));
        }

        internal static bool DrivesActive(GameObject target) =>
            target != null && IsOn && AnimationMode.IsPropertyAnimated(target, "m_IsActive");

        // Before a service looks for edits: the values that Unity put back are
        // older than what teammates changed meanwhile.
        internal static void Follow()
        {
            if (IsOn || !_followed || EditorApplication.isPlayingOrWillChangePlaymode) return;
            _followed = false;
            TeamForgeHierarchySyncService.EndAnimationPreview();
        }
    }
}
