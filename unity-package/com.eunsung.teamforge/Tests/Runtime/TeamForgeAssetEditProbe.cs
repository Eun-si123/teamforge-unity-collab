using System.Collections.Generic;
using UnityEngine;

namespace EunSung.TeamForge.Tests
{
    // A Project's own settings asset, with the kinds of value one has.
    public sealed class TeamForgeAssetEditProbe : ScriptableObject
    {
        public float speed = 1f;
        public string title = string.Empty;
        public List<int> numbers = new List<int>();
        public Material material;
        public AnimationCurve curve = new AnimationCurve();
    }
}
