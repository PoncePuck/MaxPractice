// PropWheelIcons.cs - Flat icons and badges for the prop wheel's slots.
//
// Every slice shows a 3D preview of the game's own models, rendered by the slot template's
// ModelPreview (PropWheelModels builds them). Two things here go on top of that, drawn with
// Painter2D by a WheelIconElement inside the preview:
//
//   * A badge, for what a model cannot say: the record light in the corner of Record Traffic,
//     lit while recording.
//   * A whole flat icon, when a slice's model could not be built (the game's prefabs not
//     found, say). The preview is cleared and the icon drawn in its place.
//
// Icons are drawn in the colour the stylesheet gives the slot's name, so they change with the
// name when the slice lights up. Team red and blue stay as they are. Every icon is drawn in a
// unit square (0..1, y down) fitted to the preview's box.
//
// WheelNumber is the third thing that goes on a picture: a rink's number, on centre ice.

using UnityEngine;
using UnityEngine.UIElements;

namespace MaxPractice
{
    internal enum WheelIcon
    {
        None,
        RedGoalie,
        BlueGoalie,
        Traffic,
        RecordTraffic,
        SavePractice,
        TipPractice,
        Rink,
        NewRink,
        TeleportCenter,
        TeleportRedNet,
        TeleportBlueNet,

        // Drawn in a corner over a model.
        RecordBadge
    }

    /// <summary>Draws one slot's badge over its model preview, or its icon in place of one.</summary>
    internal sealed class WheelIconElement : VisualElement
    {
        private const string ElementName = "MaxPractice WheelIcon";

        private WheelIcon _icon;
        private bool _active;
        private Label _colorSource;

        private WheelIconElement()
        {
            name = ElementName;
            pickingMode = PickingMode.Ignore;
            style.position = Position.Absolute;
            style.left = 0f;
            style.top = 0f;
            style.right = 0f;
            style.bottom = 0f;
            generateVisualContent = Draw;
        }

        /// <summary>Give <paramref name="preview"/> this icon, adding the element the first time.</summary>
        internal static void Ensure(VisualElement preview, WheelIcon icon, bool active, Label colorSource)
        {
            WheelIconElement element = preview.Q<WheelIconElement>(ElementName);
            if (element == null)
            {
                element = new WheelIconElement();
                preview.Add(element);
            }

            if (element._icon == icon && element._active == active && ReferenceEquals(element._colorSource, colorSource)) return;
            element._icon = icon;
            element._active = active;
            element._colorSource = colorSource;
            element.MarkDirtyRepaint();
        }

        /// <summary>Redraw every icon among the wheel's slots: their names' colour may have changed. A badge has its own.</summary>
        internal static void RepaintAll(VisualElement slots)
        {
            if (slots == null) return;
            for (int i = 0; i < slots.childCount; i++)
            {
                WheelIconElement element = slots[i].Q<WheelIconElement>(ElementName);
                if (element != null && element._icon != WheelIcon.RecordBadge) element.MarkDirtyRepaint();
            }
        }

        private void Draw(MeshGenerationContext context)
        {
            Color ink = _colorSource != null ? _colorSource.resolvedStyle.color : Color.white;
            if (ink.a <= 0f) ink = Color.white;
            PropWheelIcons.Draw(context.painter2D, contentRect, _icon, _active, ink);
        }
    }

    /// <summary>
    /// A rink's number on its picture, in a disc on centre ice. The rink you are on has a red
    /// one. New Rink wears a plus the same way.
    /// </summary>
    internal static class WheelNumber
    {
        private const string ElementName = "MaxPractice WheelNumber";

        // Shares of the picture's width.
        private const float DiscSize = 0.195f, TextSize = 0.135f;

        private static readonly Color Disc = new Color32(50, 50, 50, 255);

