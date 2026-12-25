using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Events;

namespace EunSung.TeamForge.Tests
{
    // Stands in for a script of the user's own: one field of each kind Unity
    // can serialize. Unity adds no script of an Editor assembly to an object,
    // so it is in one of its own.
    public sealed class TeamForgeComponentEditProbe : MonoBehaviour
    {
        public enum Mood { Calm = 0, Angry = 7 }

        [Serializable]
        public sealed class Item
        {
            public string name;
            public List<int> counts = new List<int>();
        }

        [Serializable] private sealed class Managed { public int value; }

        [Serializable] public abstract class Shape { public string label = string.Empty; }
        [Serializable] public sealed class Circle : Shape { public float radius = 1f; }
        [Serializable] public sealed class Square : Shape
        {
            public List<int> sides = new List<int>();
            [SerializeReference] public Shape inside;
        }

        public float speed = 1f;
        public double precise;
        public ulong large;
        public bool ready;
        public string title = string.Empty;
        public Mood mood;
        public LayerMask layers;
        public Color tint = Color.white;
        public Vector3 offset;
        public List<Item> items = new List<Item>();
        public AnimationCurve curve = new AnimationCurve();
        public Gradient gradient = new Gradient();
        public UnityEvent onHit = new UnityEvent();
        public Material material;
        public GameObject target;
        public Transform anchor;
        [HideInInspector] public int hidden;
        // Saved as "<Health>k__BackingField".
        [field: SerializeField] public int Health { get; set; }
        [Range(0, 10)] public int limited;
        [SerializeReference] private object _managed = new Managed();
        [SerializeReference] public Shape shape;
        [SerializeReference] public List<Shape> shapes = new List<Shape>();

        private void OnValidate()
        {
            if (limited > 10) limited = 10;
        }
    }
}
