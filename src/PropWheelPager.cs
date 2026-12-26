// PropWheelPager.cs - Steps the prop wheel through its pages (see PropWheel).
//
// While the wheel is open and has more than one page:
//
//   * an arrow sits either side of it, on a square pane of the game's glass (Glass). Pointing
//     at one lights it the colour of a lit slice, and nothing on the wheel is picked while it
//     is lit, so clicking it, or letting go of Use over it, never picks a slice. Clicking it
//     steps a page.
//   * the page's name and a dot for each page sit under it, on a pane of their own.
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

        private const float PlateWidth = 240f, DotSize = 8f, DotGap = 4f;

        /// <summary>Kept free under the plate, however little screen there is.</summary>
        private const float PlateMargin = 4f;

        private static VisualElement _view;
        private static VisualElement _pager;
        private static PagerArrow _previous;
        private static PagerArrow _next;
        private static VisualElement _plate;
        private static float _plateTop;
        private static Label _title;
        private static VisualElement _dots;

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

            // Under the wheel: the page's name, then a dot for each page.
            var plate = new VisualElement { pickingMode = PickingMode.Ignore };
            Glass.Make(plate);
            plate.style.position = Position.Absolute;
            plate.style.translate = new Translate(Length.Percent(-50f), 0f);
            plate.style.flexDirection = FlexDirection.Column;
            plate.style.alignItems = Align.Center;
            plate.style.minWidth = PlateWidth;   // so it stays put from page to page
            plate.style.paddingLeft = plate.style.paddingRight = 16f;
            plate.style.paddingTop = 4f;
            plate.style.paddingBottom = 10f;
            plate.RegisterCallback<GeometryChangedEvent>(_ => PlacePlate());

            var title = new Label { pickingMode = PickingMode.Ignore };
            title.style.fontSize = Glass.Body;
            title.style.color = Glass.Text;
            title.style.unityTextAlign = TextAnchor.MiddleCenter;
            title.style.whiteSpace = WhiteSpace.NoWrap;
            title.style.paddingLeft = title.style.paddingRight = title.style.paddingTop = title.style.paddingBottom = 0f;
            title.style.marginLeft = title.style.marginRight = title.style.marginTop = title.style.marginBottom = 0f;
            plate.Add(title);

            var dots = new VisualElement { pickingMode = PickingMode.Ignore };
            dots.style.flexDirection = FlexDirection.Row;
            dots.style.marginTop = 4f;
            plate.Add(dots);
            pager.Add(plate);

            view.Add(pager);

            _view = view;
            _pager = pager;
            _plate = plate;
            _title = title;
            _dots = dots;
            _menuRect = new Rect(float.NaN, float.NaN, float.NaN, float.NaN);
            _shown = false;
            return true;
        }

        /// <summary>Put the arrows either side of the wheel and the page's name under it. False until it is laid out.</summary>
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
            float size = Mathf.Round(Mathf.Clamp(radius * 0.187f, 32f, 56f));
            float gap = Mathf.Round(radius * 0.1f);

            Place(_previous, centre.x - radius - gap - size, centre.y - size * 0.5f, size);
            Place(_next, centre.x + radius + gap, centre.y - size * 0.5f, size);

            _plate.style.left = centre.x;
            _plateTop = centre.y + radius + gap;
            PlacePlate();
            return true;
        }

        /// <summary>A little under the wheel. At the biggest UI scale there is no room for that, and it moves up against it.</summary>
        private static void PlacePlate()
        {
            if (_plate == null) return;
            float lowest = _pager.layout.height - _plate.layout.height - PlateMargin;
            _plate.style.top = lowest > 0f ? Mathf.Min(_plateTop, lowest) : _plateTop;   // no sizes before the first layout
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

            int count = 0, current = 0;
            for (int i = 0; i < PropWheel.PageCount; i++)
            {
                if (!PropWheel.IsPageOffered(i)) continue;
                if (i == page) current = count;
                count++;
            }
            PaintDots(count, current);

            DisplayStyle arrows = ArrowsWork() ? DisplayStyle.Flex : DisplayStyle.None;
            if (_previous.style.display != arrows) _previous.style.display = arrows;
            if (_next.style.display != arrows) _next.style.display = arrows;

            PropWheel.MenuColors(menu, out _, out Color lit);
            _previous.SetLit(_pointedArrow < 0, lit);
            _next.SetLit(_pointedArrow > 0, lit);

            // A slice's icon follows its name's colour, which changes as it is lit.
            WheelIconElement.RepaintAll(menu.contentContainer);
        }

        /// <summary>A dot for each page, the one showing white: the game's own step dots.</summary>
        private static void PaintDots(int count, int current)
        {
            while (_dots.childCount > count) _dots.RemoveAt(_dots.childCount - 1);
            while (_dots.childCount < count)
            {
                var dot = new VisualElement { pickingMode = PickingMode.Ignore };
                IStyle style = dot.style;
                style.width = style.height = DotSize;
                style.marginLeft = _dots.childCount > 0 ? DotGap : 0f;
                style.borderTopLeftRadius = style.borderTopRightRadius = DotSize * 0.5f;
                style.borderBottomLeftRadius = style.borderBottomRightRadius = DotSize * 0.5f;
                _dots.Add(dot);
            }

            for (int i = 0; i < count; i++)
            {
                Color wanted = i == current ? Color.white : new Color(1f, 1f, 1f, 0.25f);
                if (_dots[i].style.backgroundColor != wanted) _dots[i].style.backgroundColor = wanted;
            }
        }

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
            _plate = null;
            _title = null;
            _dots = null;
            _shown = false;
            _pointedArrow = 0;
        }

        // ------------------------------------------------------------------
        // Drawing
        // ------------------------------------------------------------------

        /// <summary>A square pane of glass with a chevron on it.</summary>
        private sealed class PagerArrow : VisualElement
        {
            private readonly VisualElement _tint;
            private bool _lit;

            public PagerArrow(int direction)
            {
                name = direction < 0 ? "MaxPractice PreviousPage" : "MaxPractice NextPage";
                pickingMode = PickingMode.Ignore;
                style.position = Position.Absolute;
                _tint = Glass.Make(this, false);
                Add(new Chevron(direction < 0 ? -1f : 1f));
            }

            /// <summary>The pointer is on it, or close: easy to land on without looking.</summary>
            public bool Hit(Vector2 panelPoint)
            {
                Rect bound = worldBound;
                if (float.IsNaN(bound.width) || bound.width <= 0f) return false;
                float spare = bound.width * 0.15f;
                bound.xMin -= spare;
                bound.xMax += spare;
                bound.yMin -= spare;
                bound.yMax += spare;
                return bound.Contains(panelPoint);
            }

            public void SetLit(bool lit, Color color)
            {
                if (lit == _lit) return;
                _lit = lit;
                if (lit) _tint.style.backgroundColor = color;
                else _tint.style.backgroundColor = StyleKeyword.Null;
            }
        }

        private sealed class Chevron : VisualElement
        {
            private readonly float _direction;

            public Chevron(float direction)
            {
                _direction = direction;
                pickingMode = PickingMode.Ignore;
                style.position = Position.Absolute;
                style.left = style.right = style.top = style.bottom = 0f;
                generateVisualContent = Draw;
            }

            private void Draw(MeshGenerationContext context)
            {
                Rect box = contentRect;
                if (float.IsNaN(box.width) || box.width <= 1f || box.height <= 1f) return;

                Vector2 c = box.center;
                float size = Mathf.Min(box.width, box.height);
                Painter2D painter = context.painter2D;
                painter.strokeColor = Color.white;
                painter.lineWidth = size * 0.055f;
                painter.lineCap = LineCap.Butt;
                painter.lineJoin = LineJoin.Miter;
                painter.BeginPath();
                painter.MoveTo(c + new Vector2(-_direction * 0.075f, -0.145f) * size);
                painter.LineTo(c + new Vector2(_direction * 0.07f, 0f) * size);
                painter.LineTo(c + new Vector2(-_direction * 0.075f, 0.145f) * size);
                painter.Stroke();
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
