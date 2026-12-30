// PropWheelLayout.cs - Where the pictures and names go on a wheel page with practice slices on it.
//
// The game puts every slot at the same distance from the wheel's middle, its picture above its
// name. That works for a few wide slices. On a page of six or seven the pictures at the top have
// room to spare while the ones beside them hit the edge of their wedge, so keeping each inside its
// own wedge left every picture a different size.
//
// Here one size is worked out for the whole page: the biggest at which every slot's picture, name
// and label still sit inside their wedge with a little air round them. Each slot then goes where
// it has the most room. A page can hold any mix of slices, since players move them about, so each
// slot brings its picture's shape with it. Nothing about the wheel is assumed. Its radius, middle,
// gap and number of slices are read from it, and the widths of the names are measured, so other
// fonts, counts and screen sizes come out right too.
//
// Past seven slices or so it is the names that do not fit, not the pictures. Then a name may go on
// two lines where that leaves more room (at the top and bottom of the wheel, not at its sides), and
// all of them are written a little smaller if need be (see Writings).
//
// The space a slot keeps for its right-click prompt is given back. The prompt shows in place of
// the label under the name instead (see UpdatePrompts), and only while it has something to say.

using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using UnityEngine;
using UnityEngine.UIElements;
using ModelPreview = global::UI.ModelPreview;
using RadialMenu = global::UI.RadialMenu;

namespace MaxPractice
{
    internal static class PropWheelLayout
    {
        // Shares of the wheel's radius (300 points in the game's layout).
        private const float Air = 8f / 300f;
        private const float SmallestPicture = 0.16f, BiggestPicture = 0.5f;

        /// <summary>A round picture's corners are empty, so its name can come up a little under it.</summary>
        private const float Tuck = 0.05f;

        /// <summary>Room kept for the label whatever it says now, so a new word does not resize the page.</summary>
        private const float LabelRoom = 72f / 300f;

        /// <summary>Of a line of text's height, how much the letters take up.</summary>
        private const float Letters = 0.6f;

        /// <summary>One way to write the names of a page.</summary>
        private struct Writing
        {
            /// <summary>A name of two words may go on two lines, if that suits its wedge better.</summary>
            public bool MayWrap;

            /// <summary>Share of the size the game writes them at.</summary>
            public float Size;
        }

        /// <summary>The game's way first. The others only while the pictures come out smaller than <see cref="GoodPicture"/>.</summary>
        private static readonly Writing[] Writings =
        {
            new Writing { MayWrap = false, Size = 1f },
            new Writing { MayWrap = true, Size = 1f },
            new Writing { MayWrap = true, Size = 0.9f },
            new Writing { MayWrap = true, Size = 0.8f },
            new Writing { MayWrap = true, Size = 0.7f }   // the size of the labels, near enough
        };

        private const float GoodPicture = 0.3f;

        /// <summary>How much bigger the pictures have to come out for another writing to be worth it.</summary>
        private const float WorthIt = 1.1f;

        private static readonly FieldInfo GapField = AccessTools.Field(typeof(RadialMenu), "gap");

        internal sealed class Slot
        {
            public VisualElement Root;
            public ModelPreview Picture;
            public Label Name;
            public Label Label;
            public VisualElement Prompt;

            /// <summary>The longest name the slice can have.</summary>
            public string LongestName;

            /// <summary>The slice has something to say under its name.</summary>
            public bool HasLabel;

            /// <summary>The slice is one that can be right-clicked away.</summary>
            public bool HasPrompt;

            /// <summary>How many times as wide as tall the picture is.</summary>
            public float Aspect;

            /// <summary>What is in the picture keeps inside a circle.</summary>
            public bool Round;
        }

        /// <summary>
        /// A slot's text sizes and picture shape, and the two straight sides of its wedge as normals
        /// pointing in.
        /// </summary>
        private struct Wedge
        {
            /// <summary>The name's size on one line and on two, at the game's size, and then as it is written.</summary>
            public Vector2 OneLine, TwoLines, Name;

            /// <summary>Height of the written name's letters, from the top of the first line's to the bottom of the last's.</summary>
            public float NameLetters;

