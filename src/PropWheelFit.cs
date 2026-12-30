// PropWheelFit.cs - Keeps each slot's picture inside its wedge where the game lays the wheel out.
//
// That is a wheel with nothing on it but the game's own props: no MaxPractice on the server, or a
// page a player has moved or hidden every practice slice from. Any other is PropWheelLayout's.
//
// The wheel's slot template gives every slot's ModelPreview the same box, sized for a wheel of a
// few slices. With more of them the box is wider than its wedge, and a model framed in it reaches
// over the wedge's edges.
//
// So each preview is cut down to the biggest circle that fits inside its wedge, around the point
// the slot centres it on: a square that wide, with fully rounded corners. The preview draws its
// picture as the element's background, which the corners clip, and frames its model to the box's
// smaller side, so a model fits the circle whole. A preview is never made bigger than the
// template's box, which is about MaxShare of the wheel's radius across.
//
// The circle comes from the wheel's own geometry (RadialMenu: its radius, dead zone, gap and
// slice count), not from fixed numbers, and is worked out again whenever the slot moves or
// changes size: the wheel opens or closes, the page changes, the screen resizes. Nothing is
// measured once and kept: a slot measured while the wheel was still growing or shrinking would
// keep that size for good.

using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using UnityEngine;
using UnityEngine.UIElements;
using ModelPreview = global::UI.ModelPreview;
using RadialMenu = global::UI.RadialMenu;

namespace MaxPractice
{
    internal static class PropWheelFit
    {
        /// <summary>Of the room the wedge gives, how much the picture takes, so it never quite touches an edge.</summary>
        private const float Margin = 0.95f;

        /// <summary>Points kept clear of the wedge's edge on top of the margin.</summary>
        private const float Padding = 2f;

        /// <summary>The smallest a picture is made, however narrow the wedge.</summary>
        private const float MinSide = 32f;

        /// <summary>
        /// The most a picture is made across, as a share of the wheel's radius: about the size of
        /// the template's own box (175 points across on a wheel 400 in radius).
        /// </summary>
        private const float MaxShare = 0.44f;

        /// <summary>Below this radius, in panel points, the wheel is opening or closing: nothing is measured.</summary>
        private const float MinWheelRadius = 60f;

        /// <summary>Resizes of one slot in one frame, so a layout that will not settle cannot loop.</summary>
        private const int MaxChangesPerFrame = 3;

        /// <summary>Fits written to the log, to check the numbers in a player's log.</summary>
        private const int MaxLogged = 24;

        private static readonly FieldInfo GapField = AccessTools.Field(typeof(RadialMenu), "gap");
        private static int _logged;

        private sealed class Fit
        {
            public VisualElement Slot;

            /// <summary>The side this last set, NaN before it set one.</summary>
            public float Side = float.NaN;

            public int Frame = -1;
            public int Changes;

            /// <summary>Fitting this slot threw once: it is left as it is from then on.</summary>
            public bool Broken;
        }

        private static readonly ConditionalWeakTable<ModelPreview, Fit> _fits = new ConditionalWeakTable<ModelPreview, Fit>();

        /// <summary>Keep <paramref name="slot"/>'s preview inside its wedge from now on. Safe to call every render.</summary>
        internal static void Track(VisualElement slot, ModelPreview preview)
        {
            if (slot == null || preview == null || _fits.TryGetValue(preview, out _)) return;

            var fit = new Fit { Slot = slot };
            _fits.Add(preview, fit);

            // The slot's layout changes when the wheel moves it (a page with a different number
            // of slices, a resize) and when this resizes the preview inside it.
            slot.RegisterCallback<GeometryChangedEvent>(_ => Apply(preview, fit));
            Apply(preview, fit);
        }

