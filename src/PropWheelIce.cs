// PropWheelIce.cs - The rink, and the round pieces of ice, in the prop wheel's pictures.
//
// The arena's own rink cannot be read at this size. Its lines are a few centimetres wide on ninety
// metres of ice, so in a picture a hundred-odd pixels across they vanish and every rink is the same
// white card. These are drawn for the size they are shown at: the arena's layout and proportions,
// the colours of its markings, and lines thick enough to see.
//
//   * AddRink: the whole rink with its boards, one tenth size, red's end down +X.
//   * AddCentre: a round piece of centre ice, two and a half metres across the radius.
//   * AddCrease: a round piece with a goal line and crease, for a net to stand on.
//   * AddStand: a round piece of any size for the players on the Goalies & Traffic page.
//
// All of it is flat shapes a little above one another, one mesh for each colour, built once and
// shared by every slice that shows it. y = 0 is the ice.

using System.Collections.Generic;
using UnityEngine;

namespace MaxPractice
{
    internal static class PropWheelIce
    {
        // The rink, in tenths of the arena's metres: half its length and width, the corners'
        // radius, and how far out the goal lines, blue lines and faceoff dots are.
        private const float RinkX = 4.575f, RinkZ = 2.25f, RinkCorner = 1.25f;
        private const float GoalLineX = 4.095f, BlueLineX = 1.4f, DotX = 3f, DotZ = 1.05f;

        /// <summary>The boards: how thick, how tall, and how far they carry on below the ice.</summary>
        private const float BoardWidth = 0.11f, BoardHeight = 0.16f, BoardDepth = 0.1f;

        /// <summary>How thick a round piece of ice is.</summary>
        private const float SlabDepth = 0.16f;

        internal const float CentreRadius = 2.6f;
        private const float CreaseSlabRadius = 2.75f, CreaseSlabZ = 0.35f, CreaseRadius = 2f;

        /// <summary>Between one layer of markings and the next, so they never fight over a pixel.</summary>
        private const float Layer = 0.006f;

        private enum Ink { Ice, Edge, Board, Rail, Red, Blue, Crease }

        private sealed class Part
        {
            public Ink Ink;
            public Mesh Mesh;
        }

        private static List<Part> _rink, _centre, _crease, _stand, _goalieStand;

        internal static bool AddRink(Transform parent) => Add(parent, ref _rink, BuildRink);
        internal static bool AddCentre(Transform parent) => Add(parent, ref _centre, BuildCentre);
        internal static bool AddCrease(Transform parent) => Add(parent, ref _crease, BuildCrease);

        /// <summary>
        /// A round piece of ice for players, <paramref name="radius"/> metres from its middle at
        /// <paramref name="x"/>, <paramref name="z"/> to its edge. A goalie's is painted as a crease.
        /// </summary>
        internal static bool AddStand(Transform parent, float x, float z, float radius, bool crease)
        {
            var stand = new GameObject("Stand");
            stand.transform.SetParent(parent, false);
            stand.transform.localPosition = new Vector3(x, 0f, z);
            stand.transform.localScale = new Vector3(radius, 1f, radius);   // drawn one metre across the radius
            return crease ? Add(stand.transform, ref _goalieStand, BuildGoalieStand) : Add(stand.transform, ref _stand, BuildStand);
        }

        private static bool Add(Transform parent, ref List<Part> parts, System.Action<Sketch> build)
        {
            if (parts == null)
            {
                var sketch = new Sketch();
                build(sketch);
                parts = sketch.Finish();
            }
            foreach (Part part in parts)
            {
                Material material = MaterialFor(part.Ink);
                if (material == null || part.Mesh == null) return false;
                PropStyle.AddPart(parent.gameObject, "Ice " + part.Ink, part.Mesh, material, 0);
            }
            return parts.Count > 0;
        }

        internal static void Dispose()
        {
            foreach (List<Part> parts in new[] { _rink, _centre, _crease, _stand, _goalieStand })
            {
                if (parts == null) continue;
                foreach (Part part in parts)
                    if (part.Mesh != null) Object.Destroy(part.Mesh);
            }
            _rink = _centre = _crease = _stand = _goalieStand = null;
        }

