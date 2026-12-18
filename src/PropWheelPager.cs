// PropWheelPager.cs - Steps the prop wheel through its pages (see PropWheel).
//
// While the wheel is open and has more than one page:
//
//   * an arrow sits either side of it. Pointing at one lights it the way a lit slice is lit,
//     and nothing on the wheel is picked while it is lit, so clicking it, or letting go of
//     Use over it, never picks a slice. Clicking it steps a page.
//   * the page's name and a dot for each page sit under it. The name is the slot template's
//     own Name part inside an element with the slot classes, so the game's stylesheet draws
//     it like a slice's name (the trick the middle's "Remove All" uses).
//   * the Left and Right arrow keys and the mouse wheel step a page too.
//
// Paging wraps round and skips pages with nothing on them. The wheel opens on the page it
// was last on.
//
// Pointing at an arrow has to take effect inside the wheel's own frame, between finding the
// slice under the pointer and acting on a click, so that part is a postfix on
// UIPropWheel.UpdateHoveredIndex. Without that postfix the arrows are not shown, since a click
// on one would pick whichever slice lies in that direction; the keys still work.

using System;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UIElements;
using RadialMenu = global::UI.RadialMenu;

namespace MaxPractice
{
    internal static class PropWheelPager
    {
        private const string PagerName = "MaxPractice WheelPager";

        /// <summary>One mouse wheel step per this long, however fast the wheel spins.</summary>
        private const float ScrollRepeat = 0.15f;

        private static VisualElement _view;
        private static VisualElement _pager;
        private static PagerArrow _previous;
        private static PagerArrow _next;
        private static VisualElement _footer;
        private static Label _title;
        private static PageDots _dots;

        private static bool _shown;
        private static bool _failed;
        private static bool? _arrowsWork;
        private static Rect _menuRect;

        /// <summary>-1 pointing at the previous-page arrow, 1 at the next-page one, 0 neither.</summary>
        private static int _pointedArrow;
        private static float _nextScroll;

        /// <summary>
        /// UIPropWheel.UpdateHoveredIndex has found the slice under the pointer. With the pointer
        /// on an arrow there is none, so the click this frame cannot pick one.
        /// </summary>
        internal static void AfterUpdateHovered(UIPropWheel wheel)
        {
            _pointedArrow = 0;
            if (_failed || !_shown || !ArrowsWork()) return;

            IPanel panel = wheel.View != null ? wheel.View.panel : null;
            if (panel == null) return;

            Vector2 pointer = UIUtils.GetPointerPanelPosition(panel);
            if (_previous.Hit(pointer)) _pointedArrow = -1;
            else if (_next.Hit(pointer)) _pointedArrow = 1;

            if (_pointedArrow != 0 && wheel.Menu != null) wheel.Menu.HoveredIndex = -1;
        }

        /// <summary>After the open wheel's own input for the frame: page steps, then the pager's looks.</summary>
        internal static void AfterUpdateOpen(UIPropWheel wheel)
        {
            if (_failed) return;

            RadialMenu menu = wheel != null ? wheel.Menu : null;
            bool show = menu != null && wheel.IsVisible && PropWheel.DrawsPages && PropWheel.OfferedPageCount >= 2 &&
                        Ensure(wheel) && Arrange(menu);
            Show(show);
            if (!show)
            {
                _pointedArrow = 0;
                return;
            }

            int step = 0;
            if (PropWheel.IsOpen(wheel))
            {
                if (_pointedArrow != 0 && Clicked()) step = _pointedArrow;
                else if (KeyPressed(InputManager.ArrowLeftAction, Key.LeftArrow)) step = -1;
                else if (KeyPressed(InputManager.ArrowRightAction, Key.RightArrow)) step = 1;
                else step = ScrollStep();
            }
            if (step != 0) PropWheel.StepPage(step, wheel);

            PaintState(menu);
        }

        internal static void Hide() => Show(false);

