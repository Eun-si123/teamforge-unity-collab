using UnityEngine;

namespace EunSung.TeamForge.Tests
{
    // A script that needs another one on the same object.
    [RequireComponent(typeof(TeamForgeComponentEditProbe))]
    public sealed class TeamForgeComponentEditDependent : MonoBehaviour
    {
    }
}