        /// <summary>Put <paramref name="text"/> on the picture at <paramref name="at"/>, 0 to 1 across and down.</summary>
        internal static void Ensure(VisualElement preview, string text, Vector2 at, bool here)
        {
            Label disc = preview.Q<Label>(ElementName);
            if (disc == null)
            {
                disc = new Label { name = ElementName, pickingMode = PickingMode.Ignore };
                IStyle placed = disc.style;
                placed.position = Position.Absolute;
                placed.translate = new Translate(Length.Percent(-50f), Length.Percent(-50f));
                placed.unityTextAlign = TextAnchor.MiddleCenter;
                placed.whiteSpace = WhiteSpace.NoWrap;
                placed.marginLeft = placed.marginRight = placed.marginTop = placed.marginBottom = 0f;
                placed.paddingLeft = placed.paddingRight = placed.paddingTop = placed.paddingBottom = 0f;
                preview.Add(disc);
                if (preview.layout.width > 0f) Fit(preview, preview.layout.width);
            }

            if (disc.text != text) disc.text = text;
            disc.style.left = Length.Percent(at.x * 100f);
            disc.style.top = Length.Percent(at.y * 100f);
            disc.style.backgroundColor = here ? Glass.Red : Disc;
            disc.style.color = Glass.Text;
        }

        /// <summary>The picture is <paramref name="width"/> wide now: size its number to match, if it has one.</summary>
        internal static void Fit(VisualElement preview, float width)
        {
            Label disc = preview.Q<Label>(ElementName);
            if (disc == null) return;

            float size = Mathf.Round(width * DiscSize);
            IStyle style = disc.style;
            style.width = size;
            style.height = size;
            style.fontSize = Mathf.Round(width * TextSize);
            style.borderTopLeftRadius = style.borderTopRightRadius = size * 0.5f;
            style.borderBottomLeftRadius = style.borderBottomRightRadius = size * 0.5f;
        }
    }

    internal static class PropWheelIcons
    {
        private static readonly Color Red = new Color(0.92f, 0.24f, 0.22f, 1f);
        private static readonly Color Blue = new Color(0.24f, 0.54f, 1f, 1f);
        private static readonly Color Shade = new Color(0f, 0f, 0f, 0.45f);

        /// <summary>The unit square, fitted to the box, with a painter.</summary>
        private struct Canvas
        {
            public Painter2D P;
            public Vector2 Origin;
            public float Size;

            public Vector2 At(float x, float y) => Origin + new Vector2(x * Size, y * Size);
            public float W(float width) => width * Size;
        }

        internal static void Draw(Painter2D painter, Rect box, WheelIcon icon, bool active, Color ink)
        {
            if (painter == null || float.IsNaN(box.width) || float.IsNaN(box.height) || box.width <= 2f || box.height <= 2f)
                return;

            float size = Mathf.Min(box.width, box.height) * 0.9f;
            var c = new Canvas { P = painter, Origin = box.center - new Vector2(size, size) * 0.5f, Size = size };
            painter.lineCap = LineCap.Round;
            painter.lineJoin = LineJoin.Round;

            switch (icon)
            {
                case WheelIcon.RedGoalie: Goalie(c, Red, ink); break;
                case WheelIcon.BlueGoalie: Goalie(c, Blue, ink); break;
                case WheelIcon.Traffic: Traffic(c, ink); break;
                case WheelIcon.RecordTraffic: RecordTraffic(c, ink, active); break;
                case WheelIcon.SavePractice: SavePractice(c, ink); break;
                case WheelIcon.TipPractice: TipPractice(c, ink); break;
                case WheelIcon.Rink: RinkWithLines(c, ink, active); break;
                case WheelIcon.NewRink: NewRink(c, ink); break;
                case WheelIcon.TeleportCenter: Teleport(c, ink, 0.5f, 0.58f, ink); break;
                case WheelIcon.TeleportRedNet: Teleport(c, ink, 0.5f, 0.86f, Red); break;
                case WheelIcon.TeleportBlueNet: Teleport(c, ink, 0.5f, 0.24f, Blue); break;
                case WheelIcon.RecordBadge: RecordLight(c, 0.78f, 0.22f, active); break;   // inside the round picture
            }
        }

        // ------------------------------------------------------------------
        // Icons
        // ------------------------------------------------------------------

