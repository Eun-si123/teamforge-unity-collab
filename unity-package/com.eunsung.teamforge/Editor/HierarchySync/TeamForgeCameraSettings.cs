using System;
using UnityEngine;

namespace EunSung.TeamForge
{
    // The Inspector values of a Camera made from Unity's Camera menu, or of
    // one saved in the Scene (#1143). Mirrors server/src/camera-settings.mjs.
    internal sealed class TeamForgeCameraSettings : ITeamForgeComponentValues
    {
        private const float MaximumDistance = 10_000_000f;
        private const float MaximumDepth = 1_000_000f;
        // Render pipeline data a pipeline adds to every Camera by itself.
        private const string UniversalCameraData = "UnityEngine.Rendering.Universal.UniversalAdditionalCameraData";

        internal bool Orthographic;
        internal float FieldOfView;
        internal float OrthographicSize;
        internal float NearClipPlane;
        internal float FarClipPlane;
        internal string ClearFlags = string.Empty;
        internal Color Background = Color.black;
        internal float Depth;
        // Whether a new Camera came with Unity's Audio Listener. It decides
        // only how a teammate builds the Camera, never a later change.
        internal bool AudioListener;

        internal TeamForgeCameraSettings Clone() => (TeamForgeCameraSettings)MemberwiseClone();

        Component ITeamForgeComponentValues.FindOn(GameObject target) => target.TryGetComponent<Camera>(out var found) ? found : null;
        bool ITeamForgeComponentValues.SameAs(ITeamForgeComponentValues other) => SameAs(other as TeamForgeCameraSettings);
        string ITeamForgeComponentValues.FirstMissing() => null;
        void ITeamForgeComponentValues.ApplyTo(GameObject target) => Apply(target.GetComponent<Camera>());
        void ITeamForgeComponentValues.WriteTo(HierarchyOperationMessage message)
        {
            message.hasCamera = true;
            message.camera = ToDto();
        }

        // The same Inspector values, allowing for float text round trips.
        internal bool SameAs(TeamForgeCameraSettings other) =>
            other != null && Orthographic == other.Orthographic && ClearFlags == other.ClearFlags &&
            Near(FieldOfView, other.FieldOfView) && Near(OrthographicSize, other.OrthographicSize) &&
            Near(NearClipPlane, other.NearClipPlane) && Near(FarClipPlane, other.FarClipPlane) &&
            Near(Background.r, other.Background.r) && Near(Background.g, other.Background.g) &&
            Near(Background.b, other.Background.b) && Near(Background.a, other.Background.a) && Near(Depth, other.Depth);

        private static bool Near(float a, float b) => Math.Abs(a - b) <= 1e-5f * Math.Max(1f, Math.Max(Math.Abs(a), Math.Abs(b)));

        // True for the Components a new shared Camera may carry beside its
        // Transform: the Camera, Unity's Audio Listener and the URP data.
        internal static bool IsCameraPart(Component component) =>
            component is Camera camera ? TryCapture(camera, out _) :
            component is AudioListener || (component != null && component.GetType().FullName == UniversalCameraData);

        internal static bool TryCapture(GameObject target, out TeamForgeCameraSettings settings)
        {
            settings = null;
            return target != null && target.TryGetComponent<Camera>(out var camera) && TryCapture(camera, out settings);
        }

        internal static bool TryCapture(Camera camera, out TeamForgeCameraSettings settings)
        {
            settings = null;
            if (camera == null || camera.GetType() != typeof(Camera)) return false;
            var clearFlags = camera.clearFlags switch
            {
                CameraClearFlags.Skybox => "skybox",
                CameraClearFlags.SolidColor => "solidColor",
                CameraClearFlags.Depth => "depth",
                CameraClearFlags.Nothing => "nothing",
                _ => null,
            };
            var color = camera.backgroundColor;
            if (clearFlags == null || !Valid(camera.fieldOfView, camera.orthographicSize, camera.nearClipPlane,
                    camera.farClipPlane, color, camera.depth)) return false;
            settings = new TeamForgeCameraSettings
            {
                Orthographic = camera.orthographic, FieldOfView = camera.fieldOfView,
                OrthographicSize = camera.orthographicSize, NearClipPlane = camera.nearClipPlane,
                FarClipPlane = camera.farClipPlane, ClearFlags = clearFlags, Background = color, Depth = camera.depth,
                AudioListener = camera.TryGetComponent<AudioListener>(out _),
            };
            return true;
        }

        private static bool Valid(float fieldOfView, float orthographicSize, float near, float far, Color color, float depth) =>
            Within(fieldOfView, 1e-5f, 179f) && Within(orthographicSize, 0f, MaximumDistance) &&
            Within(near, 1e-7f, MaximumDistance) && Within(far, near, MaximumDistance) && far > near &&
            Within(color.r, 0f, 1f) && Within(color.g, 0f, 1f) && Within(color.b, 0f, 1f) && Within(color.a, 0f, 1f) &&
            Within(depth, -MaximumDepth, MaximumDepth);

        internal void Apply(Camera camera)
        {
            camera.orthographic = Orthographic;
            camera.fieldOfView = FieldOfView;
            camera.orthographicSize = OrthographicSize;
            camera.nearClipPlane = NearClipPlane;
            camera.farClipPlane = FarClipPlane;
            camera.clearFlags = ClearFlags == "solidColor" ? CameraClearFlags.SolidColor
                : ClearFlags == "depth" ? CameraClearFlags.Depth
                : ClearFlags == "nothing" ? CameraClearFlags.Nothing : CameraClearFlags.Skybox;
            camera.backgroundColor = Background;
            camera.depth = Depth;
        }

        internal TeamForgeCameraDto ToDto() => new TeamForgeCameraDto
        {
            projection = Orthographic ? "orthographic" : "perspective", fieldOfView = FieldOfView,
            orthographicSize = OrthographicSize, nearClipPlane = NearClipPlane, farClipPlane = FarClipPlane,
            clearFlags = ClearFlags,
            backgroundColor = new TeamForgeColorAlphaDto { r = Background.r, g = Background.g, b = Background.b, a = Background.a },
            depth = Depth, audioListener = AudioListener,
        };

        internal static bool TryFromDto(TeamForgeCameraDto dto, out TeamForgeCameraSettings settings)
        {
            settings = null;
            if (dto == null || dto.backgroundColor == null ||
                (dto.projection != "perspective" && dto.projection != "orthographic") ||
                (dto.clearFlags != "skybox" && dto.clearFlags != "solidColor" && dto.clearFlags != "depth" &&
                 dto.clearFlags != "nothing")) return false;
            var color = new Color(dto.backgroundColor.r, dto.backgroundColor.g, dto.backgroundColor.b, dto.backgroundColor.a);
            if (!Valid(dto.fieldOfView, dto.orthographicSize, dto.nearClipPlane, dto.farClipPlane, color, dto.depth)) return false;
            settings = new TeamForgeCameraSettings
            {
                Orthographic = dto.projection == "orthographic", FieldOfView = dto.fieldOfView,
                OrthographicSize = dto.orthographicSize, NearClipPlane = dto.nearClipPlane, FarClipPlane = dto.farClipPlane,
                ClearFlags = dto.clearFlags, Background = color, Depth = dto.depth, AudioListener = dto.audioListener,
            };
            return true;
        }

        private static bool Within(float value, float minimum, float maximum) =>
            !float.IsNaN(value) && !float.IsInfinity(value) && value >= minimum && value <= maximum;
    }
}