        internal static void Failed(Exception ex)
        {
            if (_failed) return;
            _failed = true;
            Debug.LogWarning("[MaxPractice] Prop wheel page arrows disabled: " + ex.Message);
            try { RemovePager(); } catch { }
        }

        internal static void Dispose()
        {
            RemovePager();
            _failed = false;
            _arrowsWork = null;
            _nextScroll = 0f;
        }

        // ------------------------------------------------------------------
        // Input
        // ------------------------------------------------------------------

        private static bool Clicked() =>
            InputManager.ClickAction != null && InputManager.ClickAction.WasPressedThisFrame();

        /// <summary>The game's arrow action, or the arrow key itself if the action is not there or not bound.</summary>
        private static bool KeyPressed(InputAction action, Key key)
        {
            if (action != null && action.WasPressedThisFrame()) return true;
            Keyboard keyboard = Keyboard.current;
            return keyboard != null && keyboard[key].wasPressedThisFrame;
        }

        /// <summary>Wheel down is the next page, up the previous.</summary>
        private static int ScrollStep()
        {
            Mouse mouse = Mouse.current;
            if (mouse == null) return 0;

            float y = mouse.scroll.ReadValue().y;
            if (Mathf.Abs(y) < 0.01f || Time.unscaledTime < _nextScroll) return 0;

            _nextScroll = Time.unscaledTime + ScrollRepeat;
            return y < 0f ? 1 : -1;
        }

        private static bool ArrowsWork()
        {
            if (_arrowsWork == null)
                _arrowsWork = PropWheel.IsPatchedBy(typeof(UIPropWheel), "UpdateHoveredIndex", typeof(PropWheelPagerHoverPatch));
            return _arrowsWork.Value;
        }

        // ------------------------------------------------------------------
        // Elements
        // ------------------------------------------------------------------

        /// <summary>Build the pager in this wheel's view, or keep the one already there.</summary>
        private static bool Ensure(UIPropWheel wheel)
        {
            VisualElement view = wheel.View;
            if (view == null) return false;
            if (_pager != null && ReferenceEquals(_view, view) && _pager.parent == view) return true;

            // A different view: the UI was built again, for a new scene say.
            RemovePager();

            var pager = new VisualElement { name = PagerName, pickingMode = PickingMode.Ignore };
            pager.style.position = Position.Absolute;
            pager.style.left = 0f;
            pager.style.top = 0f;
            pager.style.right = 0f;
            pager.style.bottom = 0f;
            pager.style.display = DisplayStyle.None;

            _previous = new PagerArrow(-1);
            _next = new PagerArrow(1);
            pager.Add(_previous);
            pager.Add(_next);

            // Under the wheel: the page's name, then the dots.
            var footer = new VisualElement { pickingMode = PickingMode.Ignore };
            footer.style.position = Position.Absolute;
            footer.style.flexDirection = FlexDirection.Column;
            footer.style.alignItems = Align.Center;

            VisualElement slot = PropWheel.NewSlotShell();
            var title = new Label { name = PropWheel.NamePart, pickingMode = PickingMode.Ignore };
            PropWheel.Unplace(title);
            slot.Add(title);
            footer.Add(slot);

            var dots = new PageDots();
            footer.Add(dots);
            pager.Add(footer);

            view.Add(pager);

            _view = view;
            _pager = pager;
            _footer = footer;
            _title = title;
            _dots = dots;
            _menuRect = new Rect(float.NaN, float.NaN, float.NaN, float.NaN);
            _shown = false;
            return true;
        }