        /// <summary>A net seen from the front in the team's colour, with its crease.</summary>
        private static void Goalie(Canvas c, Color team, Color ink)
        {
            Net(c, 0.16f, 0.18f, 0.84f, 0.68f, team, Fade(ink, 0.5f));
            Line(c, 0.06f, 0.68f, 0.94f, 0.68f, 0.04f, ink);

            c.P.strokeColor = Fade(team, 0.85f);
            c.P.lineWidth = c.W(0.035f);
            c.P.BeginPath();
            c.P.Arc(c.At(0.5f, 0.68f), c.W(0.22f), Deg(0f), Deg(180f));
            c.P.Stroke();
        }

        /// <summary>A skater on the move.</summary>
        private static void Traffic(Canvas c, Color ink)
        {
            Skater(c, 0f, 0f, 1f, ink);
            Color trail = Fade(ink, 0.55f);
            Line(c, 0.04f, 0.32f, 0.2f, 0.32f, 0.035f, trail);
            Line(c, 0.0f, 0.43f, 0.2f, 0.43f, 0.035f, trail);
            Line(c, 0.06f, 0.54f, 0.22f, 0.54f, 0.035f, trail);
        }

        /// <summary>A skater and a record light: lit while recording.</summary>
        private static void RecordTraffic(Canvas c, Color ink, bool recording)
        {
            Skater(c, -0.04f, 0.1f, 0.86f, ink);
            RecordLight(c, 0.8f, 0.2f, recording);
        }

        /// <summary>A record light: solid while recording, a ring round a dot otherwise.</summary>
        private static void RecordLight(Canvas c, float x, float y, bool recording)
        {
            if (recording)
            {
                Circle(c, x, y, 0.12f, Red);
                return;
            }
            Circle(c, x, y, 0.11f, Shade);
            Ring(c, x, y, 0.1f, 0.045f, Red);
            Circle(c, x, y, 0.04f, Red);
        }

        /// <summary>Shots flying at a net.</summary>
        private static void SavePractice(Canvas c, Color ink)
        {
            Net(c, 0.42f, 0.16f, 0.94f, 0.58f, ink, Fade(ink, 0.45f));
            Line(c, 0.36f, 0.58f, 1.0f, 0.58f, 0.035f, ink);

            Color trail = Fade(ink, 0.5f);
            Shot(c, 0.28f, 0.3f, ink, trail);
            Shot(c, 0.22f, 0.52f, ink, trail);
            Shot(c, 0.3f, 0.76f, ink, trail);
        }

        /// <summary>A puck glancing off a stick blade.</summary>
        private static void TipPractice(Canvas c, Color ink)
        {
            // The stick.
            Line(c, 0.14f, 0.06f, 0.38f, 0.66f, 0.065f, ink);
            Line(c, 0.38f, 0.66f, 0.58f, 0.7f, 0.065f, ink);

            // In from the point, dashed.
            Color path = Fade(ink, 0.6f);
            Dashed(c, 0.96f, 0.16f, 0.66f, 0.56f, 3, 0.035f, path);

            Puck(c, 0.66f, 0.6f, 0.15f, 0.065f, ink);

            // And away, redirected.
            Line(c, 0.7f, 0.7f, 0.9f, 0.9f, 0.04f, ink);
            Line(c, 0.9f, 0.9f, 0.9f, 0.76f, 0.04f, ink);
            Line(c, 0.9f, 0.9f, 0.76f, 0.9f, 0.04f, ink);
        }

        /// <summary>A rink from above, its lines in. Filled in faintly when it is the one you're on.</summary>
        private static void RinkWithLines(Canvas c, Color ink, bool here)
        {
            if (here)
            {
                RinkOutline(c);
                c.P.fillColor = Fade(ink, 0.2f);
                c.P.Fill();
            }

            Line(c, 0.24f, 0.5f, 0.76f, 0.5f, 0.035f, Red);
            Line(c, 0.24f, 0.36f, 0.76f, 0.36f, 0.035f, Blue);
            Line(c, 0.24f, 0.64f, 0.76f, 0.64f, 0.035f, Blue);
            Line(c, 0.3f, 0.14f, 0.7f, 0.14f, 0.02f, Red);
            Line(c, 0.3f, 0.86f, 0.7f, 0.86f, 0.02f, Red);
            Ring(c, 0.5f, 0.5f, 0.075f, 0.025f, ink);

            RinkOutline(c);
            c.P.strokeColor = ink;
            c.P.lineWidth = c.W(0.05f);
            c.P.Stroke();
        }