            public bool CanWrap => TwoLines.x < OneLine.x;

            public Vector2 Label;

            /// <summary>Width of what shows in place of the label while the slice is lit. 0: nothing does.</summary>
            public float Prompt;

            public float Aspect;
            public bool Round;
            public Vector2 SideA, SideB;
            public Vector2 Outwards;
        }

        private struct Page
        {
            public float Radius, Hub, HalfGap;
            public bool Sided;

            /// <summary>
            /// Keep the prompts inside their wedges too. Asked only when the slots are placed: a
            /// prompt shows on one slice at a time, which is no reason to make every picture smaller.
            /// </summary>
            public bool ForPrompts;
        }

        /// <summary>What a layout came out as, and the sizes it was worked out from.</summary>
        private sealed class Result
        {
            public float[] From;
            public float NameSize;
            public float Width;
            public Vector2[] Spots;

            /// <summary>Which names are on two lines.</summary>
            public bool[] Wrapped;
        }

        /// <summary>What has been done to a name's label so far.</summary>
        private sealed class Written
        {
            public bool Wrapped;
            public float Size = 1f;

            /// <summary>The font size the game gave it, once it has been given another.</summary>
            public float GameSize;
        }

        private static readonly ConditionalWeakTable<Label, Written> _written = new ConditionalWeakTable<Label, Written>();

        /// <summary>
        /// Sizes of names in the game's font size, by name and that size. Always measured at it,
        /// also when a name is written smaller now: letters do not shrink evenly, so a page worked
        /// out from smaller ones could come out different, and then different again.
        /// </summary>
        private static readonly Dictionary<KeyValuePair<string, float>, Vector2> _nameSizes = new Dictionary<KeyValuePair<string, float>, Vector2>();

        /// <summary>
        /// Layouts already worked out. Laying the wheel out sends every slot and name a geometry
        /// event, and opening it or stepping a page and back asks for the same one again.
        /// </summary>
        private static readonly List<Result> _results = new List<Result>();
        private const int MaxResults = 12;

        private static readonly List<Slot> _slots = new List<Slot>();
        private static readonly ConditionalWeakTable<VisualElement, object> _watched = new ConditionalWeakTable<VisualElement, object>();
        private static RadialMenu _menu;
        private static bool _broken;
        private static bool _arranging;

        /// <summary>The slots on the wheel now, all of them, in order.</summary>
        internal static void Track(RadialMenu menu, List<Slot> slots)
        {
            if (_broken) return;
            _menu = menu;
            _slots.Clear();
            _slots.AddRange(slots);

            foreach (Slot slot in _slots)
            {
                Prepare(slot);
                // The names have no size until the wheel has been laid out once, and change it when
                // their text does.
                Watch(slot.Root);
                Watch(slot.Name);
                Watch(slot.Prompt);
            }
            Watch(menu);
            Arrange();
        }

        /// <summary>A page the game lays out, or no wheel: leave the slots alone.</summary>
        internal static void Forget()
        {
            _slots.Clear();
            _menu = null;
        }

        private static void Watch(VisualElement element)
        {
            if (element == null || _watched.TryGetValue(element, out _)) return;
            _watched.Add(element, null);
            element.RegisterCallback<GeometryChangedEvent>(_ => Arrange());
        }

        private static void Prepare(Slot slot)
        {
            slot.Picture.style.flexGrow = 0f;
            slot.Picture.style.flexShrink = 0f;

            // The slot is as wide as the wider of the two, and has what is narrower on its left.
            slot.Picture.style.alignSelf = Align.Center;
            slot.Name.style.alignSelf = Align.Center;
            if (slot.Label != null) slot.Label.style.display = slot.HasLabel ? DisplayStyle.Flex : DisplayStyle.None;

            if (slot.Prompt == null) return;
            IStyle prompt = slot.Prompt.style;
            prompt.position = Position.Absolute;
            prompt.bottom = -3f;   // over the label's line, and a little taller than it
            prompt.left = Length.Percent(50f);
            prompt.translate = new Translate(Length.Percent(-50f), 0f);
            prompt.marginTop = 0f;
            prompt.flexWrap = Wrap.NoWrap;
            if (!slot.HasPrompt) prompt.display = DisplayStyle.None;
        }

