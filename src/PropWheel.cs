// PropWheel.cs - MaxPractice's practice features as slices on the game's prop wheel.
//
// The game's prop wheel (UIPropWheel - hold Use) offers the props in PropCatalog's
// player-spawnable list: its cone and its puck shooter. This turns it into a wheel of pages,
// stepped through with the arrows beside it, the arrow keys or the mouse wheel
// (PropWheelPager):
//
//   1. Props - the game's two, then the passer, a line of frozen cones, a minefield and a
//      mini net. The game's two stay exactly as they were.
//   2. Goalies & Traffic - an AI goalie for each net, traffic, recording traffic, save
//      practice and tip practice.
//   3. Rinks & Teleports - the arena's rink and the practice sheets, an empty sheet, and
//      jumps to centre ice or to either net.
//
// How:
//
//   * Each practice slice is a stand-in Prop: a hidden object carrying a Prop component
//     (what the wheel keys its slots on, names and counts) and a model built from the game's
//     own meshes (what the slot's preview draws): its props on the first page, its players,
//     sticks, pucks, nets and rink on the others (PropWheelModels). A slice whose model
//     cannot be built draws a flat icon in place of the preview (PropWheelIcons). A stand-in
//     is never spawned and has no NetworkObject, and its PropType is a value the game does
//     not use. Every slot's picture is kept to a circle inside its wedge (PropWheelFit).
//
//   * The wheel draws whichever page is showing, not PropCatalog's list. Prefixes on the
//     wheel's Render and GetHoveredProp hand it the page: Render reconciles its slots against
//     the page, and GetHoveredProp reads the pick off the same list. The game's own list is
//     never touched, so nothing else that reads it - the server's prop spawner included,
//     even on a host - ever meets a stand-in. Pages past the first show only while the
//     server offers them (see PropWheelNetwork: warmup, MaxPractice on the server, the
//     feature switched on); with nothing offered the wheel is the game's own.
//
//   * Picking a slice raises OwnPropSpawnRequested with its type, which the local Player
//     would forward to the server as a game prop request. A prefix catches our types there
//     and sends the practice command instead, through the same chat request the F3 menu's
//     buttons use. At its limit a prop command takes the oldest set away to make room, as
//     the game does for its own props.
//
//   * Right-click on a slice, the wheel's "clear this kind", raises OwnPropKindDespawnRequested.
//     For our types that becomes a removal request for that kind (PropRemovalNetwork): the
//     props of that kind, the team's AI goalie, the player's traffic, their saved recording
//     or their running drill. Like the game's, it is silent and has no cooldown, which the
//     typed clear commands still have. Rinks and teleports have nothing to remove.
//
//   * The middle of the Props page, which picks nothing in the game, reads "Remove All". It
//     lights up like a slice under the pointer, shows a slice's right-click prompt, and
//     right-click there clears every prop the player has out, the game's and the practice
//     ones. See "The middle" below.
//
// The wheel keeps its slots in the order they were created and never reorders them (its
// KeyedElementList removes the slots that went and appends the new ones), while a pick
// indexes the list itself. So whenever a page is not the last one drawn plus slices on the
// end, every slot is cleared first and the page is drawn from scratch - otherwise a slice
// could pick its neighbour.

using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using UnityEngine.UIElements;
using ControlText = global::UI.ControlText;
using ModelPreview = global::UI.ModelPreview;
using RadialMenu = global::UI.RadialMenu;

namespace MaxPractice
{
    internal static class PropWheel
    {
        // Deliberately not "MaxPractice_...": several searches treat a root with that prefix as
        // a practice-sheet clone.
        private const string RootName = "MaxPractice PropWheel";

        /// <summary>Stand-in PropTypes start here - far past anything the game defines.</summary>
        private const int FirstType = 1000;

        // ------------------------------------------------------------------
        // Pages and slices
        // ------------------------------------------------------------------

        internal const int PageCount = 3;
        private const int PropsPage = 0;
        private const int GoaliesPage = 1;
        private const int RinksPage = 2;

        private static readonly string[] PageTitles = { "Props", "Goalies & Traffic", "Rinks & Teleports" };

        /// <summary>What a slice's count label says.</summary>
        private enum CountLabel
        {
            CountOfLimit,   // "1/3"
            OnOff,          // ON / OFF
            Recording,      // REC / SAVED / nothing
            Players,        // YOU / 2 PLAYERS / EMPTY
            None
        }

        private sealed class Entry
        {
            public WheelSlice Slice;
            public int Page;
            public string Name;

            /// <summary>The name while the slice is Active, when it reads differently then.</summary>
            public string ActiveName;

            /// <summary>Left-click.</summary>
            public string Command;

            /// <summary>Left-click while Active, when that is a different command.</summary>
            public string ActiveCommand;

            /// <summary>Right-click asks the server to take this kind away.</summary>
            public bool Removable;

            /// <summary>The word on the slot's right-click prompt, in place of the game's "Remove".</summary>
            public string RemoveVerb;

            public CountLabel Label;

            /// <summary>
            /// The flat icon drawn when the slice's model could not be built. None on the Props
            /// page, whose models never fail that way.
            /// </summary>
            public WheelIcon Icon;

            /// <summary>A badge drawn in a corner over the model, for what the model cannot say.</summary>
            public WheelIcon Badge;

            /// <summary>The camera angle the slot's preview looks from. NaN: the preview's own.</summary>
            public float Yaw = float.NaN;
            public float Pitch = float.NaN;

            public Prop StandIn;

            /// <summary>The stand-in carries a model for the preview; false: the slot draws Icon.</summary>
            public bool HasModel;

            public PropType Type => (PropType)(FirstType + (int)Slice);
        }

