// MaxPracticeUI.Wheel.cs - The F3 menu's Prop Wheel tab.
//
// Everything the prop wheel can hold, as a row under the page it is on, in wheel order. Dragging a
// row moves it, on its own page or to another; 1, 2 and 3 send it to a page; HIDE takes it off the
// wheel and keeps its place. Every change is saved as it is made (PropWheelPlan), and the wheel
// has it the next time it opens.
//
// A row carries the very picture its slice has on the wheel. Those can only be made while the
// wheel can be drawn (PropWheel.CanMakePictures), and the first time one is asked for its models
// have to be built, so they are made one a frame once the tab is open.

using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UIElements;
using UITK = UnityEngine.UIElements;

namespace MaxPractice
{
    public partial class MaxPracticeUI
    {
        private const float PictureHeight = 44f, PictureRoom = 72f;
        private const float PageButton = 32f, PageButtonGap = 4f;
        private const float PageButtons = PropWheel.PageCount * PageButton + (PropWheel.PageCount - 1) * PageButtonGap;

        /// <summary>While dragging: this close to the end of the list it scrolls, this many points a second.</summary>
        private const float ScrollZone = 40f, ScrollSpeed = 700f;

        private sealed class WheelRow
        {
            public PropWheelPlan.Item Item;
            public UITK.VisualElement Root;

            // Dimmed while it is hidden from the wheel.
            public UITK.VisualElement Picture;
            public UITK.VisualElement Words;

            public readonly UITK.Button[] Pages = new UITK.Button[PropWheel.PageCount];
            public readonly Face[] PageFaces = new Face[PropWheel.PageCount];
            public UITK.Button Show;
            public SearchTarget Target;
        }

        private UITK.ScrollView _wheelBody;
        private readonly List<WheelRow> _wheelRows = new List<WheelRow>();
        private readonly Queue<WheelRow> _picturesToMake = new Queue<WheelRow>();
        private readonly UITK.VisualElement[] _wheelSections = new UITK.VisualElement[PropWheel.PageCount];

        /// <summary>One line in each page's section, shown when the wheel has nothing to put on it.</summary>
        private readonly UITK.VisualElement[] _wheelEmpty = new UITK.VisualElement[PropWheel.PageCount];

        private void BuildWheelBody()
        {
            ForgetWheelRows();
            _wheelBody.Clear();

            AddBodyChrome(_wheelBody, Note(
                "Drag a row to move it. 1, 2 and 3 send it to that page, and HIDE takes it off the wheel. " +
                "Changes save as you make them, and nobody else's wheel changes. Hold Use during warmup to open the wheel."));

            for (int page = 0; page < PropWheel.PageCount; page++)
            {
                var section = SearchableSection(_wheelBody, (page + 1) + ". " + PropWheel.PageTitle(page));
                var caption = MakeText("PAGE", Glass.Small, Glass.Muted);
                caption.style.width = PageButtons;
                AddCaptions(section, 1f, caption, Spacer(Gap + RowButton));
                _wheelSections[page] = section;

                _wheelEmpty[page] = SectionFootnote("Nothing to show here, so the wheel skips this page.");
                section.Add(_wheelEmpty[page]);
            }

            bool pictures = PropWheel.CanMakePictures;
            foreach (PropWheelPlan.Item item in PropWheelPlan.Items)
                if (PropWheel.Knows(item)) _wheelRows.Add(MakeWheelRow(item, pictures));

            RefreshWheelRows();
        }

        private void ForgetWheelRows()
        {
            _dragged = null;
            _wheelRows.Clear();
            _picturesToMake.Clear();
        }