        /// <summary>A bare rink with a plus on it.</summary>
        private static void NewRink(Canvas c, Color ink)
        {
            RinkOutline(c);
            c.P.strokeColor = Fade(ink, 0.8f);
            c.P.lineWidth = c.W(0.05f);
            c.P.Stroke();

            Line(c, 0.5f, 0.36f, 0.5f, 0.64f, 0.08f, ink);
            Line(c, 0.36f, 0.5f, 0.64f, 0.5f, 0.08f, ink);
        }

        /// <summary>A rink with a pin on the spot: centre ice, or a net. Blue's end is at the top, red's at the bottom.</summary>
        private static void Teleport(Canvas c, Color ink, float x, float y, Color pin)
        {
            Line(c, 0.3f, 0.14f, 0.7f, 0.14f, 0.025f, Blue);
            Line(c, 0.3f, 0.86f, 0.7f, 0.86f, 0.025f, Red);
            Line(c, 0.24f, 0.5f, 0.76f, 0.5f, 0.02f, Fade(ink, 0.4f));

            RinkOutline(c);
            c.P.strokeColor = Fade(ink, 0.75f);
            c.P.lineWidth = c.W(0.045f);
            c.P.Stroke();

            Pin(c, x, y, pin);
        }

        // ------------------------------------------------------------------
        // Parts
        // ------------------------------------------------------------------

        /// <summary>A goal frame (posts and crossbar) over its netting.</summary>
        private static void Net(Canvas c, float x0, float y0, float x1, float y1, Color frame, Color mesh)
        {
            for (int k = 1; k <= 3; k++)
            {
                float x = Mathf.Lerp(x0, x1, k / 4f);
                Line(c, x, y0, x, y1, 0.022f, mesh);
            }
            for (int k = 1; k <= 2; k++)
            {
                float y = Mathf.Lerp(y0, y1, k / 3f);
                Line(c, x0, y, x1, y, 0.022f, mesh);
            }

            c.P.strokeColor = frame;
            c.P.lineWidth = c.W(0.075f);
            c.P.BeginPath();
            c.P.MoveTo(c.At(x0, y1));
            c.P.LineTo(c.At(x0, y0));
            c.P.LineTo(c.At(x1, y0));
            c.P.LineTo(c.At(x1, y1));
            c.P.Stroke();
        }

        /// <summary>A skater facing right, stick down, in the box scaled by <paramref name="k"/> and moved by dx, dy.</summary>
        private static void Skater(Canvas c, float dx, float dy, float k, Color ink)
        {
            var s = new Canvas { P = c.P, Origin = c.At(dx, dy), Size = c.Size * k };

            Circle(s, 0.48f, 0.15f, 0.085f, ink);

            Line(s, 0.46f, 0.26f, 0.38f, 0.52f, 0.085f, ink);   // body
            Line(s, 0.45f, 0.31f, 0.62f, 0.44f, 0.06f, ink);    // arm

            s.P.strokeColor = ink;
            s.P.lineWidth = s.W(0.07f);
            s.P.BeginPath();                                     // back leg
            s.P.MoveTo(s.At(0.38f, 0.52f));
            s.P.LineTo(s.At(0.28f, 0.66f));
            s.P.LineTo(s.At(0.17f, 0.8f));
            s.P.Stroke();
            s.P.BeginPath();                                     // front leg
            s.P.MoveTo(s.At(0.38f, 0.52f));
            s.P.LineTo(s.At(0.52f, 0.64f));
            s.P.LineTo(s.At(0.5f, 0.84f));
            s.P.Stroke();

            Line(s, 0.09f, 0.82f, 0.24f, 0.82f, 0.035f, ink);   // blades
            Line(s, 0.43f, 0.88f, 0.58f, 0.88f, 0.035f, ink);

            Line(s, 0.58f, 0.36f, 0.75f, 0.84f, 0.05f, ink);    // stick
            Line(s, 0.75f, 0.84f, 0.92f, 0.84f, 0.05f, ink);
        }