        /// <summary>
        /// The ice is off white and the paint a shade dark, because the preview's lights bring both
        /// up: at full white the ice burns out and takes the lines with it.
        /// </summary>
        private static Material MaterialFor(Ink ink)
        {
            switch (ink)
            {
                case Ink.Ice: return PropStyle.Get("MP_WheelIce", new Color(0.74f, 0.80f, 0.86f), 0.05f);
                case Ink.Edge: return PropStyle.Get("MP_WheelIceEdge", new Color(0.55f, 0.62f, 0.70f), 0f);
                case Ink.Board: return PropStyle.Get("MP_WheelBoard", new Color(0.85f, 0.85f, 0.87f), 0f);
                case Ink.Rail: return PropStyle.Get("MP_WheelRail", new Color(0.12f, 0.12f, 0.13f), 0f);
                case Ink.Red: return PropStyle.Get("MP_WheelRed", new Color(0.70f, 0.02f, 0.14f), 0f);
                case Ink.Blue: return PropStyle.Get("MP_WheelBlue", new Color(0.02f, 0.18f, 0.60f), 0f);
                default: return PropStyle.Get("MP_WheelCrease", new Color(0.36f, 0.62f, 0.86f), 0f);
            }
        }

        // ------------------------------------------------------------------
        // The pieces
        // ------------------------------------------------------------------

        private static void BuildRink(Sketch s)
        {
            const float Line = 0.17f, Thin = 0.085f;
            List<Vector2> ice = RoundedBox(RinkX, RinkZ, RinkCorner);
            List<Vector2> outside = RoundedBox(RinkX + BoardWidth, RinkZ + BoardWidth, RinkCorner + BoardWidth);

            s.Fill(Ink.Ice, ice, 0f);
            s.Wall(Ink.Edge, outside, -BoardDepth, BoardHeight, true);
            s.Wall(Ink.Board, ice, 0f, BoardHeight, false);
            s.Band(Ink.Rail, outside, ice, BoardHeight);

            foreach (float end in new[] { -1f, 1f })
            {
                float from = end > 0f ? 90f : -90f;   // the half of a circle that faces centre ice
                List<Vector2> crease = Arc(end * GoalLineX, 0f, 0.5f, from, 180f, 24);
                s.Fill(Ink.Crease, crease, Layer);
                s.Ring(Ink.Red, end * GoalLineX, 0f, 0.5f, Thin, Layer * 2f, from, 180f);
                AcrossRink(s, Ink.Red, end * GoalLineX, Thin, Layer * 2f);
                AcrossRink(s, Ink.Blue, end * BlueLineX, Line, Layer * 2f);

                foreach (float side in new[] { -1f, 1f })
                {
                    s.Ring(Ink.Red, end * DotX, side * DotZ, 0.6f, Thin, Layer * 2f);
                    s.Fill(Ink.Red, Arc(end * DotX, side * DotZ, 0.11f, 0f, 360f, 16), Layer * 2f);
                }

                // The net: a block of the colour of the team that defends it.
                float near = end * (GoalLineX + 0.02f), far = end * (GoalLineX + 0.24f);
                s.Block(end > 0f ? Ink.Red : Ink.Blue, Mathf.Min(near, far), Mathf.Max(near, far), 0.34f, 0.1f);
            }

            AcrossRink(s, Ink.Red, 0f, Line, Layer * 2f);
            s.Ring(Ink.Blue, 0f, 0f, 0.68f, 0.09f, Layer * 3f);
        }

        private static void BuildCentre(Sketch s)
        {
            Slab(s, 0f, CentreRadius);
            s.Fill(Ink.Red, Box(-0.15f, -CentreRadius * 0.997f, 0.15f, CentreRadius * 0.997f), Layer);
            s.Ring(Ink.Blue, 0f, 0f, 1.8f, 0.2f, Layer * 2f, 0f, 360f, 64);
        }