        private WheelRow MakeWheelRow(PropWheelPlan.Item item, bool picture)
        {
            string name = PropWheel.NameOf(item), note = PropWheel.NoteOf(item);
            var made = new WheelRow { Item = item, Root = NewRow() };
            UITK.VisualElement row = made.Root;
            row.style.minHeight = 56;
            row.style.paddingTop = row.style.paddingBottom = 4f;
            row.RegisterCallback<UITK.PointerEnterEvent>(_ => { if (_dragged == null) row.style.backgroundColor = FilmLifted; });
            row.RegisterCallback<UITK.PointerLeaveEvent>(_ => { if (_dragged != made) row.style.backgroundColor = Glass.Film; });
            row.RegisterCallback<UITK.PointerDownEvent>(e => StartDrag(made, e));
            row.Add(MakeGrip());

            made.Picture = new UITK.VisualElement { pickingMode = UITK.PickingMode.Ignore };
            made.Picture.style.width = PictureRoom;
            made.Picture.style.height = PictureHeight;
            made.Picture.style.flexShrink = 0f;
            made.Picture.style.marginRight = 12f;
            made.Picture.style.alignItems = UITK.Align.Center;
            row.Add(made.Picture);
            if (picture) _picturesToMake.Enqueue(made);
            else made.Picture.style.display = UITK.DisplayStyle.None;

            made.Words = new UITK.VisualElement { pickingMode = UITK.PickingMode.Ignore };
            TakeShare(made.Words, 1f);
            made.Words.Add(MakeText(name, Glass.Small, Glass.Text));
            var detail = MakeText(note, Glass.Small, Glass.Muted);
            detail.style.whiteSpace = UITK.WhiteSpace.Normal;
            made.Words.Add(detail);
            row.Add(made.Words);

            var pages = new UITK.VisualElement();
            pages.style.flexDirection = UITK.FlexDirection.Row;
            pages.style.flexShrink = 0f;
            row.Add(pages);
            for (int i = 0; i < PropWheel.PageCount; i++)
            {
                int page = i;
                UITK.Button button = MakeRowButton((page + 1).ToString(), PageButton, () => made.Item.Page == page, out made.PageFaces[page]);
                button.style.marginLeft = page > 0 ? PageButtonGap : 0f;
                button.clicked += () =>
                {
                    if (made.Item.Page == page) return;
                    PropWheelPlan.Place(made.Item, page, null);
                    RefreshWheelRows();
                };
                made.Pages[page] = button;
                pages.Add(button);
            }

            made.Show = MakeRowButton("HIDE", RowButton, null, out _);
            made.Show.clicked += () =>
            {
                PropWheelPlan.SetHidden(made.Item, !made.Item.Hidden);
                RefreshWheelRows();
            };
            row.Add(made.Show);

            made.Target = MarkSearchable(row, _wheelSections[item.Page], name, note);
            return made;
        }

        /// <summary>The three bars that say a row can be dragged.</summary>
        private static UITK.VisualElement MakeGrip()
        {
            var grip = new UITK.VisualElement { pickingMode = UITK.PickingMode.Ignore };
            grip.style.flexShrink = 0f;
            grip.style.marginRight = 12f;
            for (int i = 0; i < 3; i++)
            {
                var bar = new UITK.VisualElement { pickingMode = UITK.PickingMode.Ignore };
                bar.style.width = 14f;
                bar.style.height = 2f;
                bar.style.marginTop = i > 0 ? 3f : 0f;
                bar.style.backgroundColor = Glass.Muted;
                grip.Add(bar);
            }
            return grip;
        }

        /// <summary>Put every row where the plan has it, and bring its buttons up to date.</summary>
        private void RefreshWheelRows()
        {
            for (int page = 0; page < PropWheel.PageCount; page++)
            {
                UITK.VisualElement section = _wheelSections[page];
                int at = 1, shown = 0;   // after the title
                foreach (PropWheelPlan.Item item in PropWheelPlan.Items)
                {
                    WheelRow row = item.Page == page ? _wheelRows.Find(r => r.Item == item) : null;
                    if (row == null) continue;
                    if (section.IndexOf(row.Root) != at) section.Insert(at, row.Root);
                    row.Target.Section = section;
                    at++;
                    if (!item.Hidden) shown++;
                }
                _wheelEmpty[page].style.display = shown > 0 ? UITK.DisplayStyle.None : UITK.DisplayStyle.Flex;
            }

            foreach (WheelRow row in _wheelRows)
            {
                bool hidden = row.Item.Hidden;
                row.Picture.style.opacity = row.Words.style.opacity = hidden ? Off : 1f;
                row.Show.text = hidden ? "SHOW" : "HIDE";
                SetOn(row.Show, !hidden || PropWheelPlan.HasRoom(row.Item.Page));
                for (int page = 0; page < PropWheel.PageCount; page++)
                {
                    SetOn(row.Pages[page], PropWheelPlan.CanBeOn(row.Item, page));
                    row.PageFaces[page].Paint();
                }
            }
        }

        private void ResetWheel()
        {
            CancelDrag();
            PropWheelPlan.Reset();
            foreach (WheelRow row in _wheelRows)
            {
                string key = row.Item.Key;
                foreach (PropWheelPlan.Item item in PropWheelPlan.Items)
                    if (item.Key == key) row.Item = item;
            }
            RefreshWheelRows();
        }

        /// <summary>Every frame with the menu open.</summary>
        private void UpdateWheelTab()
        {
            if (_activeTab != UiTab.Wheel) return;

            if (_picturesToMake.Count > 0)
            {
                WheelRow row = _picturesToMake.Dequeue();
                try
                {
                    UITK.VisualElement picture = PropWheel.MakePicture(row.Item, PictureHeight);
                    if (picture != null) row.Picture.Add(picture);
                }
                catch (Exception e)
                {
                    _picturesToMake.Clear();
                    Debug.LogWarning("[MaxPractice] The Prop Wheel tab goes without some of its pictures: " + e.Message);
                }
            }

            if (_dragged != null) ScrollWhileDragging();
        }

        // ------------------------------------------------------------------
        // Dragging
        // ------------------------------------------------------------------

