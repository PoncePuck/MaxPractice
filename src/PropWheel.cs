// PropWheel.cs - MaxPractice's practice props as slices on the game's prop wheel.
//
// The game's prop wheel (UIPropWheel - hold Use) offers the props in PropCatalog's
// player-spawnable list: its cone and its puck shooter. This adds four more after them -
// the passer, a line of frozen cones, a minefield and a mini net. The game's two stay
// exactly as they were.
//
// How:
//
//   * Each practice slice is a stand-in Prop: a hidden object carrying a Prop component
//     (what the wheel keys its slots on, names and counts) and a model (what the slot's
//     preview draws). It is never spawned and has no NetworkObject, and its PropType is a
//     value the game does not use.
//
//   * The stand-ins go on the end of PropCatalog's player-spawnable list - the list the
//     wheel draws - on this client only, and only while the server offers them (see
//     PropWheelNetwork: warmup, MaxPractice on the server, the feature switched on).
//     PropCatalog.GetPrefab reads a different list, so the server's prop spawner can never
//     be handed a stand-in, even on a host.
//
//   * Picking a slice raises OwnPropSpawnRequested with its type, which the local Player
//     would forward to the server as a game prop request. A prefix catches our types there
//     and sends the practice command instead, through the same chat request the F3 menu's
//     buttons use. At its limit the command takes the oldest set away to make room, as the
//     game does for its own props.
//
//   * Right-click on a slice, the wheel's "clear this kind", raises OwnPropKindDespawnRequested.
//     For our types that becomes a removal request for that kind (PropRemovalNetwork). Like
//     the game's, it is silent and has no cooldown, which the typed clear commands still have.
//
//   * The middle of the wheel, which picks nothing in the game, reads "Remove All". It lights
//     up like a slice under the pointer, shows a slice's right-click prompt, and right-click
//     there clears every prop the player has out, the game's and the practice ones. See
//     "The middle" below.
//
// The wheel keeps its slots in the order they were created and never reorders them,
// while a pick indexes the list itself. So the stand-ins only ever come out and go back as
// one block at the end, with the wheel re-rendered in between - adding or removing one in
// place could leave a slice picking its neighbour.