        private static void BuildCrease(Sketch s)
        {
            Slab(s, CreaseSlabZ, CreaseSlabRadius);
            s.Fill(Ink.Crease, Arc(0f, 0f, CreaseRadius, 0f, 180f, 40), Layer);
            s.Ring(Ink.Red, 0f, 0f, CreaseRadius - 0.07f, 0.14f, Layer * 2f, 0f, 180f);
            float half = Mathf.Sqrt(CreaseSlabRadius * CreaseSlabRadius - CreaseSlabZ * CreaseSlabZ) - 0.01f;
            s.Fill(Ink.Red, Box(-half, -0.07f, half, 0.07f), Layer * 2f);
        }

        private static void BuildStand(Sketch s) => Slab(s, 0f, 1f);

        private static void BuildGoalieStand(Sketch s)
        {
            Slab(s, 0f, 1f);
            s.Fill(Ink.Crease, Arc(0f, 0f, 0.86f, 0f, 360f, 64), Layer);
            s.Ring(Ink.Red, 0f, 0f, 0.86f, 0.07f, Layer * 2f, 0f, 360f, 64);
        }

        private static void Slab(Sketch s, float z, float radius)
        {
            List<Vector2> edge = Arc(0f, z, radius, 0f, 360f, 64);
            s.Fill(Ink.Ice, edge, 0f);
            s.Wall(Ink.Edge, edge, -SlabDepth, 0f, true);
        }

        /// <summary>A line straight across the rink at <paramref name="x"/>, from boards to boards.</summary>
        private static void AcrossRink(Sketch s, Ink ink, float x, float width, float y)
        {
            float half = Mathf.Min(HalfWidthAt(x - width * 0.5f), HalfWidthAt(x + width * 0.5f));
            s.Fill(ink, Box(x - width * 0.5f, -half, x + width * 0.5f, half), y);
        }

        private static float HalfWidthAt(float x)
        {
            float intoCorner = Mathf.Abs(x) - (RinkX - RinkCorner);
            if (intoCorner <= 0f) return RinkZ;
            return RinkZ - RinkCorner + Mathf.Sqrt(Mathf.Max(0f, RinkCorner * RinkCorner - intoCorner * intoCorner));
        }

        // ------------------------------------------------------------------
        // Outlines: x and z, anticlockwise seen from above with x to the right and z up
        // ------------------------------------------------------------------

        private static List<Vector2> Box(float x0, float z0, float x1, float z1) => new List<Vector2>
        {
            new Vector2(x1, z1), new Vector2(x0, z1), new Vector2(x0, z0), new Vector2(x1, z0)
        };

        /// <summary>Points round <paramref name="sweep"/> degrees of a circle. A part circle includes both its ends.</summary>
        private static List<Vector2> Arc(float x, float z, float radius, float from, float sweep, int steps)
        {
            int count = sweep >= 360f ? steps : steps + 1;
            var points = new List<Vector2>(count);
            for (int i = 0; i < count; i++)
            {
                float angle = (from + sweep * i / steps) * Mathf.Deg2Rad;
                points.Add(new Vector2(x + radius * Mathf.Cos(angle), z + radius * Mathf.Sin(angle)));
            }
            return points;
        }

        private static List<Vector2> RoundedBox(float halfX, float halfZ, float radius)
        {
            var points = new List<Vector2>();
            points.AddRange(Arc(halfX - radius, halfZ - radius, radius, 0f, 90f, 12));
            points.AddRange(Arc(-halfX + radius, halfZ - radius, radius, 90f, 90f, 12));
            points.AddRange(Arc(-halfX + radius, -halfZ + radius, radius, 180f, 90f, 12));
            points.AddRange(Arc(halfX - radius, -halfZ + radius, radius, 270f, 90f, 12));
            return points;
        }

        // ------------------------------------------------------------------
        // Meshes
        // ------------------------------------------------------------------

        /// <summary>Collects shapes by colour. The front of a triangle is the side its corners go round Cross(b - a, c - a) from.</summary>
        private sealed class Sketch
        {
            private readonly SortedDictionary<Ink, PropStyle.MeshBuilder> _inks = new SortedDictionary<Ink, PropStyle.MeshBuilder>();