        // Wheel order within each page. Props come after the game's own slices.
        private static readonly Entry[] Entries =
        {
            // "here" places (or moves) the machine at your blade without firing - a pick
            // from the wheel puts a prop down, the way the game's own slices do.
            PropEntry(WheelSlice.Passer, "Passer", "/pass here"),
            PropEntry(WheelSlice.Cones, "Frozen Cones", "/cones"),
            PropEntry(WheelSlice.Minefield, "Minefield", "/minefield"),
            PropEntry(WheelSlice.MiniNet, "Mini Net", "/mininet"),

            // The goalie commands toggle, so a pick on a goalie in net takes it out.
            new Entry { Slice = WheelSlice.RedGoalie, Page = GoaliesPage, Name = "Red Goalie", Command = "/dummyred",
                        Removable = true, Label = CountLabel.OnOff, Icon = WheelIcon.RedGoalie },
            new Entry { Slice = WheelSlice.BlueGoalie, Page = GoaliesPage, Name = "Blue Goalie", Command = "/dummyblue",
                        Removable = true, Label = CountLabel.OnOff, Icon = WheelIcon.BlueGoalie },
            new Entry { Slice = WheelSlice.Traffic, Page = GoaliesPage, Name = "Traffic", Command = "/traffic",
                        Removable = true, Label = CountLabel.CountOfLimit, Icon = WheelIcon.Traffic },
            new Entry { Slice = WheelSlice.RecordTraffic, Page = GoaliesPage, Name = "Record Traffic", ActiveName = "Stop Recording",
                        Command = "/recordtraffic", ActiveCommand = "/stoprecord",
                        Removable = true, RemoveVerb = "Discard", Label = CountLabel.Recording, Icon = WheelIcon.RecordTraffic,
                        Badge = WheelIcon.RecordBadge },
            new Entry { Slice = WheelSlice.SavePractice, Page = GoaliesPage, Name = "Save Practice", Command = "/saveprac",
                        Removable = true, RemoveVerb = "Stop", Label = CountLabel.OnOff, Icon = WheelIcon.SavePractice },
            new Entry { Slice = WheelSlice.TipPractice, Page = GoaliesPage, Name = "Tip Practice", Command = "/tipprac",
                        Removable = true, RemoveVerb = "Stop", Label = CountLabel.OnOff, Icon = WheelIcon.TipPractice },

            RinkEntry(WheelSlice.Rink1, "Main Rink", "/mainrink"),
            RinkEntry(WheelSlice.Rink2, "Rink 2", "/rink 2"),
            RinkEntry(WheelSlice.Rink3, "Rink 3", "/rink 3"),
            RinkEntry(WheelSlice.Rink4, "Rink 4", "/rink 4"),
            RinkEntry(WheelSlice.Rink5, "Rink 5", "/rink 5"),
            new Entry { Slice = WheelSlice.NewRink, Page = RinksPage, Name = "New Rink", Command = "/rink new",
                        Label = CountLabel.None, Icon = WheelIcon.NewRink, Badge = WheelIcon.PlusBadge,
                        Yaw = RinkYaw, Pitch = RinkPitch },
            new Entry { Slice = WheelSlice.TeleportCenter, Page = RinksPage, Name = "Centre Ice", Command = "/tp center",
                        Label = CountLabel.None, Icon = WheelIcon.TeleportCenter, Yaw = RinkYaw, Pitch = 45f },
            new Entry { Slice = WheelSlice.TeleportRedNet, Page = RinksPage, Name = "Red Net", Command = "/tp red",
                        Label = CountLabel.None, Icon = WheelIcon.TeleportRedNet, Yaw = NetYaw, Pitch = NetPitch },
            new Entry { Slice = WheelSlice.TeleportBlueNet, Page = RinksPage, Name = "Blue Net", Command = "/tp blue",
                        Label = CountLabel.None, Icon = WheelIcon.TeleportBlueNet, Yaw = NetYaw + 180f, Pitch = NetPitch },
        };

        // A rink is seen from above one side, its length across the slot: the model has red's net
        // down +X, and from yaw 180 the camera looks down -Z, so red's end is on the left. Centre
        // ice is seen the same way, closer and lower.
        private const float RinkYaw = 180f;
        private const float RinkPitch = 50f;

        // A net's close-up looks at the net from out in the slot, off to the side the skater there
        // holds their stick on: yaw 55 looks towards red's end (+X), 235 towards blue's.
        private const float NetYaw = 55f;
        private const float NetPitch = 35f;

        private static Entry PropEntry(WheelSlice slice, string name, string command) =>
            new Entry { Slice = slice, Page = PropsPage, Name = name, Command = command, Removable = true, Label = CountLabel.CountOfLimit };

        private static Entry RinkEntry(WheelSlice slice, string name, string command) =>
            new Entry { Slice = slice, Page = RinksPage, Name = name, Command = command, Label = CountLabel.Players, Icon = WheelIcon.Rink,
                        Yaw = RinkYaw, Pitch = RinkPitch };

        // ------------------------------------------------------------------
        // State
        // ------------------------------------------------------------------

        private static readonly FieldInfo TypeField = AccessTools.Field(typeof(Prop), "type");
        private static readonly FieldInfo NameField = AccessTools.Field(typeof(Prop), "displayName");
        private static readonly FieldInfo LimitField = AccessTools.Field(typeof(Prop), "playerSpawnLimit");
        private static readonly FieldInfo SlotsField = AccessTools.Field(typeof(UIPropWheel), "slots");
        private static readonly FieldInfo ClearedIndexField = AccessTools.Field(typeof(UIPropWheel), "clearedIndex");
        private static readonly MethodInfo MarkDirtyMethod = AccessTools.Method(typeof(UIView), "MarkDirty");

        private static GameObject _root;
        private static UIPropWheel _wheel;
        private static bool _disabled;

        /// <summary>The page showing, or about to: kept between openings of the wheel.</summary>
        private static int _page;
        private static readonly bool[] _pageOffered = new bool[PageCount];

        /// <summary>What the wheel should draw: the page's slices, in order.</summary>
        private static readonly List<Prop> _view = new List<Prop>();
        private static bool _viewBuilt;
        private static readonly List<Prop> _scratch = new List<Prop>();

        /// <summary>
        /// What the wheel's slots hold, slot i for entry i, as our Render left them. Null when
        /// the game drew them (or nobody yet), and then GetHoveredProp is left to the game too.
        /// </summary>
        private static List<Prop> _rendered;

        private static readonly WheelSliceState[] _state = new WheelSliceState[PropWheelNetwork.SliceCount];
        private static readonly WheelSliceState[] _painted = new WheelSliceState[PropWheelNetwork.SliceCount];

        internal static bool IsPracticeType(PropType type)
        {
            int value = (int)type;
            return value >= FirstType && value < FirstType + PropWheelNetwork.SliceCount;
        }

        /// <summary>The page the wheel is on, 0 for Props.</summary>
        internal static int CurrentPage => _page;

        internal static string PageTitle(int page) => page >= 0 && page < PageTitles.Length ? PageTitles[page] : string.Empty;

        internal static bool IsPageOffered(int page) => page >= 0 && page < PageCount && _pageOffered[page];

        /// <summary>How many pages there are to step through right now. One means no pager.</summary>
        internal static int OfferedPageCount
        {
            get
            {
                int count = 0;
                for (int i = 0; i < PageCount; i++)
                    if (_pageOffered[i]) count++;
                return count;
            }
        }

        /// <summary>Our Render drew the slots, so a page change is ours to make.</summary>
        internal static bool DrawsPages => !_disabled && _rendered != null;