        private static void Apply(ModelPreview preview, Fit fit)
        {
            try
            {
                if (fit.Broken || preview.panel == null) return;
                RadialMenu menu = preview.GetFirstAncestorOfType<RadialMenu>();
                if (menu == null) return;

                Rect box = preview.layout;
                if (float.IsNaN(box.width) || float.IsNaN(box.height) || box.width < 1f || box.height < 1f) return;

                Rect wheel = menu.worldBound;
                float radius = Mathf.Min(wheel.width, wheel.height) * 0.5f;
                if (float.IsNaN(radius) || radius < MinWheelRadius) return;

                // Panel points per layout point, should anything above the slot be scaled.
                float perPoint = preview.worldBound.width / box.width;
                if (float.IsNaN(perPoint) || perPoint <= 0f) perPoint = 1f;

                float room = RoomInWedge(menu, fit.Slot, preview) / perPoint;
                float most = MaxShare * radius / perPoint;
                float side = Mathf.Max(MinSide, Mathf.Min(most, 2f * room));
                if (!float.IsNaN(fit.Side) && Mathf.Abs(side - fit.Side) < 1f) return;

                if (fit.Frame != Time.frameCount)
                {
                    fit.Frame = Time.frameCount;
                    fit.Changes = 0;
                }
                if (++fit.Changes > MaxChangesPerFrame) return;
                fit.Side = side;

                if (_logged < MaxLogged)
                {
                    _logged++;
                    Debug.Log($"[MaxPractice] Prop wheel fit: slot {menu.contentContainer.IndexOf(fit.Slot) + 1}/{menu.Count}, " +
                              $"wheel radius {radius:0}, box {box.width:0}x{box.height:0}, room {room:0}, side {side:0}.");
                }

                IStyle style = preview.style;
                style.width = side;
                style.height = side;
                style.flexGrow = 0f;
                style.flexShrink = 0f;
                style.alignSelf = Align.Center;

                float round = side * 0.5f;
                style.borderTopLeftRadius = round;
                style.borderTopRightRadius = round;
                style.borderBottomLeftRadius = round;
                style.borderBottomRightRadius = round;
            }
            catch (System.Exception e)
            {
                Debug.LogWarning("[MaxPractice] Prop wheel: could not fit a slot's picture to its wedge: " + e.Message);
                fit.Broken = true;
            }
        }

        /// <summary>
        /// The radius of the biggest circle round <paramref name="preview"/>'s centre that stays
        /// inside its slot's wedge, in panel points: clear of both straight edges (and half the
        /// gap the wheel leaves along each), the rim and the dead zone in the middle.
        /// </summary>
        private static float RoomInWedge(RadialMenu menu, VisualElement slot, VisualElement preview)
        {
            int count = menu.Count;
            int index = menu.contentContainer.IndexOf(slot);
            if (count <= 0 || index < 0) return float.MaxValue;

            Rect wheel = menu.worldBound;
            Vector2 centre = wheel.center;
            float radius = Mathf.Min(wheel.width, wheel.height) * 0.5f;
            float gap = GapField?.GetValue(menu) is float g ? g : 0f;
            float inner = radius * menu.DeadZone + gap * 0.5f;

            Vector2 at = preview.worldBound.center - centre;
            float distance = at.magnitude;
            if (distance < 1f) return 0f;

            float room = Mathf.Min(radius - distance, distance - inner);
            if (count > 1)
            {
                // Clock degrees, as the wheel lays its slices out: 0 straight up, clockwise.
                float angle = Mathf.Atan2(at.x, -at.y) * Mathf.Rad2Deg;
                float step = 360f / count;
                room = Mathf.Min(room, EdgeDistance(distance, Mathf.DeltaAngle(index * step, angle)) - gap * 0.5f);
                room = Mathf.Min(room, EdgeDistance(distance, Mathf.DeltaAngle(angle, (index + 1) * step)) - gap * 0.5f);
            }
            return Mathf.Max(0f, room * Margin - Padding);
        }

        /// <summary>How far a point <paramref name="distance"/> out, <paramref name="degrees"/> inside an edge, is from it.</summary>
        private static float EdgeDistance(float distance, float degrees)
        {
            if (degrees <= 0f) return 0f;
            if (degrees >= 90f) return distance;
            return distance * Mathf.Sin(degrees * Mathf.Deg2Rad);
        }
    }
}
