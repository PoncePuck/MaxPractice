// PropMinimapIcons.cs - Draw a prop's minimap icon at its own size and proportions.
//
// The game draws every minimap marker the same size. MinimapMarkerRow paints the marker's
// shape (a square, or a triangle that turns with the object) to fill the icon element,
// and the game's stylesheet gives every icon element the same box. That suits the game's
// own props, which are roughly the same size as each other. Two practice props are not:
//
//   * the passer is the game's puck shooter shrunk to well under half its length, but it
//     drew the full-size machine's triangle;
//   * the mini net is a goal mouth, about twice as wide as it is deep, and the game has
//     no icon for a net at all.
//
// GamePropVisuals.AddMinimapMarker can give a marker a scale, and a prefix on
// MinimapMarkerRow.PaintIcon then draws that marker's shape at that scale, centred in the
// icon box. Scaling the drawing rather than resizing the element keeps the icon centred
// however the stylesheet places the element. The rotation still applies, because a turned
// icon is rotated as a whole element about its centre. The paint copies the game's own:
// a fill in the team colour and a thin dark outline.
//
// Client-side only, like the rest of the minimap.

using System.Runtime.CompilerServices;
using HarmonyLib;
using UnityEngine;
using UnityEngine.UIElements;

namespace MaxPractice
{
    [HarmonyPatch(typeof(MinimapMarkerRow), "PaintIcon")]
    internal static class PropMinimapIcons
    {
        // MinimapMarkerRow.IconOutlineColor and IconOutlineWidth.
        private static readonly Color OutlineColor = new Color(0f, 0f, 0f, 0.6f);
        private const float OutlineWidth = 1f;

        /// <summary>The smallest side drawn, in panel pixels, so an icon cannot shrink away.</summary>
        private const float MinSide = 3f;

        private static readonly ConditionalWeakTable<MinimapMarker, StrongBox<Vector2>> _scales =
            new ConditionalWeakTable<MinimapMarker, StrongBox<Vector2>>();

        private static readonly AccessTools.FieldRef<MinimapMarkerRow, MinimapMarker> MarkerRef = TryMarkerRef();

        // Built through a guard, not straight in the initialiser: FieldRefAccess throws when
        // the field is gone, and a throwing type initialiser would fail before Prepare could
        // turn the patch down.
        private static AccessTools.FieldRef<MinimapMarkerRow, MinimapMarker> TryMarkerRef()
        {
            try
            {
                return AccessTools.Field(typeof(MinimapMarkerRow), "marker") != null
                    ? AccessTools.FieldRefAccess<MinimapMarkerRow, MinimapMarker>("marker")
                    : null;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Draw <paramref name="marker"/>'s icon at <paramref name="scale"/> times the game's
        /// icon box: x across the icon, y along it. The minimap draws world X across and
        /// world Z along (UIMinimap.GetMinimapOffset), and a turned icon turns with its
        /// object, so x follows the object's own X axis (a net's width) and y its Z axis
        /// (its depth).
        /// </summary>
        internal static void SetScale(MinimapMarker marker, Vector2 scale)
        {
            if ((object)marker == null) return;
            _scales.Remove(marker);
            _scales.Add(marker, new StrongBox<Vector2>(scale));
        }

        internal static bool Prepare() =>
            AccessTools.Method(typeof(MinimapMarkerRow), "PaintIcon", new[] { typeof(MeshGenerationContext) }) != null &&
            MarkerRef != null;

        private static bool Prefix(MinimapMarkerRow __instance, MeshGenerationContext __0)
        {
            try
            {
                MinimapMarker marker = MarkerRef(__instance);
                if ((object)marker == null || !_scales.TryGetValue(marker, out StrongBox<Vector2> scale)) return true;

                VisualElement element = __0.visualElement;
                Rect box = element.contentRect;
                if (box.width <= 0f || box.height <= 0f) return false;   // nothing to draw into - the game draws nothing too

                float w = Mathf.Max(MinSide, Mathf.Round(box.width * scale.Value.x));
                float h = Mathf.Max(MinSide, Mathf.Round(box.height * scale.Value.y));
                var r = new Rect(box.center.x - w * 0.5f, box.center.y - h * 0.5f, w, h);

                // Point for point the game's own shapes, in the smaller box.
                Painter2D painter = __0.painter2D;
                painter.BeginPath();
                if (marker.IconShape == MinimapIconShape.Triangle)
                {
                    painter.MoveTo(new Vector2(r.center.x, r.yMin));
                    painter.LineTo(new Vector2(r.xMax, r.yMax));
                    painter.LineTo(new Vector2(r.xMin, r.yMax));
                }
                else
                {
                    painter.MoveTo(new Vector2(r.xMin, r.yMin));
                    painter.LineTo(new Vector2(r.xMax, r.yMin));
                    painter.LineTo(new Vector2(r.xMax, r.yMax));
                    painter.LineTo(new Vector2(r.xMin, r.yMax));
                }
                painter.ClosePath();
                painter.fillColor = element.resolvedStyle.color;
                painter.Fill();
                painter.strokeColor = OutlineColor;
                painter.lineWidth = OutlineWidth;
                painter.lineJoin = LineJoin.Miter;
                painter.Stroke();
                return false;
            }
            catch
            {
                return true;
            }
        }
    }
}
