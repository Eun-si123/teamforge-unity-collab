using System;
using System.Collections.Generic;
using UnityEngine;

namespace EunSung.TeamForge.Tests
{
    // A Project's own settings asset, with the kinds of value one has.
    public sealed class TeamForgeAssetEditProbe : ScriptableObject
    {
        [Serializable] public abstract class Rule { public int power; }
        [Serializable] public sealed class Burn : Rule { public int seconds = 3; }
        [Serializable] public sealed class Push : Rule { public string direction = "up"; }

        public float speed = 1f;
        public string title = string.Empty;
        public List<int> numbers = new List<int>();
        public Material material;
        public AnimationCurve curve = new AnimationCurve();
        [SerializeReference] public Rule rule;
        public List<ScriptableObject> parts = new List<ScriptableObject>();
    }
}