        /// <summary>Put the arrows either side of the wheel and the footer under it. False until it is laid out.</summary>
        private static bool Arrange(RadialMenu menu)
        {
            Rect world = menu.worldBound;
            if (float.IsNaN(world.width) || float.IsNaN(world.height) || world.width <= 0f || world.height <= 0f)
                return false;

            Rect m = _pager.WorldToLocal(world);
            if (float.IsNaN(m.x) || float.IsNaN(m.y)) return false;
            if (m == _menuRect) return true;
            _menuRect = m;

            float radius = Mathf.Min(m.width, m.height) * 0.5f;
            Vector2 centre = m.center;
            float size = Mathf.Clamp(radius * 0.26f, 24f, 64f);
            float gap = radius * 0.08f + 6f;

            Place(_previous, centre.x - radius - gap - size, centre.y - size * 0.5f, size);
            Place(_next, centre.x + radius + gap, centre.y - size * 0.5f, size);

            _footer.style.left = centre.x - radius;
            _footer.style.width = radius * 2f;
            _footer.style.top = centre.y + radius + gap * 0.5f;
            _dots.style.width = radius * 2f;
            return true;
        }

        private static void Place(VisualElement element, float left, float top, float size)
        {
            element.style.left = left;
            element.style.top = top;
            element.style.width = size;
            element.style.height = size;
        }

        private static void PaintState(RadialMenu menu)
        {
            int page = PropWheel.CurrentPage;
            string title = PropWheel.PageTitle(page);
            if (_title.text != title) _title.text = title;

            // The dots and arrows take the name's colour, as the stylesheet resolves it.
            Color ink = _title.resolvedStyle.color;
            if (ink.a <= 0f) ink = Color.white;

            int count = 0, current = 0;
            for (int i = 0; i < PropWheel.PageCount; i++)
            {
                if (!PropWheel.IsPageOffered(i)) continue;
                if (i == page) current = count;
                count++;
            }
            _dots.Set(count, current, ink);

            bool arrows = ArrowsWork();
            DisplayStyle arrowDisplay = arrows ? DisplayStyle.Flex : DisplayStyle.None;
            if (_previous.style.display != arrowDisplay) _previous.style.display = arrowDisplay;
            if (_next.style.display != arrowDisplay) _next.style.display = arrowDisplay;

            PropWheel.MenuColors(menu, out Color fill, out Color lit);
            Color onLit = Luminance(lit) > 0.6f ? new Color(0.08f, 0.08f, 0.08f, 1f) : Color.white;
            _previous.SetLook(_pointedArrow < 0, fill, lit, ink, onLit);
            _next.SetLook(_pointedArrow > 0, fill, lit, ink, onLit);

            // A slice's icon follows its name's colour, which changes as it is lit.
            WheelIconElement.RepaintAll(menu.contentContainer);
        }

        private static float Luminance(Color c) => 0.2126f * c.r + 0.7152f * c.g + 0.0722f * c.b;

        private static void Show(bool show)
        {
            if (_pager == null || _shown == show) return;
            _pager.style.display = show ? DisplayStyle.Flex : DisplayStyle.None;
            _shown = show;
        }

        private static void RemovePager()
        {
            if (_pager != null)
            {
                try { _pager.RemoveFromHierarchy(); } catch { }
            }

            _view = null;
            _pager = null;
            _previous = null;
            _next = null;
            _footer = null;
            _title = null;
            _dots = null;
            _shown = false;
            _pointedArrow = 0;
        }

        // ------------------------------------------------------------------
        // Drawing
        // ------------------------------------------------------------------

        /// <summary>A disc in the wheel's slice colour with a chevron on it.</summary>
        private sealed class PagerArrow : VisualElement
        {
            private readonly int _direction;
            private bool _lit;
            private Color _fill, _litFill, _ink, _litInk;

            public PagerArrow(int direction)
            {
                _direction = direction < 0 ? -1 : 1;
                name = direction < 0 ? "MaxPractice PreviousPage" : "MaxPractice NextPage";
                pickingMode = PickingMode.Ignore;
                style.position = Position.Absolute;
                generateVisualContent = Draw;
            }