        /// <summary>Client-side, every frame: keep the wheel's pages in step with the server.</summary>
        internal static void Tick()
        {
            if (_disabled || !PropStyle.HasGraphics) return;

            try
            {
                _offered = PropWheelNetwork.TryGetLocalState(_state);
                if (!_offered) Array.Clear(_state, 0, _state.Length);

                // A closed wheel forgets a right-click on its middle, as the game forgets a
                // cleared slice. Its own try: trouble there turns off only the middle.
                if (_wheel == null || !_wheel.IsVisible)
                {
                    try { ResetMiddle(); }
                    catch (Exception ex) { MiddleFailed(ex); }
                }

                UpdatePages();
                if (OfferedPageCount < 2) PropWheelPager.Hide();

                BuildView(_scratch);
                if (!_viewBuilt || !SameList(_scratch, _view))
                {
                    _view.Clear();
                    _view.AddRange(_scratch);
                    _viewBuilt = true;
                    Array.Copy(_state, _painted, _state.Length);
                    MarkWheelDirty();
                }
                else if (_view.Count > 0 && !SameStates())
                {
                    // Same slices, new numbers: let the wheel repaint the labels. Recorded as
                    // painted now, so a closed wheel (which only renders when shown) is not
                    // re-marked every frame until it opens.
                    Array.Copy(_state, _painted, _state.Length);
                    MarkWheelDirty();
                }
            }
            catch (Exception ex)
            {
                // Give up for the session rather than fight the wheel every frame.
                Disable("Prop wheel pages disabled: " + ex.Message);
            }
        }

        /// <summary>Hand the wheel back to the game for the rest of the session.</summary>
        private static void Disable(string reason)
        {
            if (_disabled) return;
            _disabled = true;
            _offered = false;
            Debug.LogWarning("[MaxPractice] " + reason);
            try { ResetWheel(); } catch { }
            try { RemoveMiddle(); } catch { }
            try { PropWheelPager.Dispose(); } catch { }
        }

        /// <summary>Take the slices off the wheel and drop the stand-ins. Called on plugin disable.</summary>
        internal static void Dispose()
        {
            try { ResetWheel(); } catch { }
            try { RemoveMiddle(); } catch { }
            try { PropWheelPager.Dispose(); } catch { }

            foreach (Entry entry in Entries)
            {
                entry.StandIn = null;
                entry.HasModel = false;
            }
            if (_root != null)
            {
                try { UnityEngine.Object.Destroy(_root); } catch { }
                _root = null;
            }
            try { PropWheelModels.Dispose(); } catch { }
            _wheel = null;
            _disabled = false;
            _offered = false;
            _middleFailed = false;
            _page = PropsPage;
            _view.Clear();
            _viewBuilt = false;
            _rendered = null;
            _hoverPatched = null;
            Array.Clear(_pageOffered, 0, _pageOffered.Length);
        }

        // ------------------------------------------------------------------
        // Pages
        // ------------------------------------------------------------------

        private static void UpdatePages()
        {
            // Props is the game's own page and is always there. The others need the server.
            _pageOffered[PropsPage] = true;
            for (int page = 1; page < PageCount; page++)
            {
                bool any = false;
                if (_offered)
                {
                    foreach (Entry entry in Entries)
                    {
                        if (entry.Page == page && _state[(int)entry.Slice].Enabled) { any = true; break; }
                    }
                }
                _pageOffered[page] = any;
            }

            if (!_pageOffered[_page]) _page = PropsPage;
        }

        /// <summary>
        /// Step <paramref name="direction"/> pages (wrapping round, skipping pages with nothing on
        /// them) and draw the new page now, with nothing under the pointer until it moves again.
        /// </summary>
        internal static void StepPage(int direction, UIPropWheel wheel)
        {
            if (direction == 0 || !DrawsPages) return;

            int next = _page;
            for (int i = 1; i <= PageCount; i++)
            {
                int candidate = ((_page + Math.Sign(direction) * i) % PageCount + PageCount) % PageCount;
                if (_pageOffered[candidate]) { next = candidate; break; }
            }
            if (next == _page) return;

            _page = next;
            BuildView(_scratch);
            _view.Clear();
            _view.AddRange(_scratch);
            _viewBuilt = true;
            MarkWheelDirty();

            // What was under the pointer, and the slot a right-click darkened, were the old
            // page's.
            if (wheel != null)
            {
                if (wheel.Menu != null) wheel.Menu.HoveredIndex = -1;
                ClearedIndexField?.SetValue(wheel, -1);
            }
            _middleCleared = false;
        }

        /// <summary>The page's slices, in wheel order: on Props, the game's own first.</summary>
        private static void BuildView(List<Prop> into)
        {
            into.Clear();

            if (_page == PropsPage)
            {
                IReadOnlyList<Prop> game = PropCatalog.PlayerSpawnablePrefabs;
                for (int i = 0; i < game.Count; i++)
                    if (game[i] != null) into.Add(game[i]);
            }

            if (!_offered) return;
            foreach (Entry entry in Entries)
            {
                if (entry.Page != _page || !_state[(int)entry.Slice].Enabled) continue;
                Prop standIn = GetStandIn(entry);
                if (standIn != null) into.Add(standIn);
            }
        }

        private static bool SameList(List<Prop> a, List<Prop> b)
        {
            if (a.Count != b.Count) return false;
            for (int i = 0; i < a.Count; i++)
                if (!ReferenceEquals(a[i], b[i])) return false;
            return true;
        }

        private static bool SameStates()
        {
            for (int i = 0; i < _state.Length; i++)
                if (!_state[i].Equals(_painted[i])) return false;
            return true;
        }

        // ------------------------------------------------------------------
        // Picks
        // ------------------------------------------------------------------

        /// <summary>
        /// A practice slice was picked or, with <paramref name="clear"/>, right-clicked.
        ///
        /// A pick is sent as the practice command, so the server applies every rule it applies
        /// when the command is typed: warmup only, use limits, disabled features. A right-click
        /// asks the server to take that kind away (PropRemovalNetwork). That is quiet, has no
        /// cooldown, and leaves the other kinds alone, like the game's own right-click. Typing
        /// /clearcones takes both kinds of cone.
        /// </summary>
        internal static void Pick(PropType type, bool clear)
        {
            Entry entry = EntryFor(type);
            if (entry == null) return;

            // The slice may have been on screen a moment longer than the offer lasted.
            if (!PropWheelNetwork.TryGetLocalState(_state)) return;
            WheelSliceState state = _state[(int)entry.Slice];
            if (!state.Enabled) return;

            if (clear)
            {
                if (entry.Removable) PropRemovalNetwork.RequestRemoveKind(entry.Slice);
                return;
            }

            string command = state.Active && entry.ActiveCommand != null ? entry.ActiveCommand : entry.Command;
            try
            {
                EventManager.Trigger(new ChatMessageSendRequested(command, false));
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[MaxPractice] Could not send {command} from the prop wheel: {ex.Message}");
            }
        }

