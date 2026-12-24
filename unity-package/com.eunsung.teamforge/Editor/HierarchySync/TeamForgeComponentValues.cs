using UnityEngine;

namespace EunSung.TeamForge
{
    // The Inspector values of one Component that a Hierarchy row carries: a
    // Light, a Camera or a Renderer's Materials (#1143).
    internal interface ITeamForgeComponentValues
    {
        // The Component on this object that shows such values, or null.
        Component FindOn(GameObject target);

        // What the Component shows now, or null when this build cannot
        // describe it: such a Component is neither unchanged nor an edit.
        ITeamForgeComponentValues Read(Component component);

        bool SameAs(ITeamForgeComponentValues other);

        // False while something the values name is missing in this Project.
        bool CanApply { get; }

        void ApplyTo(Component component);
    }
}