        /// <summary>Show a lit slot's prompt where its label was. The stylesheet says when there is one.</summary>
        internal static void UpdatePrompts()
        {
            if (_broken) return;
            foreach (Slot slot in _slots)
            {
                if (slot.Label == null || !slot.HasPrompt) continue;
                bool prompting = slot.Root.ClassListContains("hovered") && slot.Root.ClassListContains("spawned");
                Visibility wanted = prompting ? Visibility.Hidden : Visibility.Visible;
                if (slot.Label.style.visibility != wanted) slot.Label.style.visibility = wanted;
            }
        }

        // ------------------------------------------------------------------
        // Arranging
        // ------------------------------------------------------------------

        private static void Arrange()
        {
            if (_broken || _arranging || _menu == null || _slots.Count == 0) return;
            _arranging = true;
            try { ArrangeNow(); }
            catch (System.Exception e) { GiveUp(e); }
            finally { _arranging = false; }
        }

        internal static void GiveUp(System.Exception e)
        {
            _broken = true;
            Debug.LogWarning("[MaxPractice] Prop wheel: could not lay the page out, so its slots stay where the game puts them: " + e.Message);
        }

        private static void ArrangeNow()
        {
            if (_menu.panel == null || _menu.Count != _slots.Count) return;

            // Laid-out sizes, before any scaling: the wheel may be growing or shrinking on screen.
            Rect box = _menu.layout;
            float radius = Mathf.Min(box.width, box.height) * 0.5f;
            if (float.IsNaN(radius) || radius < 60f) return;

            float gap = GapField?.GetValue(_menu) is float g ? g : 0f;
            var page = new Page
            {
                Radius = radius,
                Hub = radius * _menu.DeadZone + gap * 0.5f,
                HalfGap = gap * 0.5f,
                Sided = _slots.Count > 1
            };

            var wedges = new Wedge[_slots.Count];
            for (int i = 0; i < _slots.Count; i++)
            {
                Slot slot = _slots[i];

                // A new name has no place yet, and then not the game's font size either.
                if (slot.Root.panel == null || float.IsNaN(slot.Name.layout.width)) return;
                Vector2 name = MeasureName(slot.Name, slot.Name.text);
                if (name.x <= 0f || name.y <= 0f) return;   // no font yet
                float narrow = Mathf.Max(NarrowestOnTwoLines(slot.Name, slot.Name.text), NarrowestOnTwoLines(slot.Name, slot.LongestName));
                name.x = Mathf.Max(name.x, MeasureName(slot.Name, slot.LongestName).x);

                Vector2 label = Vector2.zero;
                if (slot.HasLabel && slot.Label != null)
                {
                    label = Measure(slot.Label, string.IsNullOrEmpty(slot.Label.text) ? "OFF" : slot.Label.text);
                    label.x = Mathf.Max(label.x, LabelRoom * radius);
                }

                float step = 360f / _slots.Count;
                wedges[i] = new Wedge
                {
                    OneLine = name,
                    TwoLines = narrow < name.x - 1f ? new Vector2(narrow, name.y * 2f) : name,
                    Label = label,
                    Prompt = label.y > 0f && slot.HasPrompt && slot.Prompt != null && slot.Prompt.layout.width > 0f ? slot.Prompt.layout.width : 0f,
                    Aspect = slot.Aspect,
                    Round = slot.Round,
                    SideA = Clock(i * step + 90f),
                    SideB = Clock((i + 1) * step - 90f),
                    Outwards = Clock((i + 0.5f) * step)
                };
            }

            Result result = Solve(page, wedges);
            for (int i = 0; i < _slots.Count; i++)
            {
                Write(_slots[i].Name, wedges[i], result.Wrapped[i], result.NameSize);
                Place(_slots[i], wedges[i], result.Spots[i], box, i, result.Width);
            }
        }