        // ------------------------------------------------------------------
        // The middle: remove everything
        // ------------------------------------------------------------------
        //
        // In the game the middle of the wheel picks nothing. It is the dead zone the pointer
        // starts in and crosses on its way to a slice. On the Props page it works like one more
        // slice, for every prop at once:
        //
        //   * It reads "Remove All", and lights up like a slice while the pointer is in it.
        //   * Lit while the player has something out, it shows the prompt a lit slice shows (the
        //     right mouse button, REMOVE ALL) in place of its name.
        //   * Right-click there clears every prop the player has out, the game's own and the
        //     practice ones, the way right-click on a slice clears that slice's kind. Like a
        //     cleared slice, it then stays dark until the pointer leaves it. Left-click and
        //     letting go of Use still do nothing there.
        //
        // The name and the prompt are the slot template's own parts, a Label named Name and a
        // ControlText named Remove, inside an element carrying the classes a slot gets. So the
        // game's stylesheet draws them exactly as it draws a slot's: its rules read
        // "#PropWheelView .slot #Name", ".slot.hovered.spawned #Remove" and so on. Only where
        // they sit is ours. A slot's rules spread its parts around the slot's anchor point; here
        // they stack in the middle of the disc.
        //
        // All of it sits over the disc RadialMenu paints in its dead zone, inside the menu's
        // wedge layer. That puts it under the slots and in the space the disc is drawn in. It
        // never goes in the menu's contentContainer, where every child is taken for a slot.

        private const string MiddleName = "MaxPractice RemoveAll";
        private const string MiddleText = "Remove All";

        /// <summary>The slot template's prompt as of this build. Read off a live slot once there is one.</summary>
        private const string PromptText = "{<Mouse>/rightButton} REMOVE ALL";

        // What the slot template calls its parts, and the classes RadialMenu and UIPropWheel give a slot.
        internal const string NamePart = "Name";
        private const string CountPart = "Count";
        private const string PreviewPart = "Preview";
        private const string PromptPart = "Remove";
        private const string SlotClass = "slot";
        private const string HoveredClass = "hovered";
        private const string SpawnedClass = "spawned";

        private static readonly FieldInfo IsOpenField = AccessTools.Field(typeof(UIPropWheel), "isOpen");
        private static readonly FieldInfo PointerMovedField = AccessTools.Field(typeof(UIPropWheel), "hasPointerMoved");
        private static readonly FieldInfo WedgesField = AccessTools.Field(typeof(RadialMenu), "wedges");
        private static readonly FieldInfo FillColorField = AccessTools.Field(typeof(RadialMenu), "fillColor");
        private static readonly FieldInfo HoveredColorField = AccessTools.Field(typeof(RadialMenu), "hoveredColor");
        private static readonly FieldInfo GapField = AccessTools.Field(typeof(RadialMenu), "gap");

        /// <summary>The server offers the practice slices (set in Tick). The middle shows only then.</summary>
        private static bool _offered;

        private static RadialMenu _middleMenu;
        private static VisualElement _middle;       // the disc
        private static VisualElement _middleSlot;   // carries the slot classes
        private static Label _middleName;
        private static ControlText _middlePrompt;
        private static bool _promptFromGame;
        private static Rect _middleRect;
        private static bool _middleShown;
        private static bool _middleLit;
        private static bool _middlePrompting;
        private static bool _middleCleared;
        private static bool _middleFailed;

        private static readonly HashSet<PropType> _kinds = new HashSet<PropType>();

        /// <summary>The wheel is open: UpdateOpen has not closed it this frame.</summary>
        internal static bool IsOpen(UIPropWheel wheel) =>
            IsOpenField == null || !(IsOpenField.GetValue(wheel) is bool isOpen) || isOpen;

        /// <summary>The wheel's own colours for a slice at rest and under the pointer.</summary>
        internal static void MenuColors(RadialMenu menu, out Color fill, out Color hovered)
        {
            fill = FillColorField != null && FillColorField.GetValue(menu) is Color f ? f : new Color(0f, 0f, 0f, 0.6f);
            hovered = HoveredColorField != null && HoveredColorField.GetValue(menu) is Color h ? h : Color.white;
        }

        /// <summary>
        /// After the open wheel has handled its own input for the frame (UIPropWheel.UpdateOpen):
        /// light the middle while the pointer is in it, and clear everything on a right-click there.
        /// </summary>
        internal static void AfterUpdateOpen(UIPropWheel wheel)
        {
            if (_middleFailed) return;

            RadialMenu menu = wheel != null ? wheel.Menu : null;
            if (menu == null) return;
            _wheel = wheel;

            if (!_offered || _page != PropsPage || !DrawsPages || !wheel.IsVisible || !EnsureMiddle(menu) || !Arrange(menu))
            {
                ShowMiddle(false);
                return;
            }

            ShowMiddle(true);
            TakePromptFromSlot(menu);

            // The wheel's own rules for what is under the pointer: nothing until the pointer has
            // moved since the wheel opened, and the middle is the dead zone GetSliceAt turns down.
            bool moved = PointerMovedField == null || !(PointerMovedField.GetValue(wheel) is bool hasMoved) || hasMoved;
            bool inside = IsOpen(wheel) && moved && IsPointerInMiddle(wheel, menu);

            if (!inside) _middleCleared = false;
            bool lit = inside && !_middleCleared;

            if (lit && InputManager.RightClickAction != null && InputManager.RightClickAction.WasPressedThisFrame())
            {
                RemoveEverything();
                _middleCleared = true;
                lit = false;
            }

            // A slot only shows its prompt with something of its kind out; the middle's kind is
            // every kind. Only asked while lit, the only time it matters.
            Paint(menu, lit, lit && HasAnythingOut());
        }

        internal static void MiddleFailed(Exception ex)
        {
            if (_middleFailed) return;
            _middleFailed = true;
            Debug.LogWarning("[MaxPractice] Prop wheel Remove All disabled: " + ex.Message);
            try { RemoveMiddle(); } catch { }
        }

        /// <summary>
        /// Right-click on the middle. The game's props go one kind at a time, which is exactly
        /// what right-clicking each of their slices sends. The practice props go in one request.
        /// </summary>
        private static void RemoveEverything()
        {
            Player local = PlayerRegistry.LocalPlayer;
            if (local != null)
            {
                _kinds.Clear();
                foreach (Prop prop in PropRegistry.GetPropsSpawnedBy(local))
                {
                    if (prop == null || IsPracticeType(prop.Type) || !_kinds.Add(prop.Type)) continue;
                    EventManager.Trigger(new OwnPropKindDespawnRequested(prop.Type));
                }
                _kinds.Clear();
            }

            PropRemovalNetwork.RequestRemoveAll();
        }

        /// <summary>The local player has a prop of any kind out, the game's or a practice one.</summary>
        private static bool HasAnythingOut()
        {
            for (int i = 0; i < PropWheelNetwork.PropSliceCount; i++)
                if (_state[i].Count > 0) return true;

            Player local = PlayerRegistry.LocalPlayer;
            return local != null && PropRegistry.GetPropsSpawnedBy(local).Count > 0;
        }

