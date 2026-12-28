using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace EunSung.TeamForge
{
    // Unity finds what such an object refers to again after scripts compiled,
    // also an object of a Scene that was never saved with it. Play Mode's
    // reload of the Scene ends the references. Nothing is written to disk.
    internal sealed class TeamForgeKeptObjects : ScriptableSingleton<TeamForgeKeptObjects>
    {
        [SerializeField] internal List<GameObject> Objects = new List<GameObject>();
        // See TeamForgeSavedIdentityOwners.
        [SerializeField] internal List<GameObject> Borrowers = new List<GameObject>();
        [SerializeField] internal List<string> BorrowedIds = new List<string>();
        [SerializeField] internal List<GameObject> Owners = new List<GameObject>();
        [SerializeField] internal List<string> ReusedIds = new List<string>();
    }
}