        /// <summary>The width a name needs when it may go onto a second line at any of its spaces.</summary>
        private static float NarrowestOnTwoLines(Label label, string name)
        {
            float narrowest = MeasureName(label, name).x;
            for (int at = name.IndexOf(' '); at >= 0; at = name.IndexOf(' ', at + 1))
                narrowest = Mathf.Min(narrowest, Mathf.Max(MeasureName(label, name.Substring(0, at)).x, MeasureName(label, name.Substring(at + 1)).x));
            return narrowest;
        }

        /// <summary>A name's size on one line in the game's font size, whatever size it is written in now.</summary>
        private static Vector2 MeasureName(Label label, string name)
        {
            Written now = _written.GetOrCreateValue(label);
            float size = now.Size;
            var key = new KeyValuePair<string, float>(name, size == 1f ? label.resolvedStyle.fontSize : now.GameSize);
            if (_nameSizes.TryGetValue(key, out Vector2 known)) return known;

            SetSize(label, now, 1f);
            Vector2 measured = Measure(label, name);
            SetSize(label, now, size);
            if (measured.x > 0f) _nameSizes[key] = measured;
            return measured;
        }

        private static void SetSize(Label label, Written now, float size)
        {
            if (now.Size == size) return;
            if (now.Size == 1f) now.GameSize = label.resolvedStyle.fontSize;
            now.Size = size;
            label.style.fontSize = now.GameSize * size;
        }

        private static void Write(Label label, Wedge wedge, bool wrapped, float size)
        {
            Written now = _written.GetOrCreateValue(label);
            SetSize(label, now, size);
            if (wrapped)
            {
                float width = Mathf.Ceil(wedge.TwoLines.x * size) + 1f;
                if (label.style.width != width) label.style.width = width;
            }
            if (now.Wrapped == wrapped) return;
            now.Wrapped = wrapped;
            label.style.whiteSpace = wrapped ? WhiteSpace.Normal : WhiteSpace.NoWrap;
            if (!wrapped) label.style.width = StyleKeyword.Auto;
        }

        private static Result Solve(Page page, Wedge[] wedges)
        {
            var from = new List<float> { page.Radius, page.Hub, page.HalfGap };
            foreach (Wedge wedge in wedges)
            {
                from.Add(wedge.Aspect);
                from.Add(wedge.Round ? 1f : 0f);
                from.Add(wedge.OneLine.x);
                from.Add(wedge.OneLine.y);
                from.Add(wedge.TwoLines.x);
                from.Add(wedge.Label.x);
                from.Add(wedge.Label.y);
                from.Add(wedge.Prompt);
            }

            foreach (Result known in _results)
                if (SameSizes(known.From, from)) return known;

            Writing best = Writings[Writings.Length - 1];
            float width = 0f;
            foreach (Writing writing in Writings)
            {
                float here = PictureWidth(page, wedges, writing, Mathf.Max(SmallestPicture * page.Radius, width * WorthIt));
                if (here > 0f)
                {
                    width = here;
                    best = writing;
                }
                if (width >= GoodPicture * page.Radius) break;
            }

            var result = new Result
            {
                From = from.ToArray(),
                Width = width > 0f ? width : SmallestPicture * page.Radius,   // 0: too many for any of them
                NameSize = best.Size,
                Spots = new Vector2[wedges.Length],
                Wrapped = new bool[wedges.Length]
            };
            int wrapped = 0;
            page.ForPrompts = true;
            for (int i = 0; i < wedges.Length; i++)
            {
                result.Spots[i] = BestSpot(page, wedges[i], best, result.Width, float.MaxValue, out _, out result.Wrapped[i]);
                if (result.Wrapped[i]) wrapped++;
            }

            if (_results.Count >= MaxResults) _results.RemoveAt(0);
            _results.Add(result);
            Debug.Log($"[MaxPractice] Prop wheel layout: {wedges.Length} slices, wheel radius {page.Radius:0}, pictures {result.Width:0} wide, names at {best.Size * 100f:0}%, {wrapped} on two lines.");
            return result;
        }

        private static bool SameSizes(float[] a, List<float> b)
        {
            if (a.Length != b.Count) return false;
            for (int i = 0; i < a.Length; i++)
                if (Mathf.Abs(a[i] - b[i]) > 0.002f * Mathf.Max(1f, Mathf.Abs(a[i]))) return false;
            return true;
        }