        /// <summary>The same test RadialMenu.GetSliceAt makes for its dead zone, in the menu's own space.</summary>
        private static bool IsPointerInMiddle(UIPropWheel wheel, RadialMenu menu)
        {
            IPanel panel = wheel.View != null ? wheel.View.panel : null;
            if (panel == null) return false;

            Rect layout = menu.layout;
            Vector2 offset = menu.WorldToLocal(UIUtils.GetPointerPanelPosition(panel))
                             - new Vector2(layout.width * 0.5f, layout.height * 0.5f);
            return offset.magnitude < menu.DeadZone * Mathf.Min(layout.width, layout.height) * 0.5f;
        }

        /// <summary>Build the middle on this menu, or keep the one already there.</summary>
        private static bool EnsureMiddle(RadialMenu menu)
        {
            if (_middle != null && ReferenceEquals(_middleMenu, menu) && _middle.parent != null) return true;

            // A different menu: the UI was built again, for a new scene say.
            RemoveMiddle();

            var middle = new VisualElement { name = MiddleName, pickingMode = PickingMode.Ignore };
            middle.style.position = Position.Absolute;
            middle.style.flexDirection = FlexDirection.Column;
            middle.style.alignItems = Align.Center;
            middle.style.justifyContent = Justify.Center;
            middle.style.display = DisplayStyle.None;

            VisualElement slot = NewSlotShell();
            middle.Add(slot);

            var name = new Label(MiddleText) { name = NamePart, pickingMode = PickingMode.Ignore };
            Unplace(name);
            slot.Add(name);

            var prompt = new ControlText { name = PromptPart, Text = PromptText };
            Unplace(prompt);
            prompt.style.justifyContent = Justify.Center;
            prompt.style.display = DisplayStyle.None;
            slot.Add(prompt);

            if (WedgesField != null && WedgesField.GetValue(menu) is VisualElement wedges) wedges.Add(middle);
            else menu.hierarchy.Add(middle);

            _middleMenu = menu;
            _middle = middle;
            _middleSlot = slot;
            _middleName = name;
            _middlePrompt = prompt;
            _promptFromGame = false;
            _middleRect = new Rect(float.NaN, float.NaN, float.NaN, float.NaN);
            _middleShown = false;
            _middleLit = false;
            _middlePrompting = false;
            return true;
        }

        /// <summary>
        /// An element carrying the classes a slot gets, so the game's stylesheet draws what goes
        /// in it the way it draws a slot's parts. None of a slot's placement or size: what goes
        /// in it stacks in the middle. Transparent itself, like a slot. Used by the middle and by
        /// the pager's page title.
        ///
        /// EnableInClassList, not AddToClassList: binding AddToClassList against this Unity's
        /// UIElementsModule needs netstandard 2.1, which a net48 build does not have (CS1705).
        /// </summary>
        internal static VisualElement NewSlotShell()
        {
            var slot = new VisualElement { pickingMode = PickingMode.Ignore };
            slot.EnableInClassList(SlotClass, true);
            Unplace(slot);
            slot.style.width = StyleKeyword.Auto;
            slot.style.height = StyleKeyword.Auto;
            slot.style.flexDirection = FlexDirection.Column;
            slot.style.alignItems = Align.Center;
            slot.style.justifyContent = Justify.Center;
            slot.style.paddingLeft = 0f;
            slot.style.paddingRight = 0f;
            slot.style.paddingTop = 0f;
            slot.style.paddingBottom = 0f;
            slot.style.backgroundColor = Color.clear;
            slot.style.backgroundImage = StyleKeyword.None;
            return slot;
        }

        /// <summary>
        /// Take back where the game's slot rules put an element, and keep how they draw it.
        /// Inline values beat the stylesheet, so this is all it takes.
        /// </summary>
        internal static void Unplace(VisualElement element)
        {
            IStyle style = element.style;
            style.position = Position.Relative;
            style.left = StyleKeyword.Auto;
            style.top = StyleKeyword.Auto;
            style.right = StyleKeyword.Auto;
            style.bottom = StyleKeyword.Auto;
            style.marginLeft = 0f;
            style.marginRight = 0f;
            style.marginTop = 0f;
            style.marginBottom = 0f;
            style.translate = StyleKeyword.None;
            style.scale = StyleKeyword.None;
            style.rotate = StyleKeyword.None;
            style.alignSelf = Align.Center;
            style.flexShrink = 0f;
        }

        /// <summary>Fit the middle to the disc RadialMenu.Draw fills. False until the menu has been laid out.</summary>
        private static bool Arrange(RadialMenu menu)
        {
            Rect layout = menu.layout;
            if (float.IsNaN(layout.width) || float.IsNaN(layout.height) || layout.width <= 0f || layout.height <= 0f)
                return false;

            float gap = GapField != null && GapField.GetValue(menu) is float g ? g : 0f;
            float radius = Mathf.Min(layout.width, layout.height) * 0.5f * menu.DeadZone - gap * 0.5f;
            if (radius <= 1f) return false;

            var rect = new Rect(layout.width * 0.5f - radius, layout.height * 0.5f - radius, radius * 2f, radius * 2f);
            if (rect == _middleRect) return true;
            _middleRect = rect;

            IStyle style = _middle.style;
            style.left = rect.x;
            style.top = rect.y;
            style.width = rect.width;
            style.height = rect.height;
            style.borderTopLeftRadius = radius;
            style.borderTopRightRadius = radius;
            style.borderBottomLeftRadius = radius;
            style.borderBottomRightRadius = radius;
            _middleSlot.style.maxWidth = rect.width * 0.92f;
            return true;
        }

        /// <summary>The slots' own prompt text, once there is a slot to read it from.</summary>
        private static void TakePromptFromSlot(RadialMenu menu)
        {
            if (_promptFromGame) return;

            VisualElement slots = menu.contentContainer;
            for (int i = 0; slots != null && i < slots.childCount; i++)
            {
                // A practice slot's prompt may carry a word of ours in place of the game's.
                if (_rendered != null && i < _rendered.Count && EntryFor(_rendered[i]) != null) continue;

                ControlText prompt = slots[i].Q<ControlText>(PromptPart);
                if (prompt == null || string.IsNullOrEmpty(prompt.Text)) continue;

                _middlePrompt.Text = prompt.Text;
                _promptFromGame = true;
                return;
            }
        }

        /// <summary>
        /// Lit: the disc takes the wheel's highlight colour, as a lit slice does, and the slot
        /// classes follow, so the game's stylesheet treats the name and prompt as a lit slot's.
        /// Prompting (lit, with something out): the prompt takes the name's place.
        /// </summary>
        private static void Paint(RadialMenu menu, bool lit, bool prompting)
        {
            if (lit == _middleLit && prompting == _middlePrompting) return;
            _middleLit = lit;
            _middlePrompting = prompting;

            Color background = Color.clear;
            if (lit && menu != null) MenuColors(menu, out _, out background);

            _middle.style.backgroundColor = background;
            _middleSlot.EnableInClassList(HoveredClass, lit);
            _middleSlot.EnableInClassList(SpawnedClass, prompting);
            _middleName.style.display = prompting ? DisplayStyle.None : DisplayStyle.Flex;
            _middlePrompt.style.display = prompting ? DisplayStyle.Flex : DisplayStyle.None;
        }

