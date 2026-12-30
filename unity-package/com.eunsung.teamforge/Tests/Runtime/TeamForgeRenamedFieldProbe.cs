using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Serialization;

namespace EunSung.TeamForge.Tests
{
    // A script whose fields had other names before.
    public sealed class TeamForgeRenamedFieldProbe : MonoBehaviour
    {
        [FormerlySerializedAs("pace")] public float stride = 1f;
        [FormerlySerializedAs("stops")] public List<string> places = new List<string>();
        public string title = string.Empty;
    }
}