            private PropStyle.MeshBuilder On(Ink ink)
            {
                if (!_inks.TryGetValue(ink, out PropStyle.MeshBuilder builder))
                    _inks[ink] = builder = new PropStyle.MeshBuilder();
                return builder;
            }

            private static int Point(PropStyle.MeshBuilder b, Vector2 at, float y)
            {
                b.Verts.Add(new Vector3(at.x, y, at.y));
                b.Normals.Add(Vector3.up);
                b.Uvs.Add(Vector2.zero);
                return b.Verts.Count - 1;
            }

            /// <summary>A flat shape facing up. Its outline has no dents.</summary>
            public void Fill(Ink ink, List<Vector2> outline, float y)
            {
                PropStyle.MeshBuilder b = On(ink);
                Vector2 middle = Vector2.zero;
                foreach (Vector2 p in outline) middle += p;
                int centre = Point(b, middle / outline.Count, y);
                int first = centre + 1;
                foreach (Vector2 p in outline) Point(b, p, y);
                for (int i = 0; i < outline.Count; i++)
                {
                    b.Tris.Add(centre);
                    b.Tris.Add(first + (i + 1) % outline.Count);
                    b.Tris.Add(first + i);
                }
            }

            /// <summary>The flat strip between two outlines with as many points as each other.</summary>
            public void Band(Ink ink, List<Vector2> outer, List<Vector2> inner, float y, bool closed = true)
            {
                PropStyle.MeshBuilder b = On(ink);
                int first = b.Verts.Count;
                for (int i = 0; i < outer.Count; i++)
                {
                    Point(b, outer[i], y);
                    Point(b, inner[i], y);
                }
                int spans = closed ? outer.Count : outer.Count - 1;
                for (int i = 0; i < spans; i++)
                {
                    int here = first + i * 2, next = first + (i + 1) % outer.Count * 2;
                    b.Tris.Add(here); b.Tris.Add(next + 1); b.Tris.Add(next);
                    b.Tris.Add(here); b.Tris.Add(here + 1); b.Tris.Add(next + 1);
                }
            }

            /// <summary>A line <paramref name="width"/> wide round a circle, or part of one.</summary>
            public void Ring(Ink ink, float x, float z, float radius, float width, float y, float from = 0f, float sweep = 360f, int steps = 40) =>
                Band(ink, Arc(x, z, radius + width * 0.5f, from, sweep, steps), Arc(x, z, radius - width * 0.5f, from, sweep, steps), y, sweep >= 360f);

            /// <summary>The upright side of an outline, seen from outside it or from inside.</summary>
            public void Wall(Ink ink, List<Vector2> outline, float bottom, float top, bool fromOutside)
            {
                PropStyle.MeshBuilder b = On(ink);
                for (int i = 0; i < outline.Count; i++)
                {
                    Vector2 p = outline[i], q = outline[(i + 1) % outline.Count];
                    Vector2 along = q - p;
                    if (along.sqrMagnitude < 1e-10f) continue;
                    Vector3 outwards = new Vector3(along.y, 0f, -along.x).normalized;
                    Vector3 pTop = new Vector3(p.x, top, p.y), qTop = new Vector3(q.x, top, q.y);
                    Vector3 pLow = new Vector3(p.x, bottom, p.y), qLow = new Vector3(q.x, bottom, q.y);
                    if (fromOutside) b.Quad(pTop, qTop, qLow, pLow, outwards);
                    else b.Quad(qTop, pTop, pLow, qLow, -outwards);
                }
            }

            /// <summary>A low box standing on the ice, across the rink's length.</summary>
            public void Block(Ink ink, float x0, float x1, float halfZ, float height) =>
                On(ink).Box(new Vector3(x0, 0f, -halfZ), new Vector3(x1, height, halfZ));

            public List<Part> Finish()
            {
                var parts = new List<Part>();
                foreach (KeyValuePair<Ink, PropStyle.MeshBuilder> ink in _inks)
                    parts.Add(new Part { Ink = ink.Key, Mesh = ink.Value.Build("MaxPractice_WheelIce_" + ink.Key) });
                return parts;
            }
        }
    }
}
