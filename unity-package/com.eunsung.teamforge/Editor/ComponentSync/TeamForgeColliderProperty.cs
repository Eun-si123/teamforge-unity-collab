using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace EunSung.TeamForge
{
    // Immutable, exact saved-Component target and one bounded value. Socket
    // authorization belongs to ComponentSync; this class only performs CAS
    // on one allowlisted SerializedProperty and never manipulates global Undo.
    internal sealed class TeamForgeColliderProperty
    {
        internal TeamForgeColliderProperty(string sceneId, string objectId, string componentId,
            string typeName, string path, string kind, bool boolean, float number, Vector3 vector, long revision = 0)
        {
            SceneId = sceneId; ObjectId = objectId; ComponentId = componentId;
            TypeName = typeName; Path = path; Kind = kind;
            Boolean = boolean; Number = number; Vector = vector; Revision = revision;
        }

        internal long Revision { get; }
        internal string SceneId { get; }
        internal string ObjectId { get; }
        internal string ComponentId { get; }
        internal string TypeName { get; }
        internal string Path { get; }
        internal string Kind { get; }
        internal bool Boolean { get; }
        internal float Number { get; }
        internal Vector3 Vector { get; }
        internal string Key => SceneId + "|" + ObjectId + "|" + ComponentId + "|" + TypeName + "|" + Path + "|" + Kind;

        internal bool IsValid
        {
            get
            {
                if (Revision < 0 || !TeamForgeWp6ComponentIdentity.IsSceneGuid(SceneId) ||
                    !TeamForgeColliderComponentCatalogRow.IsOwnerId(ObjectId, SceneId) ||
                    !TeamForgeColliderComponentCatalogRow.IsComponentId(ComponentId, SceneId) ||
                    ObjectId == ComponentId)
                    return false;
                var spec = TeamForgeColliderContract.Find(TypeName, Path);
                return spec != null && Kind == spec.Kind && ValueInRange(spec, Boolean, Number, Vector);
            }
        }

        // An int32 value is carried in Number: every int in a declared range is
        // exactly representable as a float, and a fractional value is rejected.
        internal static bool ValueInRange(TeamForgeColliderContract.Property spec, bool boolean, float number, Vector3 vector)
        {
            if (spec == null) return false;
            if (spec.Kind == "boolean") return true;
            if (spec.Kind == "float") return InRange(number, spec.NonNegative);
            if (spec.Kind == "int32")
                return !float.IsNaN(number) && number >= spec.Minimum && number <= spec.Maximum &&
                    number == (float)Math.Floor(number);
            return spec.Kind == "vector3" &&
                InRange(vector.x, spec.NonNegative) && InRange(vector.y, spec.NonNegative) && InRange(vector.z, spec.NonNegative);
        }

        internal bool SameTarget(TeamForgeColliderProperty other) => other != null && Key == other.Key;
        internal bool SameValue(TeamForgeColliderProperty other)
        {
            if (other == null || Kind != other.Kind) return false;
            if (Kind == "boolean") return Boolean == other.Boolean;
            if (Kind == "float" || Kind == "int32") return Number.Equals(other.Number);
            return Vector.x.Equals(other.Vector.x) && Vector.y.Equals(other.Vector.y) && Vector.z.Equals(other.Vector.z);
        }
        internal TeamForgeColliderProperty WithValue(bool value) =>
            new TeamForgeColliderProperty(SceneId, ObjectId, ComponentId, TypeName, Path, Kind, value, Number, Vector, Revision);
        internal TeamForgeColliderProperty WithValue(float value) =>
            new TeamForgeColliderProperty(SceneId, ObjectId, ComponentId, TypeName, Path, Kind, Boolean, value, Vector, Revision);
        internal TeamForgeColliderProperty WithValue(Vector3 value) =>
            new TeamForgeColliderProperty(SceneId, ObjectId, ComponentId, TypeName, Path, Kind, Boolean, Number, value, Revision);

        internal TeamForgeColliderProperty WithRevision(long revision) =>
            new TeamForgeColliderProperty(SceneId, ObjectId, ComponentId, TypeName, Path, Kind, Boolean, Number, Vector, revision);

        internal static TeamForgeColliderProperty FromObservation(
            TeamForgeWp6InspectorProbe.Observation target, TeamForgeWp6InspectorProbe.PropertyObservation value) =>
            new TeamForgeColliderProperty(target.SceneId, target.ObjectId, target.ComponentId, target.TypeName,
                value.Path, value.Kind, value.Boolean, value.Number, value.Vector);

        internal static bool TryRead(TeamForgeColliderProperty target, out TeamForgeColliderProperty current,
            out string error) => TryObserve(target, out current, out error, out _);

        internal enum ObservationFailure { None, Unresolved, Unreadable, OutsideBounds }

        // A failed field read does not imply that the Component disappeared.
        // Distinguish the two using the same exact native lookup, not error text.
        internal static bool TryObserve(TeamForgeColliderProperty target, out TeamForgeColliderProperty current,
            out string error, out ObservationFailure failure)
        {
            current = null;
            failure = ObservationFailure.Unresolved;
            if (!Resolve(target, out var component, out error)) return false;
            failure = ObservationFailure.Unreadable;
            try
            {
                var serialized = new SerializedObject(component);
                serialized.UpdateIfRequiredOrScript();
                var property = serialized.FindProperty(target.Path);
                if (property == null || !MatchesPropertyType(property, target.Kind))
                { error = "The exact Collider property is unavailable."; return false; }
                // The signed saved-scene probe stays strict. A runtime property
                // read preserves the canonical server ID instead of substituting
                // this Editor's independently assigned native Component file ID.
                current = new TeamForgeColliderProperty(target.SceneId, target.ObjectId, target.ComponentId,
                    target.TypeName, target.Path, target.Kind,
                    target.Kind == "boolean" && property.boolValue,
                    target.Kind == "float" ? property.floatValue : target.Kind == "int32" ? property.intValue : 0f,
                    target.Kind == "vector3" ? property.vector3Value : Vector3.zero, target.Revision);
                if (!current.IsValid)
                {
                    failure = ObservationFailure.OutsideBounds;
                    current = null; error = "The local Collider value is outside the shared property bounds."; return false;
                }
                failure = ObservationFailure.None;
                error = string.Empty; return true;
            }
            catch (Exception)
            { current = null; error = "The exact runtime Collider property could not be observed safely."; return false; }
        }

        internal static bool TryApply(TeamForgeColliderProperty expectedCurrent, TeamForgeColliderProperty desired,
            out string error)
        {
            if (expectedCurrent == null || desired == null || !desired.IsValid ||
                !expectedCurrent.SameTarget(desired))
            {
                error = "A bounded value for the same exact Collider property is required.";
                return false;
            }
            if (!TryRead(expectedCurrent, out var actual, out error)) return false;
            if (!actual.SameValue(expectedCurrent))
            {
                error = "The Collider property changed locally; the local value was preserved for review.";
                return false;
            }
            if (actual.SameValue(desired)) { error = string.Empty; return true; }
            if (!Resolve(expectedCurrent, out var component, out error)) return false;
            var writeAttempted = false;
            try
            {
                var serialized = new SerializedObject(component);
                serialized.UpdateIfRequiredOrScript();
                var property = serialized.FindProperty(desired.Path);
                if (property == null || !MatchesPropertyType(property, desired.Kind))
                {
                    error = "The exact SerializedProperty type no longer matches.";
                    return false;
                }
                Write(property, desired);
                writeAttempted = true;
                serialized.ApplyModifiedPropertiesWithoutUndo();
                EditorSceneManager.MarkSceneDirty(component.gameObject.scene);
                if (TryRead(desired, out var after, out error) && after.SameValue(desired))
                {
                    error = string.Empty;
                    return true;
                }
                // This synchronous main-thread call owns only this field. If Unity
                // normalized/clamped it, restore its captured before-image too.
                // Checking only equality with the desired value would leave that
                // failed after-image behind when reporting a rejected batch.
                RollbackOwnField(component, expectedCurrent);
                error = "Unity did not retain the exact requested Collider value.";
                return false;
            }
            catch (Exception)
            {
                if (writeAttempted) RollbackOwnField(component, expectedCurrent);
                error = "The exact Collider property could not be applied safely.";
                return false;
            }
        }

        private static void RollbackOwnField(Component component, TeamForgeColliderProperty before)
        {
            try
            {
                if (!Resolve(before, out var resolved, out _) || resolved != component) return;
                var serialized = new SerializedObject(component);
                serialized.UpdateIfRequiredOrScript();
                var property = serialized.FindProperty(before.Path);
                if (property == null || !MatchesPropertyType(property, before.Kind)) return;
                Write(property, before);
                serialized.ApplyModifiedPropertiesWithoutUndo();
            }
            catch (Exception)
            {
                // The caller reports apply failure and blocks collaboration; it
                // must never claim a removed/unresolvable field was restored.
            }
        }

        internal string ToWireJson(bool includeSceneId = true) => TeamForgeColliderPropertyWire.Serialize(this, includeSceneId);
        internal static bool TryParseRow(string json, out TeamForgeColliderProperty row, out string error) =>
            TeamForgeColliderPropertyWire.TryParseRow(json, null, out row, out error);
        internal static bool TryParseRows(string json, out List<TeamForgeColliderProperty> rows, out string error) =>
            TeamForgeColliderPropertyWire.TryParseRows(json, out rows, out error);

        private static bool Resolve(TeamForgeColliderProperty target, out Component component, out string error)
        {
            component = null;
            if (target == null || !target.IsValid)
            {
                error = "Collider identity, property type or value is invalid.";
                return false;
            }
            return TeamForgeColliderComponentBindings.TryResolve(target.SceneId, target.ObjectId,
                target.ComponentId, target.TypeName, out component, out error);
        }
        // Same limit as the server's Collider contract. Unity's Inspector warns
        // about float precision past 100,000 units; ordinary level geometry
        // (a 500-unit floor) stays well inside it.
        internal const float MaximumMagnitude = 100000f;

        internal static bool InRange(float value, bool nonNegative) => !float.IsNaN(value) && !float.IsInfinity(value) &&
            value <= MaximumMagnitude && value >= (nonNegative ? 0f : -MaximumMagnitude);
        // CapsuleCollider.m_Direction is an integer axis that the Editor may
        // present as an enum; intValue reads and writes the stored integer.
        internal static bool IsIntegerProperty(SerializedProperty property) =>
            property.propertyType == SerializedPropertyType.Integer ||
            property.propertyType == SerializedPropertyType.Enum;
        private static bool MatchesPropertyType(SerializedProperty property, string kind) =>
            (kind == "boolean" && property.propertyType == SerializedPropertyType.Boolean) ||
            (kind == "float" && property.propertyType == SerializedPropertyType.Float) ||
            (kind == "int32" && IsIntegerProperty(property)) ||
            (kind == "vector3" && property.propertyType == SerializedPropertyType.Vector3);
        private static void Write(SerializedProperty property, TeamForgeColliderProperty value)
        {
            if (value.Kind == "boolean") property.boolValue = value.Boolean;
            else if (value.Kind == "float") property.floatValue = value.Number;
            else if (value.Kind == "int32") property.intValue = (int)value.Number;
            else property.vector3Value = value.Vector;
        }
    }
}
