// Glass.cs - The base game's glass, for the mod's own UI.
//
// The game draws its windows as glass: whatever is behind them blurred, under a dark see-through
// tint, with square corners and a soft shadow (UI.Panel, UI.Window). Make gives a plain element
// the same look the same way: it wears the game's classes and carries the layers they style, so
// the game's own stylesheet does the drawing. A game update that restyles its panels restyles
// these with them.
//
// Nothing here needs those classes to be there. If an update renames them, the layers still sit
// where they should and the panel falls back to a plain dark tint: less pretty, just as readable.
//
// The colours are the ones the game's theme uses for the same jobs, but for the red. That is the
// mod's own: what is open, on or bound, and the keys themselves, where the game uses white or green.

using UnityEngine;
using UnityEngine.UIElements;

namespace MaxPractice
{
    internal static class Glass
    {
        /// <summary>The tint over the blur (the theme's --panel-tint), and what a wheel slice is filled with.</summary>
        internal static readonly Color Tint = new Color32(50, 50, 50, 191);

        /// <summary>The tint with no blur behind it: a little heavier, so text stays readable.</summary>
        private static readonly Color PlainTint = new Color32(40, 40, 40, 235);

        /// <summary>A step into the glass: a window's header, a sunken list.</summary>
        internal static readonly Color Shade = new Color(0f, 0f, 0f, 0.2f);

        /// <summary>Two steps in: a text field or a key on a row.</summary>
        internal static readonly Color Well = new Color(0f, 0f, 0f, 0.4f);

        /// <summary>
        /// A step out of the glass: a row, a button, a tab. The game paints these rgb(64, 64, 64);
        /// this lands on that colour over the tint while letting the blur show through.
        /// </summary>
        internal static readonly Color Film = new Color(1f, 1f, 1f, 0.09f);

        /// <summary>Under the pointer: white, with black text.</summary>
        internal static readonly Color Lit = Color.white;

        /// <summary>The mod's red, to put white text on.</summary>
        internal static readonly Color Red = new Color32(200, 48, 48, 255);

        /// <summary>
        /// The same to write with, for a window's title and nothing smaller: glass over ice is a
        /// mid grey, and red on that can hardly be read at a row's size.
        /// </summary>
        internal static readonly Color RedText = new Color32(255, 72, 72, 255);

        /// <summary>Red glass: a row being dragged.</summary>
        internal static readonly Color RedFilm = new Color(200f / 255f, 48f / 255f, 48f / 255f, 0.6f);

        internal static readonly Color Text = Color.white;
        internal static readonly Color Muted = new Color(1f, 1f, 1f, 0.6f);
        internal static readonly Color InkOnLit = Color.black;
        internal static readonly Color MutedOnLit = new Color(0f, 0f, 0f, 0.6f);

        /// <summary>The theme's text sizes.</summary>
        internal const float Tiny = 12f, Small = 16f, Body = 24f, Heading = 32f;

        /// <summary>
        /// Turn <paramref name="element"/> into a pane of the game's glass. Returns the tint layer,
        /// for a caller that wants to colour it.
        /// </summary>
        internal static VisualElement Make(VisualElement element, bool shadow = true)
        {
            // EnableInClassList, not AddToClassList: binding AddToClassList against this Unity's
            // UIElementsModule needs netstandard 2.1, which a net48 build does not have (CS1705).
            element.EnableInClassList("panel", true);
            element.EnableInClassList("backdropBlur", true);
            if (!shadow) element.EnableInClassList("noShadow", true);

            VisualElement blur = Layer("Blur");
            VisualElement tint = Layer("Backdrop");
            tint.RegisterCallback<GeometryChangedEvent>(_ =>
            {
                // The stylesheet has had its say by now. No colour from it means the classes are gone.
                if (tint.resolvedStyle.backgroundColor.a <= 0f && tint.style.backgroundColor.keyword == StyleKeyword.Null)
                    tint.style.backgroundColor = PlainTint;
            });

            // As the game does: the layers are only there while there is something to cover. A
            // blur over an element with no area costs a pass and draws nothing.
            element.RegisterCallback<GeometryChangedEvent>(e =>
            {
                if (e.target != element) return;
                if (e.newRect.width > 0f && e.newRect.height > 0f) Attach(element, blur, tint);
                else Detach(blur, tint);
            });
            Rect now = element.layout;
            if (now.width > 0f && now.height > 0f) Attach(element, blur, tint);
            return tint;
        }

        private static void Attach(VisualElement element, VisualElement blur, VisualElement tint)
        {
            if (blur.hierarchy.parent != element) element.hierarchy.Insert(0, blur);
            if (tint.hierarchy.parent != element) element.hierarchy.Insert(1, tint);
        }

        private static void Detach(VisualElement blur, VisualElement tint)
        {
            blur.RemoveFromHierarchy();
            tint.RemoveFromHierarchy();
        }

        private static VisualElement Layer(string name)
        {
            var layer = new VisualElement { name = name, pickingMode = PickingMode.Ignore };
            layer.style.position = Position.Absolute;
            layer.style.left = 0f;
            layer.style.right = 0f;
            layer.style.top = 0f;
            layer.style.bottom = 0f;
            return layer;
        }
    }
}