        private static void ShowMiddle(bool show)
        {
            if (_middle == null || _middleShown == show) return;
            _middle.style.display = show ? DisplayStyle.Flex : DisplayStyle.None;
            _middleShown = show;
        }

        /// <summary>The wheel is closed: forget a right-click on the middle and go dark.</summary>
        private static void ResetMiddle()
        {
            _middleCleared = false;
            if (_middle != null) Paint(_middleMenu, false, false);
        }

        private static void RemoveMiddle()
        {
            if (_middle != null)
            {
                try { _middle.RemoveFromHierarchy(); } catch { }
            }

            _middle = null;
            _middleSlot = null;
            _middleName = null;
            _middlePrompt = null;
            _middleMenu = null;
            _middleShown = false;
            _middleLit = false;
            _middlePrompting = false;
            _middleCleared = false;
            _promptFromGame = false;
        }

        // ------------------------------------------------------------------
        // Wheel rendering
        // ------------------------------------------------------------------

        private static MethodInfo _reconcile;
        private static MethodInfo _clear;
        private static bool? _hoverPatched;

        /// <summary>
        /// In place of UIPropWheel.Render: reconcile the slots against the page rather than
        /// PropCatalog's list. False hands the render back to the game: the pages are off, or
        /// GetHoveredProp is not ours, and then the slots must be the list it reads.
        /// </summary>
        internal static bool Render(UIPropWheel wheel)
        {
            _wheel = wheel;

            if (_disabled || !HoverPatched())
            {
                _rendered = null;
                return false;
            }

            object slots = SlotsField != null ? SlotsField.GetValue(wheel) : null;
            if (slots == null || !ResolveSlotMethods(slots))
            {
                _rendered = null;
                return false;
            }

            // Before the first Tick has built a page, the game's list is the Props page.
            IReadOnlyList<Prop> source = _viewBuilt ? (IReadOnlyList<Prop>)_view : PropCatalog.PlayerSpawnablePrefabs;

            // The slots only ever lose some and gain some on the end. Anything else - a new
            // page, or slots someone else drew - starts again from nothing.
            if (_rendered == null || !IsPrefixOf(_rendered, source))
                _clear.Invoke(slots, null);

            _reconcile.Invoke(slots, new object[] { source });

            if (_rendered == null) _rendered = new List<Prop>();
            _rendered.Clear();
            for (int i = 0; i < source.Count; i++)
                if (source[i] != null) _rendered.Add(source[i]);   // Reconcile skips a destroyed key too

            RadialMenu menu = wheel.Menu;
            if (menu != null && menu.Count != _rendered.Count)
            {
                // Not what a reconcile can leave behind. Hand the wheel back to the game rather
                // than let a slot pick something else.
                Disable($"Prop wheel pages disabled: {menu.Count} slots for {_rendered.Count} slices.");
                return false;
            }
            return true;
        }

        /// <summary>A failed Render prefix: the game draws from here on.</summary>
        internal static void RenderFailed(Exception ex) => Disable("Prop wheel pages disabled: " + ex.Message);

        /// <summary>
        /// In place of UIPropWheel.GetHoveredProp, while our Render drew the slots: the slice
        /// under the pointer, read off the list the slots were drawn from.
        /// </summary>
        internal static bool TryGetHovered(UIPropWheel wheel, out Prop prop)
        {
            prop = null;
            if (_rendered == null) return false;

            RadialMenu menu = wheel != null ? wheel.Menu : null;
            if (menu == null || menu.Count != _rendered.Count) return true;

            int index = menu.HoveredIndex;
            if (index >= 0 && index < _rendered.Count) prop = _rendered[index];
            return true;
        }

        /// <summary>Clear the slots, so the next render, ours or the game's, starts from nothing.</summary>
        private static void ResetWheel()
        {
            if (_wheel != null && _rendered != null && SlotsField != null)
            {
                object slots = SlotsField.GetValue(_wheel);
                if (slots != null && ResolveSlotMethods(slots)) _clear.Invoke(slots, null);
            }
            _rendered = null;
            MarkWheelDirty();
        }

        private static bool ResolveSlotMethods(object slots)
        {
            if (_reconcile != null && _clear != null) return true;
            Type type = slots.GetType();
            _reconcile = AccessTools.Method(type, "Reconcile");
            _clear = AccessTools.Method(type, "Clear", Type.EmptyTypes);
            return _reconcile != null && _clear != null;
        }

        /// <summary>Our GetHoveredProp prefix is in place. Without it a slot of ours would pick the game's list.</summary>
        private static bool HoverPatched()
        {
            if (_hoverPatched == null) _hoverPatched = IsPatchedBy(typeof(UIPropWheel), "GetHoveredProp", typeof(PropWheelHoverPatch));
            return _hoverPatched.Value;
        }

        internal static bool IsPatchedBy(Type type, string method, Type patchClass)
        {
            try
            {
                MethodInfo target = AccessTools.Method(type, method);
                Patches info = target != null ? Harmony.GetPatchInfo(target) : null;
                if (info == null) return false;
                foreach (Patch patch in info.Prefixes)
                    if (patch.PatchMethod != null && patch.PatchMethod.DeclaringType == patchClass) return true;
                foreach (Patch patch in info.Postfixes)
                    if (patch.PatchMethod != null && patch.PatchMethod.DeclaringType == patchClass) return true;
                return false;
            }
            catch
            {
                return false;
            }
        }

        private static bool IsPrefixOf(List<Prop> drawn, IReadOnlyList<Prop> source)
        {
            // Compared against the live keys only, as the slots were made.
            int j = 0;
            for (int i = 0; i < drawn.Count; i++)
            {
                while (j < source.Count && source[j] == null) j++;
                if (j >= source.Count || !ReferenceEquals(drawn[i], source[j])) return false;
                j++;
            }
            return true;
        }

        /// <summary>
        /// After the wheel reconciles its slots: write each practice slot's name, label and
        /// prompt, and put its icon in. The wheel counts spawned game props of the slot's type,
        /// which for a stand-in is always zero - the real numbers are the server's
        /// (PropWheelNetwork).
        /// </summary>
        internal static void AfterRender(UIPropWheel wheel)
        {
            _wheel = wheel;
            if (_rendered == null) return;

            var menu = wheel != null ? wheel.Menu : null;
            VisualElement slots = menu != null ? menu.contentContainer : null;
            if (slots == null || slots.childCount != _rendered.Count) return;

            for (int i = 0; i < _rendered.Count; i++)
            {
                // Every slot on our pages, the game's own two included: nine slices make narrow wedges.
                PropWheelFit.Track(slots[i], slots[i].Q<ModelPreview>(PreviewPart));

                Entry entry = EntryFor(_rendered[i]);
                if (entry == null) continue;
                PaintSlot(slots[i], entry, _state[(int)entry.Slice]);
            }

            Array.Copy(_state, _painted, _state.Length);
        }

