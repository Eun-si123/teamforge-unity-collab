using System;
using System.Reflection;
using UnityEngine;
using Object = UnityEngine.Object;

namespace EunSung.TeamForge
{
    // The shapes made with Unity's ProBuilder package (#1143). Its Component has the points and the
    // faces, which are shared as any other values, and makes the Mesh of them. That is no asset and
    // in no file but the Scene, so every Editor makes its own.
    internal static class TeamForgeProBuilder
    {
        // By name: a Project can be without the package.
        private static readonly Type Shape = Type.GetType("UnityEngine.ProBuilder.ProBuilderMesh, Unity.ProBuilder");

        internal static bool Is(Object component) => Shape != null && component.GetType() == Shape;

        // Also where it is shown.
        internal static bool HasMesh(Object component) => Shape != null &&
            (Is(component) || (component is MeshFilter or MeshCollider && ((Component)component).TryGetComponent(Shape, out _)));

        // That Mesh, and what each person has selected of it.
        internal static bool IsDerived(string root) => root is "m_Mesh" or "m_VersionIndex" || root.StartsWith("m_Selected", StringComparison.Ordinal);

        // As the package does after Undo.
        internal static void MakeMesh(Component component)
        {
            try
            {
                foreach (var name in new[] { "ToMesh", "Refresh" })
                {
                    var method = Array.Find(component.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public),
                        one => one.Name == name && one.GetParameters() is { Length: 1 } parameters && parameters[0].HasDefaultValue);
                    if (method == null) return;
                    var option = method.GetParameters()[0];
                    method.Invoke(component, new[] { Enum.ToObject(option.ParameterType, option.DefaultValue) });
                }
            }
            catch (TargetInvocationException problem)
            {
                TeamForgeDiagnostics.Warning($"The shape of '{component.name}' could not be made: {problem.InnerException?.Message}");
            }
        }
    }
}