        /// <summary>A puck in flight with a speed trail behind it.</summary>
        private static void Shot(Canvas c, float x, float y, Color puck, Color trail)
        {
            Line(c, x - 0.24f, y, x - 0.12f, y, 0.03f, trail);
            Puck(c, x, y, 0.13f, 0.06f, puck);
        }

        /// <summary>A puck side on: a short bar with round ends.</summary>
        private static void Puck(Canvas c, float x, float y, float length, float thickness, Color color)
        {
            float half = Mathf.Max(0f, length - thickness) * 0.5f;
            Line(c, x - half, y, x + half, y, thickness, color);
        }

        /// <summary>A map pin with its point on the spot.</summary>
        private static void Pin(Canvas c, float x, float y, Color color)
        {
            const float Radius = 0.09f;
            const float Rise = 0.16f;
            Vector2 head = c.At(x, y - Rise);

            c.P.fillColor = color;
            c.P.BeginPath();
            c.P.MoveTo(c.At(x, y));
            c.P.Arc(head, c.W(Radius), Deg(140f), Deg(400f));
            c.P.ClosePath();
            c.P.Fill();

            c.P.strokeColor = Shade;
            c.P.lineWidth = c.W(0.015f);
            c.P.Stroke();

            Circle(c, x, y - Rise, 0.035f, Shade);
        }

        /// <summary>The rink's boards as a path, for the caller to fill or stroke.</summary>
        private static void RinkOutline(Canvas c)
        {
            const float X0 = 0.24f, Y0 = 0.04f, X1 = 0.76f, Y1 = 0.96f, R = 0.14f;
            float r = c.W(R);
            Painter2D p = c.P;
            p.BeginPath();
            p.MoveTo(c.At(X0 + R, Y0));
            p.LineTo(c.At(X1 - R, Y0));
            p.ArcTo(c.At(X1, Y0), c.At(X1, Y0 + R), r);
            p.LineTo(c.At(X1, Y1 - R));
            p.ArcTo(c.At(X1, Y1), c.At(X1 - R, Y1), r);
            p.LineTo(c.At(X0 + R, Y1));
            p.ArcTo(c.At(X0, Y1), c.At(X0, Y1 - R), r);
            p.LineTo(c.At(X0, Y0 + R));
            p.ArcTo(c.At(X0, Y0), c.At(X0 + R, Y0), r);
            p.ClosePath();
        }

        private static void Line(Canvas c, float x0, float y0, float x1, float y1, float width, Color color)
        {
            c.P.strokeColor = color;
            c.P.lineWidth = c.W(width);
            c.P.BeginPath();
            c.P.MoveTo(c.At(x0, y0));
            c.P.LineTo(c.At(x1, y1));
            c.P.Stroke();
        }

        private static void Dashed(Canvas c, float x0, float y0, float x1, float y1, int dashes, float width, Color color)
        {
            // Each dash takes two thirds of its share of the line.
            float share = 1f / dashes;
            for (int i = 0; i < dashes; i++)
            {
                float a = i * share, b = a + share * 0.66f;
                Line(c, Mathf.Lerp(x0, x1, a), Mathf.Lerp(y0, y1, a), Mathf.Lerp(x0, x1, b), Mathf.Lerp(y0, y1, b), width, color);
            }
        }

        private static void Circle(Canvas c, float x, float y, float radius, Color color)
        {
            c.P.fillColor = color;
            c.P.BeginPath();
            c.P.Arc(c.At(x, y), c.W(radius), Deg(0f), Deg(360f));
            c.P.ClosePath();
            c.P.Fill();
        }

        private static void Ring(Canvas c, float x, float y, float radius, float width, Color color)
        {
            c.P.strokeColor = color;
            c.P.lineWidth = c.W(width);
            c.P.BeginPath();
            c.P.Arc(c.At(x, y), c.W(radius), Deg(0f), Deg(360f));
            c.P.ClosePath();
            c.P.Stroke();
        }

        private static Angle Deg(float degrees) => new Angle(degrees, AngleUnit.Degree);

        private static Color Fade(Color color, float alpha) => new Color(color.r, color.g, color.b, color.a * alpha);
    }
}