        private static void PaintSlot(VisualElement slot, Entry entry, WheelSliceState state)
        {
            Label name = slot.Q<Label>(NamePart);
            if (name != null) name.text = state.Active && entry.ActiveName != null ? entry.ActiveName : entry.Name;

            Label count = slot.Q<Label>(CountPart);
            if (count != null) count.text = CountText(entry.Label, state);

            // The game shows a slot's right-click prompt only with something of its kind out.
            slot.EnableInClassList(SpawnedClass, entry.Removable && (state.Active || state.Count > 0));

            if (entry.RemoveVerb != null)
            {
                ControlText prompt = slot.Q<ControlText>(PromptPart);
                if (prompt != null) prompt.Text = WithVerb(prompt.Text, entry.RemoveVerb);
            }

            ModelPreview preview = slot.Q<ModelPreview>(PreviewPart);
            if (preview == null) return;

            if (entry.HasModel)
            {
                // Set in the same render that made the slot, before it has a size to render at.
                if (!float.IsNaN(entry.Yaw)) preview.Yaw = entry.Yaw;
                if (!float.IsNaN(entry.Pitch)) preview.Pitch = entry.Pitch;
                if (entry.Badge != WheelIcon.None) WheelIconElement.Ensure(preview, entry.Badge, state.Active, name);
            }
            else if (entry.Icon != WheelIcon.None)
            {
                // Nothing to render: the stand-in has no model.
                if (preview.Prefab != null) preview.Prefab = null;
                WheelIconElement.Ensure(preview, entry.Icon, state.Active, name);
            }
        }

        private static string CountText(CountLabel label, WheelSliceState state)
        {
            switch (label)
            {
                case CountLabel.CountOfLimit:
                    return $"{state.Count}/{state.Limit}";
                case CountLabel.OnOff:
                    return state.Active ? "ON" : "OFF";
                case CountLabel.Recording:
                    return state.Active ? "REC" : state.Count > 0 ? "SAVED" : string.Empty;
                case CountLabel.Players:
                    if (state.Active) return state.Count > 1 ? $"YOU +{state.Count - 1}" : "YOU";
                    if (state.Count <= 0) return "EMPTY";
                    return state.Count == 1 ? "1 PLAYER" : $"{state.Count} PLAYERS";
                default:
                    return string.Empty;
            }
        }

        /// <summary>
        /// The prompt with <paramref name="verb"/> in place of the game's "Remove", in the case
        /// the game wrote it in. A prompt without that word (another language, say) is left alone.
        /// </summary>
        private static string WithVerb(string prompt, string verb)
        {
            if (string.IsNullOrEmpty(prompt)) return prompt;
            const string Word = "Remove";
            int at = prompt.LastIndexOf(Word, StringComparison.OrdinalIgnoreCase);
            if (at < 0) return prompt;

            string found = prompt.Substring(at, Word.Length);
            string replacement = found == found.ToUpperInvariant() ? verb.ToUpperInvariant() : verb;
            return prompt.Substring(0, at) + replacement + prompt.Substring(at + Word.Length);
        }

        private static void MarkWheelDirty()
        {
            if (_wheel == null || MarkDirtyMethod == null) return;
            MarkDirtyMethod.Invoke(_wheel, null);
        }

        // ------------------------------------------------------------------
        // Stand-ins
        // ------------------------------------------------------------------

        private static Entry EntryFor(Prop prop)
        {
            if (prop == null) return null;
            foreach (Entry entry in Entries)
                if (ReferenceEquals(entry.StandIn, prop)) return entry;
            return null;
        }

        private static Entry EntryFor(PropType type)
        {
            foreach (Entry entry in Entries)
                if (entry.Type == type) return entry;
            return null;
        }

        /// <summary>
        /// Build a slice's stand-in on first use - in a game scene, by now, so a model can be
        /// copied from the game's own props.
        ///
        /// It has to be an ACTIVE object: the wheel's preview copies the model out with
        /// GetComponentsInChildren&lt;MeshFilter&gt;(), which skips inactive objects. So it
        /// stays active, far below the rink, with forceRenderingOff on every renderer - the
        /// copy the preview makes has its own renderers, which draw normally. A slice whose
        /// model cannot be built has nothing under it, and its slot draws the slice's icon.
        /// </summary>
        private static Prop GetStandIn(Entry entry)
        {
            if (entry.StandIn != null) return entry.StandIn;

            if (_root == null)
            {
                _root = new GameObject(RootName);
                _root.transform.position = new Vector3(0f, -5000f, 0f);
                UnityEngine.Object.DontDestroyOnLoad(_root);
            }

            var go = new GameObject("MaxPractice_Wheel_" + entry.Slice);
            go.transform.SetParent(_root.transform, false);

            entry.HasModel = TryBuildModel(entry, go.transform);
            if (entry.HasModel)
            {
                foreach (Renderer r in go.GetComponentsInChildren<Renderer>(true))
                    r.forceRenderingOff = true;
            }

            Prop prop = go.AddComponent<Prop>();
            TypeField?.SetValue(prop, entry.Type);
            NameField?.SetValue(prop, entry.Name);
            LimitField?.SetValue(prop, 1);

            entry.StandIn = prop;
            return prop;
        }

        /// <summary>
        /// How big the Passer slice draws its machine, against how big the game's own Puck
        /// Shooter slice draws the same model. Smaller, so the two slices read apart at a
        /// glance - and on the ice the passer is the smaller machine anyway.
        /// </summary>
        private const float PasserPreviewSize = 0.7f;

        /// <summary>
        /// Put the slice's model under <paramref name="parent"/>. False, with nothing left under
        /// it, when there is no model to show: the slot then draws the slice's icon.
        /// </summary>
        private static bool TryBuildModel(Entry entry, Transform parent)
        {
            bool built;
            try
            {
                if (entry.Page == PropsPage)
                {
                    BuildModel(entry.Slice, parent);
                    built = true;
                }
                else
                {
                    built = PropWheelModels.Build(entry.Slice, parent);
                }
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[MaxPractice] Prop wheel: could not build the {entry.Name} model, so it shows an icon: {e.Message}");
                built = false;
            }

            built &= parent.GetComponentInChildren<MeshFilter>() != null;
            if (!built && entry.Icon != WheelIcon.None)
            {
                for (int i = parent.childCount - 1; i >= 0; i--)
                    UnityEngine.Object.DestroyImmediate(parent.GetChild(i).gameObject);
                return false;
            }
            return true;
        }