        /// <summary>The widest picture that <see cref="Fits"/>, looking from <paramref name="least"/> up. 0 if that is too wide already.</summary>
        private static float PictureWidth(Page page, Wedge[] wedges, Writing writing, float least)
        {
            if (!Fits(page, wedges, writing, least)) return 0f;

            float low = least, high = BiggestPicture * page.Radius;
            while (high - low > 0.5f)
            {
                float width = (low + high) * 0.5f;
                if (Fits(page, wedges, writing, width)) low = width;
                else high = width;
            }
            return Mathf.Floor(low);
        }

        /// <summary>With pictures this wide every slot sits inside its wedge with <see cref="Air"/> to spare.</summary>
        private static bool Fits(Page page, Wedge[] wedges, Writing writing, float width)
        {
            float air = Air * page.Radius;
            foreach (Wedge wedge in wedges)
            {
                BestSpot(page, wedge, writing, width, air, out float room, out _);
                if (room < air) return false;
            }
            return true;
        }

        private static void Place(Slot slot, Wedge wedge, Vector2 spot, Rect box, int index, float width)
        {
            IStyle picture = slot.Picture.style;
            float height = Mathf.Round(width / slot.Aspect);
            Set(slot.Picture, width, height);
            picture.marginBottom = slot.Round ? -Tuck * height : 0f;
            WheelNumber.Fit(slot.Picture, width);

            // A label with nothing to say keeps its line, so the slot does not move when it has.
            if (slot.HasLabel && slot.Label != null) slot.Label.style.minHeight = wedge.Label.y;

            // RadialMenu.Arrange has put the slot's middle at its own spot, through left and top.
            // Margins move it from there and are left alone if it does so again.
            float reach = Mathf.Min(box.width, box.height) * 0.5f * (_menu.DeadZone + 1f) * 0.5f;
            Vector2 from = Clock((index + 0.5f) * 360f / _slots.Count) * reach;
            slot.Root.style.marginLeft = Mathf.Round(spot.x - from.x);
            slot.Root.style.marginTop = Mathf.Round(spot.y - from.y);
        }

        private static void Set(VisualElement element, float width, float height)
        {
            if (element.style.width != width) element.style.width = width;
            if (element.style.height != height) element.style.height = height;
        }

        private static Vector2 Measure(Label label, string text) =>
            string.IsNullOrEmpty(text)
                ? Vector2.zero
                : label.MeasureTextSize(text, 0f, VisualElement.MeasureMode.Undefined, 0f, VisualElement.MeasureMode.Undefined);

        // ------------------------------------------------------------------
        // Fitting: points from the wheel's middle, y down
        // ------------------------------------------------------------------

        /// <summary>The spot with the most room for a slot, its name on one line or on two, whichever leaves more.</summary>
        private static Vector2 BestSpot(Page page, Wedge wedge, Writing writing, float width, float enough, out float room, out bool wrapped)
        {
            wrapped = false;
            SetName(ref wedge, false, writing.Size);
            Vector2 spot = BestSpot(page, wedge, width, enough, out room);
            if (!writing.MayWrap || !wedge.CanWrap || room >= enough) return spot;

            SetName(ref wedge, true, writing.Size);
            Vector2 onTwoLines = BestSpot(page, wedge, width, enough, out float roomOnTwoLines);
            if (roomOnTwoLines <= room) return spot;
            wrapped = true;
            room = roomOnTwoLines;
            return onTwoLines;
        }

        private static void SetName(ref Wedge wedge, bool wrapped, float size)
        {
            wedge.Name = (wrapped ? wedge.TwoLines : wedge.OneLine) * size;
            wedge.NameLetters = wedge.Name.y - wedge.OneLine.y * size * (1f - Letters);
        }