using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using UnityEngine.UIElements;
using ControlText = global::UI.ControlText;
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

        private sealed class Entry
        {
            public WheelSlice Slice;
            public string Name;
            public string SpawnCommand;
            public Prop StandIn;

            public PropType Type => (PropType)(FirstType + (int)Slice);
        }

        // Wheel order, after the game's own slices.
        private static readonly Entry[] Entries =
        {
            // "here" places (or moves) the machine at your blade without firing - a pick
            // from the wheel puts a prop down, the way the game's own slices do.
            new Entry { Slice = WheelSlice.Passer, Name = "Passer", SpawnCommand = "/pass here" },
            new Entry { Slice = WheelSlice.Cones, Name = "Frozen Cones", SpawnCommand = "/cones" },
            new Entry { Slice = WheelSlice.Minefield, Name = "Minefield", SpawnCommand = "/minefield" },
            new Entry { Slice = WheelSlice.MiniNet, Name = "Mini Net", SpawnCommand = "/mininet" },
        };

        private static readonly FieldInfo TypeField = AccessTools.Field(typeof(Prop), "type");
        private static readonly FieldInfo NameField = AccessTools.Field(typeof(Prop), "displayName");
        private static readonly FieldInfo LimitField = AccessTools.Field(typeof(Prop), "playerSpawnLimit");
        private static readonly FieldInfo ListField = AccessTools.Field(typeof(PropCatalog), "playerSpawnablePrefabs");
        private static readonly MethodInfo RenderMethod = AccessTools.Method(typeof(UIPropWheel), "Render");
        private static readonly MethodInfo MarkDirtyMethod = AccessTools.Method(typeof(UIView), "MarkDirty");

        private static GameObject _root;
        private static List<Prop> _list;
        private static UIPropWheel _wheel;
        private static bool _disabled;

        private static readonly List<Prop> _desired = new List<Prop>();
        private static readonly WheelSliceState[] _state = new WheelSliceState[PropWheelNetwork.SliceCount];
        private static readonly WheelSliceState[] _painted = new WheelSliceState[PropWheelNetwork.SliceCount];

        internal static bool IsPracticeType(PropType type)
        {
            int value = (int)type;
            return value >= FirstType && value < FirstType + Entries.Length;
        }

        /// <summary>Client-side, every frame: keep the wheel's practice slices in step with the server.</summary>
        internal static void Tick()
        {
            if (_disabled || !PropStyle.HasGraphics) return;

            try
            {
                _offered = PropWheelNetwork.TryGetLocalState(_state);

                // A closed wheel forgets a right-click on its middle, as the game forgets a
                // cleared slice. Its own try: trouble there turns off only the middle.
                if (_wheel == null || !_wheel.IsVisible)
                {
                    try { ResetMiddle(); }
                    catch (Exception ex) { MiddleFailed(ex); }
                }

                List<Prop> list = WheelList();
                if (list == null) return;

                _desired.Clear();
                if (_offered)
                {
                    foreach (Entry entry in Entries)
                    {
                        if (!_state[(int)entry.Slice].Enabled) continue;
                        Prop standIn = GetStandIn(entry);
                        if (standIn != null) _desired.Add(standIn);
                    }
                }

                if (!IsInPlace(list))
                {
                    Rebuild(list);
                }
                else if (_desired.Count > 0 && !SameCounts())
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
                _disabled = true;
                _offered = false;
                Debug.LogWarning("[MaxPractice] Prop wheel slices disabled: " + ex.Message);
                try { RemoveFromWheel(); } catch { }
                try { RemoveMiddle(); } catch { }
            }
        }

        /// <summary>Take the slices off the wheel and drop the stand-ins. Called on plugin disable.</summary>
        internal static void Dispose()
        {
            try { RemoveFromWheel(); } catch { }
            try { RemoveMiddle(); } catch { }

            foreach (Entry entry in Entries) entry.StandIn = null;
            if (_root != null)
            {
                try { UnityEngine.Object.Destroy(_root); } catch { }
                _root = null;
            }
            _wheel = null;
            _disabled = false;
            _offered = false;
            _middleFailed = false;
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
            if (!PropWheelNetwork.TryGetLocalState(_state) || !_state[(int)entry.Slice].Enabled) return;

            if (clear)
            {
                PropRemovalNetwork.RequestRemoveKind(entry.Slice);
                return;
            }

            try
            {
                EventManager.Trigger(new ChatMessageSendRequested(entry.SpawnCommand, false));
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[MaxPractice] Could not send {entry.SpawnCommand} from the prop wheel: {ex.Message}");
            }
        }

        // ------------------------------------------------------------------
        // The middle: remove everything
        // ------------------------------------------------------------------
        //
        // In the game the middle of the wheel picks nothing. It is the dead zone the pointer
        // starts in and crosses on its way to a slice. Here it works like one more slice, for
        // every prop at once:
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
        private const string NamePart = "Name";
        private const string PromptPart = "Remove";
        private const string SlotClass = "slot";
        private const string HoveredClass = "hovered";
        private const string SpawnedClass = "spawned";

        private static readonly FieldInfo IsOpenField = AccessTools.Field(typeof(UIPropWheel), "isOpen");
        private static readonly FieldInfo PointerMovedField = AccessTools.Field(typeof(UIPropWheel), "hasPointerMoved");
        private static readonly FieldInfo WedgesField = AccessTools.Field(typeof(RadialMenu), "wedges");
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

            if (!_offered || !wheel.IsVisible || !EnsureMiddle(menu) || !Arrange(menu))
            {
                ShowMiddle(false);
                return;
            }

            ShowMiddle(true);
            TakePromptFromSlot(menu);

            // The wheel's own rules for what is under the pointer: nothing until the pointer has
            // moved since the wheel opened, and the middle is the dead zone GetSliceAt turns down.
            bool open = IsOpenField == null || !(IsOpenField.GetValue(wheel) is bool isOpen) || isOpen;
            bool moved = PointerMovedField == null || !(PointerMovedField.GetValue(wheel) is bool hasMoved) || hasMoved;
            bool inside = open && moved && IsPointerInMiddle(wheel, menu);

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
            for (int i = 0; i < _state.Length; i++)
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

            // The slot classes, for the game's look. None of a slot's placement or size: the
            // parts stack in the middle of the disc. Transparent itself, like a slot.
            // EnableInClassList, not AddToClassList: binding AddToClassList against this Unity's
            // UIElementsModule needs netstandard 2.1, which a net48 build does not have (CS1705).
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
            if (lit && menu != null)
            {
                background = HoveredColorField != null && HoveredColorField.GetValue(menu) is Color hoveredColor
                    ? hoveredColor
                    : Color.white;
            }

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

        /// <summary>
        /// After the wheel reconciles its slots: write our own count into each practice
        /// slot. The wheel counts spawned game props of the slot's type, which for a stand-in
        /// is always zero - the real number is the server's (PropWheelNetwork).
        /// </summary>
        internal static void AfterRender(UIPropWheel wheel)
        {
            _wheel = wheel;

            var menu = wheel != null ? wheel.Menu : null;
            List<Prop> list = WheelList();
            if (menu == null || list == null) return;

            VisualElement slots = menu.contentContainer;
            if (slots == null || slots.childCount != list.Count) return;

            for (int i = 0; i < list.Count; i++)
            {
                Entry entry = EntryFor(list[i]);
                if (entry == null) continue;

                WheelSliceState state = _state[(int)entry.Slice];
                VisualElement slot = slots[i];

                Label count = slot.Q<Label>("Count");
                if (count != null) count.text = $"{state.Count}/{state.Limit}";
                slot.EnableInClassList("spawned", state.Count > 0);
            }

            Array.Copy(_state, _painted, _state.Length);
        }

        private static bool SameCounts()
        {
            for (int i = 0; i < _state.Length; i++)
            {
                if (_state[i].Count != _painted[i].Count || _state[i].Limit != _painted[i].Limit) return false;
            }
            return true;
        }

        /// <summary>True when the list ends with exactly the slices we want, in order, and has none elsewhere.</summary>
        private static bool IsInPlace(List<Prop> list)
        {
            int ours = 0;
            for (int i = 0; i < list.Count; i++)
                if (EntryFor(list[i]) != null) ours++;
            if (ours != _desired.Count) return false;

            int start = list.Count - _desired.Count;
            for (int i = 0; i < _desired.Count; i++)
                if (!ReferenceEquals(list[start + i], _desired[i])) return false;
            return true;
        }

        /// <summary>
        /// Out as a block, a render, back as a block, another render. The first render drops
        /// every practice slot and leaves the game's where they are; the second appends ours
        /// in list order - so slot i is list[i] again, which is what a pick relies on.
        /// </summary>
        private static void Rebuild(List<Prop> list)
        {
            list.RemoveAll(p => EntryFor(p) != null);
            RenderWheelNow();
            list.AddRange(_desired);
            RenderWheelNow();
            MarkWheelDirty();
        }

        private static void RemoveFromWheel()
        {
            List<Prop> list = WheelList();
            if (list == null) return;
            if (list.RemoveAll(p => EntryFor(p) != null) > 0)
            {
                RenderWheelNow();
                MarkWheelDirty();
            }
        }

        /// <summary>
        /// Reconcile the wheel's slots against the list right now. Only matters once the wheel
        /// has rendered (it is captured in AfterRender): before that it has no slots to get
        /// out of order, and its first render builds them all from the list as it stands.
        /// </summary>
        private static void RenderWheelNow()
        {
            if (_wheel == null || !_wheel.IsInitialized || RenderMethod == null) return;
            RenderMethod.Invoke(_wheel, null);
        }

        private static void MarkWheelDirty()
        {
            if (_wheel == null || MarkDirtyMethod == null) return;
            MarkDirtyMethod.Invoke(_wheel, null);
        }

        private static List<Prop> WheelList()
        {
            if (_list == null && ListField != null) _list = ListField.GetValue(null) as List<Prop>;
            return _list;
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
        /// Build a slice's stand-in on first use - in a game scene, by now, so the model can be
        /// copied from the game's own props.
        ///
        /// It has to be an ACTIVE object: the wheel's preview copies the model out with
        /// GetComponentsInChildren&lt;MeshFilter&gt;(), which skips inactive objects. So it
        /// stays active, far below the rink, with forceRenderingOff on every renderer - the
        /// copy the preview makes has its own renderers, which draw normally.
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

            BuildModel(entry.Slice, go.transform);
            foreach (Renderer r in go.GetComponentsInChildren<Renderer>(true))
                r.forceRenderingOff = true;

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

    /// <summary>Picks the wheel's count labels up after every slot reconcile.</summary>
    [HarmonyPatch(typeof(UIPropWheel), "Render")]
    internal static class PropWheelRenderPatch
    {
        private static void Postfix(UIPropWheel __instance)
        {
            try { PropWheel.AfterRender(__instance); }
            catch { }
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

    /// <summary>After the open wheel's own input each frame: the middle's highlight and its right-click.</summary>
    [HarmonyPatch(typeof(UIPropWheel), "UpdateOpen")]
    internal static class PropWheelMiddlePatch
    {
        private static void Postfix(UIPropWheel __instance)
        {
            try { PropWheel.AfterUpdateOpen(__instance); }
            catch (Exception ex) { PropWheel.MiddleFailed(ex); }
        }
    }
}
