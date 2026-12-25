using UnityEngine;

namespace EunSung.TeamForge
{
    // The Inspector values of one kind of Component that a Hierarchy row
    // carries, such as a Light or a Renderer's Materials (#1143).
    internal interface ITeamForgeComponentValues
    {
        // The Component on this object that shows such values, or null.
        Component FindOn(GameObject target);

        bool SameAs(ITeamForgeComponentValues other);

        // An asset the values name that this Project does not have, or null.
        string FirstMissing();

        void ApplyTo(GameObject target);

        void WriteTo(HierarchyOperationMessage message);
    }
}