        /// <summary>
        /// The spot for a slot's middle where it has the most room: a coarse look over the wedge,
        /// then smaller and smaller steps from the best of it. Stops at the first spot with
        /// <paramref name="enough"/>.
        /// </summary>
        private static Vector2 BestSpot(Page page, Wedge wedge, float width, float enough, out float room)
        {
            Vector2 along = wedge.Outwards, across = new Vector2(-along.y, along.x);
            Vector2 best = along * page.Radius * 0.625f;
            room = Room(page, wedge, best, width);

            for (float r = 0.35f; r < 0.96f && room < enough; r += 0.06f)
            {
                for (float a = -0.3f; a < 0.31f && room < enough; a += 0.06f)
                {
                    Vector2 spot = (along * r + across * a) * page.Radius;
                    float here = Room(page, wedge, spot, width);
                    if (here > room) { room = here; best = spot; }
                }
            }

            for (float step = 0.05f * page.Radius; step > 0.4f && room < enough; step *= 0.5f)
            {
                for (int tries = 0; tries < 10; tries++)
                {
                    bool moved = false;
                    for (int d = 0; d < 8 && room < enough; d++)
                    {
                        Vector2 spot = best + Clock(d * 45f) * step;
                        float here = Room(page, wedge, spot, width);
                        if (here > room + 0.001f) { room = here; best = spot; moved = true; }
                    }
                    if (!moved) break;
                }
            }
            return best;
        }

        /// <summary>
        /// How far a slot with its middle at <paramref name="middle"/> stays from every edge of its
        /// wedge: the picture, then the letters of its name and label. Below 0 it sticks out.
        /// </summary>
        private static float Room(Page page, Wedge wedge, Vector2 middle, float width)
        {
            float height = width / wedge.Aspect;
            float tuck = wedge.Round ? Tuck * height : 0f;
            float top = middle.y - (height - tuck + wedge.Name.y + wedge.Label.y) * 0.5f;

            var picture = new Vector2(middle.x, top + height * 0.5f);
            float room = wedge.Round
                ? RoomAt(page, wedge, picture) - width * 0.5f
                : RoomRound(page, wedge, picture, width, height);

            float y = top + height - tuck;
            room = Mathf.Min(room, RoomRound(page, wedge, new Vector2(middle.x, y + wedge.Name.y * 0.5f), wedge.Name.x, wedge.NameLetters));
            if (wedge.Label.y <= 0f) return room;

            var label = new Vector2(middle.x, y + wedge.Name.y + wedge.Label.y * 0.5f);
            room = Mathf.Min(room, RoomRound(page, wedge, label, wedge.Label.x, wedge.Label.y * Letters));
            if (!page.ForPrompts || wedge.Prompt <= wedge.Label.x) return room;

            // Shown for a moment only, so it can do with less air.
            return Mathf.Min(room, RoomRound(page, wedge, label, wedge.Prompt, wedge.Label.y * Letters) + Air * page.Radius * 0.5f);
        }

        /// <summary>The least room at the corners of a box and the middles of its sides.</summary>
        private static float RoomRound(Page page, Wedge wedge, Vector2 centre, float width, float height)
        {
            float room = float.MaxValue;
            for (int x = -1; x <= 1; x++)
            {
                for (int y = -1; y <= 1; y++)
                {
                    if (x == 0 && y == 0) continue;
                    room = Mathf.Min(room, RoomAt(page, wedge, centre + new Vector2(x * width * 0.5f, y * height * 0.5f)));
                }
            }
            return room;
        }

        /// <summary>From a point to the nearest edge of the wedge: the rim, the middle or a side.</summary>
        private static float RoomAt(Page page, Wedge wedge, Vector2 point)
        {
            float distance = point.magnitude;
            float room = Mathf.Min(page.Radius - distance, distance - page.Hub);
            if (!page.Sided) return room;
            room = Mathf.Min(room, Vector2.Dot(point, wedge.SideA) - page.HalfGap);
            return Mathf.Min(room, Vector2.Dot(point, wedge.SideB) - page.HalfGap);
        }

        /// <summary>Clock degrees, as the wheel lays its slices out: 0 straight up, clockwise.</summary>
        private static Vector2 Clock(float degrees)
        {
            float angle = degrees * Mathf.Deg2Rad;
            return new Vector2(Mathf.Sin(angle), -Mathf.Cos(angle));
        }
    }
}
