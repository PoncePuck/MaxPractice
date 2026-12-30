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
// That is how it comes. A player can hide slices, reorder them and move them between pages on
// the F3 menu's Prop Wheel tab, the game's own two included (PropWheelPlan).
//
// How:
//
//   * Each practice slice is a stand-in Prop: a hidden object carrying a Prop component
//     (what the wheel keys its slots on, names and counts) and a model for the slot's preview
//     to draw: the game's props on the first page, its players, sticks, pucks and nets and a
//     small rink on the others (PropWheelModels). A slice whose model cannot be built draws a
//     flat icon in place of the preview (PropWheelIcons). A stand-in is never spawned and has
//     no NetworkObject, and its PropType is a value the game does not use.
//
//   * A page with a practice slice on it is laid out here from end to end: all its pictures
//     are the same size, as big as the wedges allow (PropWheelLayout). With nothing on it but
//     the game's own props the slots stay where the game puts them, and each picture is only
//     kept to a circle inside its wedge (PropWheelFit). The slices that are no props have
//     pictures with their own cameras (WheelPicture).
//
//   * The wheel draws whichever page is showing, not PropCatalog's list. Prefixes on the
//     wheel's Render and GetHoveredProp hand it the page: Render reconciles its slots against
//     the page, and GetHoveredProp reads the pick off the same list. The game's own list is
//     never touched, so nothing else that reads it - the server's prop spawner included,
//     even on a host - ever meets a stand-in. Our slices, and the player's own arrangement,
//     show only while the server offers them (see PropWheelNetwork: warmup, MaxPractice on
//     the server, the feature switched on); with nothing offered the wheel is the game's own.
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
//   * The middle of a page with props on it, which picks nothing in the game, reads "REMOVE
//     ALL". It lights up like a slice under the pointer, shows a slice's right-click prompt,
//     and right-click there clears every prop the player has out, the game's and the practice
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

        // The game writes the names on its wheel in capitals, so these are too.
        private static readonly string[] PageTitles = { "PROPS", "GOALIES & TRAFFIC", "RINKS & TELEPORTS" };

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

            /// <summary>The page it is on until the player moves it, which also says what kind of thing it is.</summary>
            public int Home;

            public string Name;

            /// <summary>What the F3 menu's Prop Wheel tab says about it.</summary>
            public string Note;

            /// <summary>The name while the slice is Active, when it reads differently then.</summary>
            public string ActiveName;

            /// <summary>Left-click.</summary>
            public string Command;

            /// <summary>Left-click while Active, when that is a different command.</summary>
            public string ActiveCommand;

            /// <summary>Right-click asks the server to take this kind away.</summary>
            public bool Removable;

            /// <summary>What the slot's right-click prompt says in place of the game's "Remove all": there is only one of it.</summary>
            public string RemoveVerb;

            public CountLabel Label;

            /// <summary>
            /// The flat icon drawn when the slice's model could not be built. None on the Props
            /// page, whose models never fail that way.
            /// </summary>
            public WheelIcon Icon;

            /// <summary>A badge drawn in a corner over the model, for what the model cannot say.</summary>
            public WheelIcon Badge;

            /// <summary>What is written on centre ice, in a picture of a rink.</summary>
            public string Number;

            /// <summary>The picture is of something not there yet, and shows half there.</summary>
            public bool Faint;

            public Prop StandIn;

            /// <summary>It goes down in its owner's team colours, and that is how the picture shows it.</summary>
            public bool InTeamColors;

            /// <summary>With InTeamColors: the team StandIn is for, and the stand-in for the other team.</summary>
            public PlayerTeam Team;
            public Prop OtherStandIn;

            /// <summary>The stand-in carries a model for the preview; false: the slot draws Icon.</summary>
            public bool HasModel;

            /// <summary>Where the model is seen from. Not set on the Props page: the preview's own angle does there.</summary>
            public WheelPicture Picture;

            /// <summary>The longer of the slice's names.</summary>
            public string LongestName => ActiveName != null && ActiveName.Length > Name.Length ? ActiveName : Name;

            /// <summary>A prop, whose picture the preview takes from its own angle, as it does the game's props.</summary>
            public bool IsProp => Home == PropsPage;

            /// <summary>What the player's arrangement calls it. The practice rinks go together, under one key.</summary>
            public string Key => Slice >= WheelSlice.Rink2 && Slice <= WheelSlice.Rink5 ? PracticeRinks : Slice.ToString();

            public PropType Type => (PropType)(FirstType + (int)Slice);
        }

        // Wheel order within each page, as it comes. Props come after the game's own slices.
        private static readonly Entry[] Entries =
        {
            // "here" places (or moves) the machine at your blade without firing - a pick
            // from the wheel puts a prop down, the way the game's own slices do.
            PropEntry(WheelSlice.Passer, "PASSER", "/pass here", "A shooter that passes to you."),
            PropEntry(WheelSlice.Cones, "FROZEN CONES", "/cones", "Five cones in a line in front of you."),
            PropEntry(WheelSlice.Minefield, "MINEFIELD", "/minefield", "Ten cones scattered around you."),
            PropEntry(WheelSlice.MiniNet, "MINI NET", "/mininet", "A small net to shoot at.", inTeamColors: true),

            // The goalie commands toggle, so a pick on a goalie in net takes it out.
            new Entry { Slice = WheelSlice.RedGoalie, Home = GoaliesPage, Name = "RED GOALIE", Command = "/dummyred",
                        Note = "An AI goalie in the red net.",
                        Removable = true, RemoveVerb = "Remove", Label = CountLabel.OnOff, Icon = WheelIcon.RedGoalie },
            new Entry { Slice = WheelSlice.BlueGoalie, Home = GoaliesPage, Name = "BLUE GOALIE", Command = "/dummyblue",
                        Note = "An AI goalie in the blue net.",
                        Removable = true, RemoveVerb = "Remove", Label = CountLabel.OnOff, Icon = WheelIcon.BlueGoalie },
            new Entry { Slice = WheelSlice.Traffic, Home = GoaliesPage, Name = "TRAFFIC", Command = "/traffic",
                        Note = "An AI skater to work around.",
                        Removable = true, Label = CountLabel.CountOfLimit, Icon = WheelIcon.Traffic },
            new Entry { Slice = WheelSlice.RecordTraffic, Home = GoaliesPage, Name = "RECORD TRAFFIC", ActiveName = "STOP RECORDING",
                        Note = "Records a line for your traffic to skate.",
                        Command = "/recordtraffic", ActiveCommand = "/stoprecord",
                        Removable = true, RemoveVerb = "Discard", Label = CountLabel.Recording, Icon = WheelIcon.RecordTraffic,
                        Badge = WheelIcon.RecordBadge },
            new Entry { Slice = WheelSlice.SavePractice, Home = GoaliesPage, Name = "SAVE PRACTICE", Command = "/saveprac",
                        Note = "Shots to stop. Only on the wheel while you play goalie.",
                        Removable = true, RemoveVerb = "Stop", Label = CountLabel.OnOff, Icon = WheelIcon.SavePractice },
            new Entry { Slice = WheelSlice.TipPractice, Home = GoaliesPage, Name = "TIP PRACTICE", Command = "/tipprac",
                        Note = "Pucks to tip in front of the net.",
                        Removable = true, RemoveVerb = "Stop", Label = CountLabel.OnOff, Icon = WheelIcon.TipPractice },

            RinkEntry(WheelSlice.Rink1, "MAIN RINK", "/mainrink", "1", "The arena's own rink."),
            RinkEntry(WheelSlice.Rink2, "RINK 2", "/rink 2", "2", "Rink 2 and up. Each shows while it's open."),
            RinkEntry(WheelSlice.Rink3, "RINK 3", "/rink 3", "3", null),
            RinkEntry(WheelSlice.Rink4, "RINK 4", "/rink 4", "4", null),
            RinkEntry(WheelSlice.Rink5, "RINK 5", "/rink 5", "5", null),
            new Entry { Slice = WheelSlice.NewRink, Home = RinksPage, Name = "NEW RINK", Command = "/rink new",
                        Note = "Takes you to an empty practice rink.",
                        Label = CountLabel.None, Icon = WheelIcon.NewRink, Number = "+", Faint = true },
            new Entry { Slice = WheelSlice.TeleportCenter, Home = RinksPage, Name = "CENTRE ICE", Command = "/tp center",
                        Note = "Teleports you to centre ice.",
                        Label = CountLabel.None, Icon = WheelIcon.TeleportCenter },
            new Entry { Slice = WheelSlice.TeleportRedNet, Home = RinksPage, Name = "RED NET", Command = "/tp red",
                        Note = "Teleports you to the red net.",
                        Label = CountLabel.None, Icon = WheelIcon.TeleportRedNet },
            new Entry { Slice = WheelSlice.TeleportBlueNet, Home = RinksPage, Name = "BLUE NET", Command = "/tp blue",
                        Note = "Teleports you to the blue net.",
                        Label = CountLabel.None, Icon = WheelIcon.TeleportBlueNet },
        };

        private static Entry PropEntry(WheelSlice slice, string name, string command, string note, bool inTeamColors = false) =>
            new Entry { Slice = slice, Home = PropsPage, Name = name, Command = command, Note = note, Removable = true, Label = CountLabel.CountOfLimit,
                        InTeamColors = inTeamColors };

        private static Entry RinkEntry(WheelSlice slice, string name, string command, string number, string note) =>
            new Entry { Slice = slice, Home = RinksPage, Name = name, Command = command, Note = note, Label = CountLabel.Players, Icon = WheelIcon.Rink,
                        Number = number };

        // ------------------------------------------------------------------
        // The player's arrangement
        // ------------------------------------------------------------------

        /// <summary>The key the practice rinks share. How many there are changes as they open and close.</summary>
        private const string PracticeRinks = "PracticeRinks";

        /// <summary>In front of a PropType's name, the key of one of the game's own props.</summary>
        private const string GameKey = "Game";

        private static Dictionary<string, Entry[]> _entriesByKey;

        /// <summary>The game's player-spawnable props by key, from the catalogue as last seen.</summary>
        private static readonly Dictionary<string, Prop> _gameProps = new Dictionary<string, Prop>();
        private static readonly List<Prop> _seenCatalog = new List<Prop>();

        /// <summary>Everything that can be on the wheel and the page it comes on, in the order it comes.</summary>
        internal static IEnumerable<KeyValuePair<string, int>> HomeOrder()
        {
            UpdateGameProps();
            foreach (Prop prop in _seenCatalog)
                if (prop != null) yield return new KeyValuePair<string, int>(GameKey + prop.Type, PropsPage);

            string last = null;
            foreach (Entry entry in Entries)
            {
                if (entry.Key == last) continue;
                last = entry.Key;
                yield return new KeyValuePair<string, int>(last, entry.Home);
            }
        }

        /// <summary>False for something only another version, or a game that has not loaded its props, can show.</summary>
        internal static bool Knows(PropWheelPlan.Item item) => _gameProps.ContainsKey(item.Key) || EntriesOf(item).Length > 0;

        internal static string NameOf(PropWheelPlan.Item item)
        {
            if (_gameProps.TryGetValue(item.Key, out Prop prop)) return prop != null ? prop.DisplayName.ToUpperInvariant() : string.Empty;
            return item.Key == PracticeRinks ? "PRACTICE RINKS" : EntriesOf(item)[0].Name;
        }

        internal static string NoteOf(PropWheelPlan.Item item) =>
            _gameProps.ContainsKey(item.Key) ? "The game's own." : EntriesOf(item)[0].Note;

        private static readonly Entry[] NoEntries = new Entry[0];

        private static Entry[] EntriesOf(PropWheelPlan.Item item)
        {
            if (_entriesByKey == null)
            {
                _entriesByKey = new Dictionary<string, Entry[]>();
                foreach (Entry entry in Entries)
                    if (!_entriesByKey.ContainsKey(entry.Key)) _entriesByKey[entry.Key] = Array.FindAll(Entries, e => e.Key == entry.Key);
            }
            return _entriesByKey.TryGetValue(item.Key, out Entry[] found) ? found : NoEntries;
        }

        /// <summary>True when the game's list is not the one last seen.</summary>
        private static bool UpdateGameProps()
        {
            IReadOnlyList<Prop> game = PropCatalog.PlayerSpawnablePrefabs;
            bool same = game.Count == _seenCatalog.Count;
            for (int i = 0; same && i < game.Count; i++) same = ReferenceEquals(game[i], _seenCatalog[i]);
            if (same) return false;

            _seenCatalog.Clear();
            _gameProps.Clear();
            foreach (Prop prop in game)
            {
                _seenCatalog.Add(prop);
                if (prop != null) _gameProps[GameKey + prop.Type] = prop;
            }
            return true;
        }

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

                if (UpdateGameProps()) PropWheelPlan.AddMissing();
                UpdateTeam();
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
                entry.OtherStandIn = null;
                entry.Team = PlayerTeam.None;
                entry.HasModel = false;
            }
            if (_root != null)
            {
                try { UnityEngine.Object.Destroy(_root); } catch { }
                _root = null;
            }
            try { PropWheelModels.Dispose(); } catch { }
            PropWheelLayout.Forget();
            _wheel = null;
            _disabled = false;
            _offered = false;
            _middleFailed = false;
            _drawsProps = false;
            _arranged = false;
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
            Array.Clear(_pageOffered, 0, _pageOffered.Length);
            if (_offered)
            {
                foreach (PropWheelPlan.Item item in PropWheelPlan.Items)
                    if (!_pageOffered[item.Page] && HasSlices(item)) _pageOffered[item.Page] = true;
            }

            // Without the server, or with everything hidden, the wheel is the game's own page.
            if (OfferedPageCount == 0) _pageOffered[PropsPage] = true;

            if (!_pageOffered[_page]) _page = Array.IndexOf(_pageOffered, true);
        }

        /// <summary>
        /// The player has changed sides: swap the stand-ins that come in team colours. The other
        /// team's is kept, for a slot still showing it and for the way back.
        /// </summary>
        private static void UpdateTeam()
        {
            Player local = PlayerRegistry.LocalPlayer;
            if (local == null) return;
            PlayerTeam team = PracticeHelpers.GetPlayerTeam(local);
            if (team != PlayerTeam.Blue && team != PlayerTeam.Red) return;

            foreach (Entry entry in Entries)
            {
                if (!entry.InTeamColors || entry.Team == team) continue;
                Prop other = entry.OtherStandIn;
                entry.OtherStandIn = entry.StandIn;
                entry.StandIn = other;
                entry.Team = team;
            }
        }

        /// <summary>The item puts something on the wheel right now.</summary>
        private static bool HasSlices(PropWheelPlan.Item item)
        {
            if (item.Hidden) return false;
            if (_gameProps.TryGetValue(item.Key, out Prop prop)) return prop != null;
            foreach (Entry entry in EntriesOf(item))
                if (_state[(int)entry.Slice].Enabled) return true;
            return false;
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

        /// <summary>The page's slices, in the player's order.</summary>
        private static void BuildView(List<Prop> into)
        {
            into.Clear();
            if (_offered)
            {
                foreach (PropWheelPlan.Item item in PropWheelPlan.Items)
                {
                    if (item.Page != _page || !HasSlices(item)) continue;
                    if (_gameProps.TryGetValue(item.Key, out Prop prop))
                    {
                        into.Add(prop);
                        continue;
                    }
                    foreach (Entry entry in EntriesOf(item))
                    {
                        if (!_state[(int)entry.Slice].Enabled) continue;
                        Prop standIn = GetStandIn(entry);
                        if (standIn != null) into.Add(standIn);
                    }
                }
            }
            if (into.Count > 0 || _page != PropsPage) return;

            foreach (Prop prop in _seenCatalog)
                if (prop != null) into.Add(prop);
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
        // starts in and crosses on its way to a slice. On a page with props it works like one
        // more slice, for every prop at once:
        //
        //   * It reads "REMOVE ALL", and lights up like a slice while the pointer is in it.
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
        private const string MiddleText = "REMOVE ALL";

        /// <summary>The slot template's prompt as of this build. Read off a live slot once there is one.</summary>
        private const string PromptText = "{<Mouse>/rightButton} REMOVE ALL";

        // What the slot template calls its parts, and the classes RadialMenu and UIPropWheel give a slot.
        private const string NamePart = "Name";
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

            if (!_offered || !_drawsProps || !DrawsPages || !wheel.IsVisible || !EnsureMiddle(menu) || !Arrange(menu))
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
        /// in it stacks in the middle. Transparent itself, like a slot.
        ///
        /// EnableInClassList, not AddToClassList: binding AddToClassList against this Unity's
        /// UIElementsModule needs netstandard 2.1, which a net48 build does not have (CS1705).
        /// </summary>
        private static VisualElement NewSlotShell()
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
        private static void Unplace(VisualElement element)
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

        /// <summary>What is on the wheel now includes a prop, the game's or one of ours: the middle clears those.</summary>
        private static bool _drawsProps;

        /// <summary>PropWheelLayout places the slots on the wheel now, not the game.</summary>
        private static bool _arranged;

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

            bool arranged = false;
            _drawsProps = false;
            for (int i = 0; i < source.Count; i++)
            {
                Entry entry = EntryFor(source[i]);
                if (entry == null || entry.IsProp) _drawsProps = true;
                if (entry != null) arranged = true;
            }

            // The slots only ever lose some and gain some on the end. Anything else - a new
            // page, slots someone else drew or placed - starts again from nothing.
            if (_rendered == null || arranged != _arranged || !IsPrefixOf(_rendered, source))
                _clear.Invoke(slots, null);
            _arranged = arranged;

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
            PropWheelLayout.Forget();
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

            _toArrange.Clear();
            for (int i = 0; i < _rendered.Count; i++)
            {
                Entry entry = EntryFor(_rendered[i]);
                if (entry != null) PaintSlot(slots[i], entry, _state[(int)entry.Slice]);

                // The game's own props included, on both kinds of page.
                ModelPreview preview = slots[i].Q<ModelPreview>(PreviewPart);
                if (!_arranged) PropWheelFit.Track(slots[i], preview);
                else if (preview != null) _toArrange.Add(ToArrange(slots[i], preview, entry, _rendered[i]));
            }

            if (_arranged) PropWheelLayout.Track(menu, _toArrange);
            else PropWheelLayout.Forget();

            Array.Copy(_state, _painted, _state.Length);
        }

        private static readonly List<PropWheelLayout.Slot> _toArrange = new List<PropWheelLayout.Slot>();

        /// <summary>A slot for PropWheelLayout. No entry: it is one of the game's own props.</summary>
        private static PropWheelLayout.Slot ToArrange(VisualElement slot, ModelPreview preview, Entry entry, Prop prop) => new PropWheelLayout.Slot
        {
            Root = slot,
            Picture = preview,
            Name = slot.Q<Label>(NamePart),
            Label = slot.Q<Label>(CountPart),
            Prompt = slot.Q<ControlText>(PromptPart),
            LongestName = entry != null ? entry.LongestName : prop.DisplayName,
            HasLabel = entry == null || entry.Label != CountLabel.None,
            HasPrompt = entry == null || entry.Removable,
            Aspect = AspectOf(entry),
            Round = !IsWide(entry)
        };

        /// <summary>A picture of a rink, wider than it is tall. The others keep inside a circle.</summary>
        private static bool IsWide(Entry entry) => entry != null && entry.Home == RinksPage;

        private static float AspectOf(Entry entry) => IsWide(entry) ? PropWheelModels.RinksAspect : 1f;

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
            if (preview != null) PaintPicture(preview, entry, state.Active, name);
        }

        /// <summary>Set up a preview that has the entry's stand-in for its model.</summary>
        private static void PaintPicture(ModelPreview preview, Entry entry, bool active, Label name)
        {
            if (entry.HasModel)
            {
                // Set in the same render that made the slot, before it has a size to render at.
                WheelPicture picture = entry.Picture;
                if (picture.Fill > 0f)
                {
                    preview.Yaw = picture.Yaw;
                    preview.Pitch = picture.Pitch;
                    preview.Fill = picture.Fill;
                }

                if (entry.Faint) preview.style.unityBackgroundImageTintColor = new Color(1f, 1f, 1f, 0.5f);
                if (entry.Number != null)
                    WheelNumber.Ensure(preview, entry.Number, picture.Locate(Vector3.zero, PropWheelModels.RinksAspect), active);
                if (entry.Badge != WheelIcon.None) WheelIconElement.Ensure(preview, entry.Badge, active, name);
            }
            else if (entry.Icon != WheelIcon.None)
            {
                // Nothing to render: the stand-in has no model.
                if (preview.Prefab != null) preview.Prefab = null;
                WheelIconElement.Ensure(preview, entry.Icon, active, name);
            }
        }

        // ------------------------------------------------------------------
        // Pictures for the F3 menu
        // ------------------------------------------------------------------

        private static readonly FieldInfo SlotAssetField = AccessTools.Field(typeof(UIPropWheel), "slotAsset");

        /// <summary>
        /// The wheel can be drawn, and so can its slices' pictures. Not before: a stand-in is built
        /// once, from models that are only there to copy in a game.
        /// </summary>
        internal static bool CanMakePictures => _offered && !_disabled;

        /// <summary>
        /// The picture an item has on the wheel, <paramref name="height"/> tall. Null if there is none to be had.
        /// </summary>
        internal static VisualElement MakePicture(PropWheelPlan.Item item, float height)
        {
            if (!CanMakePictures) return null;

            Entry entry = null;
            if (!_gameProps.TryGetValue(item.Key, out Prop prop))
            {
                Entry[] entries = EntriesOf(item);
                if (entries.Length == 0) return null;
                entry = entries[0];
                prop = GetStandIn(entry);
            }
            if (prop == null) return null;

            // The slot template's own preview, for the angle it has. Any wheel in the scene has the template.
            UIPropWheel wheel = _wheel != null ? _wheel : UnityEngine.Object.FindAnyObjectByType<UIPropWheel>(FindObjectsInactive.Include);
            var template = wheel != null ? SlotAssetField?.GetValue(wheel) as VisualTreeAsset : null;
            ModelPreview preview = template != null ? template.Instantiate().Q<ModelPreview>(PreviewPart) : null;
            if (preview == null) return null;

            preview.RemoveFromHierarchy();
            float width = Mathf.Round(height * AspectOf(entry));
            IStyle style = preview.style;
            style.width = width;
            style.height = height;
            style.flexGrow = 0f;
            style.flexShrink = 0f;
            preview.Prefab = prop.gameObject;
            if (entry != null) PaintPicture(preview, entry, false, null);
            WheelNumber.Fit(preview, width * SmallNumber);
            return preview;
        }

        /// <summary>How much bigger a rink's number is, for the size of its picture, in the small pictures of the F3 menu.</summary>
        private const float SmallNumber = 1.7f;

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
        /// The prompt with <paramref name="verb"/> in place of the game's "Remove all", in the case
        /// the game wrote it in. A prompt without those words (another language, say) is left alone.
        /// </summary>
        private static string WithVerb(string prompt, string verb)
        {
            if (string.IsNullOrEmpty(prompt)) return prompt;
            foreach (string words in new[] { "Remove all", "Remove" })
            {
                int at = prompt.LastIndexOf(words, StringComparison.OrdinalIgnoreCase);
                if (at < 0) continue;

                string found = prompt.Substring(at, words.Length);
                string replacement = found == found.ToUpperInvariant() ? verb.ToUpperInvariant() : verb;
                return prompt.Substring(0, at) + replacement + prompt.Substring(at + words.Length);
            }
            return prompt;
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
                if (entry.IsProp)
                {
                    BuildModel(entry, parent);
                    built = true;
                }
                else
                {
                    built = PropWheelModels.Build(entry.Slice, parent, out entry.Picture);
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

        private static void BuildModel(Entry entry, Transform parent)
        {
            switch (entry.Slice)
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
                    MiniNetAsset.AddPreviewNet(parent, entry.Team == PlayerTeam.None ? (PlayerTeam?)null : entry.Team);
                    break;
            }
        }

        /// <summary>
        /// Draw the model at <paramref name="size"/> of the size the preview would give it.
        ///
        /// The preview frames the bounds of everything it copies, so a bigger box, with nothing
        /// in it to draw, makes the same model smaller. The box is the model's own bounds grown
        /// about their centre, so the model stays in the middle of its slice.
        /// </summary>
        private static void ShrinkInPreview(Transform parent, float size)
        {
            if (size <= 0f || size >= 1f) return;

            if (WheelPicture.TryGetBounds(parent, out Bounds bounds, out Material material))
                WheelPicture.AddBox(parent, bounds.center, bounds.extents / size, material);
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
    /// After the open wheel's own input each frame: the pager (page steps, its arrows), the
    /// middle's highlight and its right-click, and the prompt on the slice that is lit.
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

            try { PropWheelLayout.UpdatePrompts(); }
            catch (Exception ex) { PropWheelLayout.GiveUp(ex); }
        }
    }
}