            /// <summary>The pointer is on it: a disc a little bigger than the one drawn, so it is easy to land on.</summary>
            public bool Hit(Vector2 panelPoint)
            {
                Rect bound = worldBound;
                if (float.IsNaN(bound.width) || bound.width <= 0f) return false;
                float reach = Mathf.Max(bound.width, bound.height) * 0.5f * 1.3f;
                return (panelPoint - bound.center).sqrMagnitude <= reach * reach;
            }

            public void SetLook(bool lit, Color fill, Color litFill, Color ink, Color litInk)
            {
                if (lit == _lit && fill == _fill && litFill == _litFill && ink == _ink && litInk == _litInk) return;
                _lit = lit;
                _fill = fill;
                _litFill = litFill;
                _ink = ink;
                _litInk = litInk;
                MarkDirtyRepaint();
            }

            private void Draw(MeshGenerationContext context)
            {
                Rect box = contentRect;
                if (float.IsNaN(box.width) || box.width <= 1f || box.height <= 1f) return;

                Vector2 c = box.center;
                float r = Mathf.Min(box.width, box.height) * 0.5f;
                Painter2D painter = context.painter2D;

                painter.fillColor = _lit ? _litFill : _fill;
                painter.BeginPath();
                painter.Arc(c, r, new Angle(0f, AngleUnit.Degree), new Angle(360f, AngleUnit.Degree));
                painter.ClosePath();
                painter.Fill();

                float d = _direction;
                painter.strokeColor = _lit ? _litInk : _ink;
                painter.lineWidth = r * 0.17f;
                painter.lineCap = LineCap.Round;
                painter.lineJoin = LineJoin.Round;
                painter.BeginPath();
                painter.MoveTo(c + new Vector2(-d * 0.14f * r, -0.34f * r));
                painter.LineTo(c + new Vector2(d * 0.2f * r, 0f));
                painter.LineTo(c + new Vector2(-d * 0.14f * r, 0.34f * r));
                painter.Stroke();
            }
        }

        /// <summary>A dot for each page, the one showing filled in.</summary>
        private sealed class PageDots : VisualElement
        {
            private const float Spacing = 14f;
            private const float Radius = 3.5f;

            private int _count;
            private int _current;
            private Color _ink;

            public PageDots()
            {
                pickingMode = PickingMode.Ignore;
                style.height = 14f;
                style.marginTop = 4f;
                generateVisualContent = Draw;
            }

            public void Set(int count, int current, Color ink)
            {
                if (count == _count && current == _current && ink == _ink) return;
                _count = count;
                _current = current;
                _ink = ink;
                MarkDirtyRepaint();
            }

            private void Draw(MeshGenerationContext context)
            {
                Rect box = contentRect;
                if (_count < 2 || float.IsNaN(box.width) || box.width <= 1f) return;

                Painter2D painter = context.painter2D;
                float start = box.center.x - (_count - 1) * Spacing * 0.5f;
                for (int i = 0; i < _count; i++)
                {
                    bool current = i == _current;
                    painter.fillColor = new Color(_ink.r, _ink.g, _ink.b, _ink.a * (current ? 1f : 0.35f));
                    painter.BeginPath();
                    painter.Arc(new Vector2(start + i * Spacing, box.center.y), current ? Radius + 0.5f : Radius,
                        new Angle(0f, AngleUnit.Degree), new Angle(360f, AngleUnit.Degree));
                    painter.ClosePath();
                    painter.Fill();
                }
            }
        }
    }

    /// <summary>The pointer on a page arrow: nothing on the wheel is under it.</summary>
    [HarmonyLib.HarmonyPatch(typeof(UIPropWheel), "UpdateHoveredIndex")]
    internal static class PropWheelPagerHoverPatch
    {
        private static void Postfix(UIPropWheel __instance)
        {
            try { PropWheelPager.AfterUpdateHovered(__instance); }
            catch (Exception ex) { PropWheelPager.Failed(ex); }
        }
    }
}