        // The row itself moves through the list as the pointer does, and the plan is only told where
        // it ended up. The list holds the pointer, not the row: a row loses it when it changes section.

        private WheelRow _dragged;
        private int _dragPointer;
        private float _dragY;

        private void StartDrag(WheelRow row, UITK.PointerDownEvent e)
        {
            if (e.button != 0 || _dragged != null) return;
            _dragged = row;
            _dragPointer = e.pointerId;
            _dragY = e.position.y;
            row.Root.style.backgroundColor = Glass.RedFilm;

            _wheelBody.RegisterCallback<UITK.PointerMoveEvent>(OnDragMove);
            _wheelBody.RegisterCallback<UITK.PointerUpEvent>(OnDragUp);
            _wheelBody.RegisterCallback<UITK.PointerCaptureOutEvent>(OnDragLost);
            _wheelBody.CapturePointer(_dragPointer);
            e.StopPropagation();
        }

        private void OnDragMove(UITK.PointerMoveEvent e)
        {
            if (_dragged == null || e.pointerId != _dragPointer) return;
            _dragY = e.position.y;
            MoveDragged();
        }

        private void OnDragUp(UITK.PointerUpEvent e)
        {
            if (_dragged == null || e.pointerId != _dragPointer) return;
            WheelRow row = StopDrag();

            // In front of whichever row it was left above.
            int page = Array.IndexOf(_wheelSections, row.Root.parent);
            PropWheelPlan.Item before = null;
            for (int i = row.Root.parent.IndexOf(row.Root) + 1; i < row.Root.parent.childCount && before == null; i++)
                before = RowOf(row.Root.parent[i])?.Item;

            if (page != row.Item.Page || before != NextOnPage(row.Item)) PropWheelPlan.Place(row.Item, page, before);
            RefreshWheelRows();
        }

        /// <summary>Something took the pointer away: the game lost the focus, say.</summary>
        private void OnDragLost(UITK.PointerCaptureOutEvent e) => CancelDrag();

        /// <summary>Put a row being dragged back where it was.</summary>
        private void CancelDrag()
        {
            if (_dragged == null) return;
            StopDrag();
            RefreshWheelRows();
        }

        private WheelRow StopDrag()
        {
            WheelRow row = _dragged;
            _dragged = null;
            row.Root.style.backgroundColor = Glass.Film;

            _wheelBody.UnregisterCallback<UITK.PointerMoveEvent>(OnDragMove);
            _wheelBody.UnregisterCallback<UITK.PointerUpEvent>(OnDragUp);
            _wheelBody.UnregisterCallback<UITK.PointerCaptureOutEvent>(OnDragLost);
            if (_wheelBody.HasPointerCapture(_dragPointer)) _wheelBody.ReleasePointer(_dragPointer);
            return row;
        }

        /// <summary>
        /// Move the dragged row to where the pointer is: into the section it is over, in front of the
        /// first row whose middle is below it.
        /// </summary>
        private void MoveDragged()
        {
            UITK.VisualElement row = _dragged.Root;
            UITK.VisualElement section = row.parent;
            foreach (UITK.VisualElement candidate in _wheelSections)
            {
                Rect box = candidate.worldBound;
                if (_dragY >= box.yMin && _dragY <= box.yMax) section = candidate;
            }
            if (!PropWheelPlan.CanBeOn(_dragged.Item, Array.IndexOf(_wheelSections, section))) return;

            int last = 0;   // the title
            for (int i = 1; i < section.childCount; i++)
            {
                WheelRow other = RowOf(section[i]);
                if (other == null || other == _dragged) continue;
                if (other.Root.resolvedStyle.display != UITK.DisplayStyle.None && other.Root.worldBound.center.y > _dragY) break;
                last = i;
            }

            // Right behind that one, which is one place up once the row has left this section.
            int here = section.IndexOf(row);
            int at = here >= 0 && here <= last ? last : last + 1;
            if (at != here) section.Insert(at, row);
        }

        private void ScrollWhileDragging()
        {
            Rect view = _wheelBody.contentViewport.worldBound;
            float way = _dragY < view.yMin + ScrollZone ? -1f : _dragY > view.yMax - ScrollZone ? 1f : 0f;
            if (way == 0f) return;

            _wheelBody.scrollOffset += new Vector2(0f, way * ScrollSpeed * Time.unscaledDeltaTime);
            MoveDragged();
        }

        private WheelRow RowOf(UITK.VisualElement root) => _wheelRows.Find(row => row.Root == root);

        /// <summary>The next one on the item's page that has a row.</summary>
        private PropWheelPlan.Item NextOnPage(PropWheelPlan.Item item)
        {
            bool past = false;
            foreach (PropWheelPlan.Item other in PropWheelPlan.Items)
            {
                if (past && other.Page == item.Page && PropWheel.Knows(other)) return other;
                past |= other == item;
            }
            return null;
        }
    }
}
