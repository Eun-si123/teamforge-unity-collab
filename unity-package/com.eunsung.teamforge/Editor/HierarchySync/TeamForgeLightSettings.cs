using System;
using UnityEngine;

namespace EunSung.TeamForge
{
    // The Inspector values of a Light a teammate creates from Unity's Light
    // menu (#1143). They travel with the new object so every Editor builds the
    // same light. Mirrors server/src/light-settings.mjs.
    internal sealed class TeamForgeLightSettings : ITeamForgeComponentValues
    {
        internal const string Directional = "directional";
        internal const string Point = "point";
        internal const string Spot = "spot";
        private const float MaximumIntensity = 1_000_000f;
        private const float MaximumRange = 1_000_000f;
        // Render pipeline data a pipeline adds to every Light by itself.
        private const string UniversalLightData = "UnityEngine.Rendering.Universal.UniversalAdditionalLightData";

        internal string Type = string.Empty;
        internal Color LightColor = Color.white;
        internal float Intensity;
        internal float Range;
        internal float SpotAngle;
        internal string Shadows = string.Empty;
        internal string Mode = string.Empty;

        internal TeamForgeLightSettings Clone() => (TeamForgeLightSettings)MemberwiseClone();

        Component ITeamForgeComponentValues.FindOn(GameObject target) => target.TryGetComponent<Light>(out var found) ? found : null;
        bool ITeamForgeComponentValues.SameAs(ITeamForgeComponentValues other) => SameAs(other as TeamForgeLightSettings);
        string ITeamForgeComponentValues.FirstMissing() => null;
        void ITeamForgeComponentValues.ApplyTo(GameObject target) => Apply(target.GetComponent<Light>());
        void ITeamForgeComponentValues.WriteTo(HierarchyOperationMessage message)
        {
            message.hasLight = true;
            message.light = ToDto();
        }

        // The same Inspector values, allowing for float text round trips.
        internal bool SameAs(TeamForgeLightSettings other) =>
            other != null && Type == other.Type && Shadows == other.Shadows && Mode == other.Mode &&
            Near(LightColor.r, other.LightColor.r) && Near(LightColor.g, other.LightColor.g) &&
            Near(LightColor.b, other.LightColor.b) && Near(Intensity, other.Intensity) &&
            Near(Range, other.Range) && Near(SpotAngle, other.SpotAngle);

        private static bool Near(float a, float b) => Math.Abs(a - b) <= 1e-5f * Math.Max(1f, Math.Max(Math.Abs(a), Math.Abs(b)));

        // True for the Components a new shared Light may carry beside its
        // Transform: the Light itself and the URP data URP adds to any Light.
        internal static bool IsLightPart(Component component) =>
            component is Light light ? TryCapture(light, out _) :
            component != null && component.GetType().FullName == UniversalLightData;

        internal static bool TryCapture(GameObject target, out TeamForgeLightSettings settings)
        {
            settings = null;
            return target != null && target.TryGetComponent<Light>(out var light) && TryCapture(light, out settings);
        }

        internal static bool TryCapture(Light light, out TeamForgeLightSettings settings)
        {
            settings = null;
            if (light == null || light.GetType() != typeof(Light)) return false;
            var type = light.type switch
            {
                LightType.Directional => Directional,
                LightType.Point => Point,
                LightType.Spot => Spot,
                _ => null,
            };
            var shadows = light.shadows switch
            {
                LightShadows.None => "none",
                LightShadows.Hard => "hard",
                LightShadows.Soft => "soft",
                _ => null,
            };
            var mode = ModeOf(light);
            var color = light.color;
            if (type == null || shadows == null || mode == null ||
                !InUnitRange(color.r) || !InUnitRange(color.g) || !InUnitRange(color.b) ||
                !Within(light.intensity, 0f, MaximumIntensity) || !Within(light.range, 0f, MaximumRange) ||
                !Within(light.spotAngle, 1f, 179f)) return false;
            settings = new TeamForgeLightSettings
            {
                Type = type, LightColor = new Color(color.r, color.g, color.b, 1f), Intensity = light.intensity,
                Range = light.range, SpotAngle = light.spotAngle, Shadows = shadows, Mode = mode,
            };
            return true;
        }

        private static string ModeOf(Light light)
        {
            return light.lightmapBakeType switch
            {
                LightmapBakeType.Realtime => "realtime",
                LightmapBakeType.Mixed => "mixed",
                LightmapBakeType.Baked => "baked",
                _ => null,
            };
        }

        internal void Apply(Light light)
        {
            light.type = Type == Directional ? LightType.Directional : Type == Point ? LightType.Point : LightType.Spot;
            light.color = LightColor;
            light.intensity = Intensity;
            light.range = Range;
            light.spotAngle = SpotAngle;
            light.shadows = Shadows == "soft" ? LightShadows.Soft : Shadows == "hard" ? LightShadows.Hard : LightShadows.None;
            light.lightmapBakeType = Mode == "baked" ? LightmapBakeType.Baked
                : Mode == "mixed" ? LightmapBakeType.Mixed : LightmapBakeType.Realtime;
        }

        internal TeamForgeLightDto ToDto() => new TeamForgeLightDto
        {
            type = Type, color = new TeamForgeColorDto { r = LightColor.r, g = LightColor.g, b = LightColor.b },
            intensity = Intensity, range = Range, spotAngle = SpotAngle, shadows = Shadows, mode = Mode,
        };

        internal static bool TryFromDto(TeamForgeLightDto dto, out TeamForgeLightSettings settings)
        {
            settings = null;
            if (dto == null || dto.color == null || (dto.type != Directional && dto.type != Point && dto.type != Spot) ||
                (dto.shadows != "none" && dto.shadows != "hard" && dto.shadows != "soft") ||
                (dto.mode != "realtime" && dto.mode != "mixed" && dto.mode != "baked") ||
                !InUnitRange(dto.color.r) || !InUnitRange(dto.color.g) || !InUnitRange(dto.color.b) ||
                !Within(dto.intensity, 0f, MaximumIntensity) || !Within(dto.range, 0f, MaximumRange) ||
                !Within(dto.spotAngle, 1f, 179f)) return false;
            settings = new TeamForgeLightSettings
            {
                Type = dto.type, LightColor = new Color(dto.color.r, dto.color.g, dto.color.b, 1f), Intensity = dto.intensity,
                Range = dto.range, SpotAngle = dto.spotAngle, Shadows = dto.shadows, Mode = dto.mode,
            };
            return true;
        }

        private static bool InUnitRange(float value) => Within(value, 0f, 1f);

        private static bool Within(float value, float minimum, float maximum) =>
            !float.IsNaN(value) && !float.IsInfinity(value) && value >= minimum && value <= maximum;
    }
}