        private static void BuildModel(WheelSlice slice, Transform parent)
        {
            switch (slice)
            {
                case WheelSlice.Passer:
                    ShooterAsset.AddPreviewShooter(parent);
                    ShrinkInPreview(parent, PasserPreviewSize);
                    break;

                case WheelSlice.Cones:
                    {
                        // A short line, the way /cones lays them out in front of you.
                        float spacing = ConeAsset.AddPreviewCone(parent, Vector3.zero) * 1.8f;
                        ConeAsset.AddPreviewCone(parent, new Vector3(0f, 0f, spacing));
                        ConeAsset.AddPreviewCone(parent, new Vector3(0f, 0f, -spacing));
                        break;
                    }

                case WheelSlice.Minefield:
                    {
                        // A loose scatter, the way /minefield throws them around you.
                        float s = ConeAsset.AddPreviewCone(parent, Vector3.zero) * 1.6f;
                        ConeAsset.AddPreviewCone(parent, new Vector3(-1.1f * s, 0f, 0.8f * s));
                        ConeAsset.AddPreviewCone(parent, new Vector3(0.9f * s, 0f, 1.2f * s));
                        ConeAsset.AddPreviewCone(parent, new Vector3(-0.6f * s, 0f, -1.1f * s));
                        ConeAsset.AddPreviewCone(parent, new Vector3(1.2f * s, 0f, -0.5f * s));
                        break;
                    }

                case WheelSlice.MiniNet:
                    MiniNetAsset.AddPreviewNet(parent);
                    break;
            }
        }

        /// <summary>
        /// Draw the model at <paramref name="size"/> of the size the preview would give it.
        ///
        /// The preview frames the bounds of everything it copies, so a bigger box makes the
        /// same model smaller. This adds that box as a mesh with nothing to draw - its one
        /// triangle has all three corners on the same point - spanning the model's own bounds
        /// grown about their centre, so the model stays in the middle of its slice.
        /// </summary>
        private static void ShrinkInPreview(Transform parent, float size)
        {
            if (size <= 0f || size >= 1f) return;

            Bounds bounds = default;
            bool any = false;
            Material material = null;
            Matrix4x4 toParent = parent.worldToLocalMatrix;
            foreach (MeshFilter filter in parent.GetComponentsInChildren<MeshFilter>())
            {
                var renderer = filter.GetComponent<MeshRenderer>();
                if (filter.sharedMesh == null || renderer == null) continue;
                if (material == null) material = renderer.sharedMaterial;

                Matrix4x4 toLocal = toParent * filter.transform.localToWorldMatrix;
                Vector3 min = filter.sharedMesh.bounds.min, max = filter.sharedMesh.bounds.max;
                for (int i = 0; i < 8; i++)
                {
                    Vector3 corner = toLocal.MultiplyPoint3x4(new Vector3(
                        (i & 1) == 0 ? min.x : max.x,
                        (i & 2) == 0 ? min.y : max.y,
                        (i & 4) == 0 ? min.z : max.z));
                    if (!any) { bounds = new Bounds(corner, Vector3.zero); any = true; }
                    else bounds.Encapsulate(corner);
                }
            }
            if (!any || material == null || bounds.size.sqrMagnitude < 1e-8f) return;

            Vector3 reach = bounds.extents / size;
            var corners = new Vector3[8];
            for (int i = 0; i < 8; i++)
            {
                corners[i] = bounds.center + new Vector3(
                    (i & 1) == 0 ? -reach.x : reach.x,
                    (i & 2) == 0 ? -reach.y : reach.y,
                    (i & 4) == 0 ? -reach.z : reach.z);
            }

            var mesh = new Mesh { name = "MaxPractice_PreviewFrame", hideFlags = HideFlags.HideAndDontSave };
            mesh.vertices = corners;
            mesh.triangles = new[] { 0, 0, 0 };
            mesh.RecalculateBounds();

            var frame = new GameObject("PreviewFrame");
            frame.transform.SetParent(parent, false);
            frame.AddComponent<MeshFilter>().sharedMesh = mesh;
            frame.AddComponent<OwnedMesh>().Mesh = mesh;
            var frameRenderer = frame.AddComponent<MeshRenderer>();
            frameRenderer.sharedMaterial = material;
            frameRenderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
        }
    }

    /// <summary>The wheel draws the page that is showing, not PropCatalog's list; then the labels.</summary>
    [HarmonyPatch(typeof(UIPropWheel), "Render")]
    internal static class PropWheelRenderPatch
    {
        private static bool Prefix(UIPropWheel __instance)
        {
            try { return !PropWheel.Render(__instance); }
            catch (Exception ex)
            {
                PropWheel.RenderFailed(ex);
                return true;
            }
        }

        private static void Postfix(UIPropWheel __instance)
        {
            try { PropWheel.AfterRender(__instance); }
            catch { }
        }
    }

    /// <summary>The slice under the pointer, read off the page the slots were drawn from.</summary>
    [HarmonyPatch(typeof(UIPropWheel), "GetHoveredProp")]
    internal static class PropWheelHoverPatch
    {
        private static bool Prefix(UIPropWheel __instance, ref Prop __result)
        {
            try { return !PropWheel.TryGetHovered(__instance, out __result); }
            catch
            {
                // Better that nothing is picked than the game's list is read for our slots.
                __result = null;
                return false;
            }
        }
    }

    /// <summary>A practice slice was picked: send its command instead of a game prop request.</summary>
    [HarmonyPatch(typeof(Player), "OnOwnPropSpawnRequested")]
    internal static class PropWheelSpawnPatch
    {
        private static bool Prefix(Player __instance, OwnPropSpawnRequested message)
        {
            if (!PropWheel.IsPracticeType(message.Type)) return true;
            if (__instance != null && __instance.IsLocalPlayer) PropWheel.Pick(message.Type, false);
            return false;
        }
    }

    /// <summary>A practice slice was right-clicked: ask the server to take that kind away instead.</summary>
    [HarmonyPatch(typeof(Player), "OnOwnPropKindDespawnRequested")]
    internal static class PropWheelClearPatch
    {
        private static bool Prefix(Player __instance, OwnPropKindDespawnRequested message)
        {
            if (!PropWheel.IsPracticeType(message.Type)) return true;
            if (__instance != null && __instance.IsLocalPlayer) PropWheel.Pick(message.Type, true);
            return false;
        }
    }

    /// <summary>
    /// After the open wheel's own input each frame: the pager (page steps, its arrows), then the
    /// middle's highlight and its right-click.
    /// </summary>
    [HarmonyPatch(typeof(UIPropWheel), "UpdateOpen")]
    internal static class PropWheelMiddlePatch
    {
        private static void Postfix(UIPropWheel __instance)
        {
            try { PropWheelPager.AfterUpdateOpen(__instance); }
            catch (Exception ex) { PropWheelPager.Failed(ex); }

            try { PropWheel.AfterUpdateOpen(__instance); }
            catch (Exception ex) { PropWheel.MiddleFailed(ex); }
        }
    }
}
