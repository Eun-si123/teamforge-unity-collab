using System;
using UnityEngine;
using Object = UnityEngine.Object;

namespace EunSung.TeamForge
{
    // A Rigidbody someone added to a shared object, or that it has none
    // (#1143). Mirrors server/src/attached-components.mjs.
    internal sealed class TeamForgeRigidbodyValues : ITeamForgeComponentValues
    {
        internal static readonly TeamForgeRigidbodyValues Absent = new TeamForgeRigidbodyValues(new TeamForgeRigidbodyDto());
        private readonly TeamForgeRigidbodyDto _values;

        private TeamForgeRigidbodyValues(TeamForgeRigidbodyDto values) { _values = values; }

        internal bool Present => _values.present;

        internal TeamForgeRigidbodyDto ToDto() => _values;

        internal static TeamForgeRigidbodyValues Read(GameObject target)
        {
            if (!target.TryGetComponent<Rigidbody>(out var body)) return Absent;
            var interpolation = body.interpolation switch
            {
                RigidbodyInterpolation.None => "none",
                RigidbodyInterpolation.Interpolate => "interpolate",
                RigidbodyInterpolation.Extrapolate => "extrapolate",
                _ => null,
            };
            var collisionDetection = body.collisionDetectionMode switch
            {
                CollisionDetectionMode.Discrete => "discrete",
                CollisionDetectionMode.Continuous => "continuous",
                CollisionDetectionMode.ContinuousDynamic => "continuousDynamic",
                CollisionDetectionMode.ContinuousSpeculative => "continuousSpeculative",
                _ => null,
            };
            return TryFromDto(new TeamForgeRigidbodyDto
            {
                present = true, mass = body.mass, linearDamping = body.linearDamping, angularDamping = body.angularDamping,
                useGravity = body.useGravity, isKinematic = body.isKinematic, interpolation = interpolation,
                collisionDetection = collisionDetection, constraints = (int)body.constraints,
            }, out var values) ? values : null;
        }

        internal static bool TryFromDto(TeamForgeRigidbodyDto dto, out TeamForgeRigidbodyValues values)
        {
            values = null;
            if (dto == null) return false;
            if (!dto.present) { values = Absent; return true; }
            if (!TeamForgeValueRules.Within(dto.mass, 1e-7f, 1e9f) || !TeamForgeValueRules.Within(dto.linearDamping, 0f, 1e9f) ||
                !TeamForgeValueRules.Within(dto.angularDamping, 0f, 1e9f) || dto.constraints < 0 || dto.constraints > 126 ||
                Interpolation(dto.interpolation) == null || CollisionDetection(dto.collisionDetection) == null) return false;
            values = new TeamForgeRigidbodyValues(dto);
            return true;
        }

        private static RigidbodyInterpolation? Interpolation(string value) => value switch
        {
            "none" => RigidbodyInterpolation.None,
            "interpolate" => RigidbodyInterpolation.Interpolate,
            "extrapolate" => RigidbodyInterpolation.Extrapolate,
            _ => null,
        };

        private static CollisionDetectionMode? CollisionDetection(string value) => value switch
        {
            "discrete" => CollisionDetectionMode.Discrete,
            "continuous" => CollisionDetectionMode.Continuous,
            "continuousDynamic" => CollisionDetectionMode.ContinuousDynamic,
            "continuousSpeculative" => CollisionDetectionMode.ContinuousSpeculative,
            _ => null,
        };

        public Component FindOn(GameObject target) => target.TryGetComponent<Rigidbody>(out var body) ? body : null;

        public string FirstMissing() => null;

        public bool SameAs(ITeamForgeComponentValues other)
        {
            if (!(other is TeamForgeRigidbodyValues values) || values.Present != Present) return false;
            var theirs = values._values;
            return !Present || (_values.useGravity == theirs.useGravity && _values.isKinematic == theirs.isKinematic &&
                _values.interpolation == theirs.interpolation && _values.collisionDetection == theirs.collisionDetection &&
                _values.constraints == theirs.constraints && TeamForgeValueRules.Near(_values.mass, theirs.mass) &&
                TeamForgeValueRules.Near(_values.linearDamping, theirs.linearDamping) &&
                TeamForgeValueRules.Near(_values.angularDamping, theirs.angularDamping));
        }

        public void ApplyTo(GameObject target)
        {
            var exists = target.TryGetComponent<Rigidbody>(out var body);
            if (!Present)
            {
                if (exists) Object.DestroyImmediate(body);
                return;
            }
            if (!exists) body = target.AddComponent<Rigidbody>();
            body.mass = _values.mass;
            body.linearDamping = _values.linearDamping;
            body.angularDamping = _values.angularDamping;
            body.useGravity = _values.useGravity;
            body.isKinematic = _values.isKinematic;
            body.interpolation = Interpolation(_values.interpolation).Value;
            body.collisionDetectionMode = CollisionDetection(_values.collisionDetection).Value;
            body.constraints = (RigidbodyConstraints)_values.constraints;
        }

        public void WriteTo(HierarchyOperationMessage message)
        {
            message.hasRigidbody = true;
            message.rigidbody = ToDto();
        }
    }

    internal static class TeamForgeValueRules
    {
        internal static bool Within(float value, float minimum, float maximum) =>
            !float.IsNaN(value) && !float.IsInfinity(value) && value >= minimum && value <= maximum;

        // Allows for float text round trips.
        internal static bool Near(float a, float b) => Math.Abs(a - b) <= 1e-5f * Math.Max(1f, Math.Max(Math.Abs(a), Math.Abs(b)));
    }
}
