// MaxPracticeUI.cs - F3 practice menu.
//
// Looks like one of the game's own windows: its glass (Glass.cs), square corners, its font, text
// sizes and keycaps, tabs and buttons that go white under the pointer, and the game's own dimming
// and fade behind it. What is open, on or bound is in the mod's red. It keeps to its own layout: a
// centred panel with a title and search on top, four tabs, a scrolling list of sections, and two
// buttons underneath. The Prop Wheel tab is in MaxPracticeUI.Wheel.cs.
//
// Opens on F3. The old PonceMods.Shared.ModMenuHub registration is gone - this
// panel is the only way in, so it owns its own cursor and player-input handling.
//
// Content is organised by what you're trying to do rather than by mechanism: each
// command is a fixed row carrying its own description and its own keys, so
// the separate "Help" tab that used to restate the same list is no longer needed.

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UIElements;
using UITK = UnityEngine.UIElements;

namespace MaxPractice
{
    public partial class MaxPracticeUI : MonoBehaviour
    {
        // The game's window spacing: 16 inside an edge, 8 between things.
        private const float Pad = 16f, Gap = 8f;

        /// <summary>How much of a switched-off button shows.</summary>
        private const float Off = 0.5f;

        /// <summary>A row in the Binds list with the pointer on it: enough to follow it across to its buttons.</summary>
        private static readonly Color FilmLifted = new Color(1f, 1f, 1f, 0.14f);

        private const string CoffeePage = "https://buymeacoffee.com/amikiir";

        // ------------------------------------------------------------------
        // Command catalogue
        // ------------------------------------------------------------------

        private sealed class CmdDef
        {
            public string Name;
            public string Command;
            public string Detail;
            public Func<bool> ServerEnabled;   // null = the server can't switch it off
            public bool HasPassSpeed;          // carries the pass speed stepper
        }

        private sealed class CmdGroup
        {
            public string Title;
            public string Subtitle;
            public CmdDef[] Items;
            public string Footnote;   // credit / caveat printed under the group's rows
        }

        private static MaxPractice.ModConfig Cfg => ConfigManager.Config;

        private static readonly CmdGroup[] CATALOGUE =
        {
            new CmdGroup
            {
                Title = "Puck spawning",
                Items = new[]
                {
                    new CmdDef { Name = "Spawn puck", Command = "/s", Detail = "Spawn a puck above your stick.", ServerEnabled = () => Cfg.EnableSpawnPuck },
                    new CmdDef { Name = "Backpass", Command = "/backpass", Detail = "Spawn a puck behind you that passes onto your stick.", ServerEnabled = () => Cfg.EnableBackpass },
                    new CmdDef { Name = "Pass", Command = "/pass", Detail = "Set a pass position with your blade. A puck shooter appears there and feeds you. Run again to fire one. Passes come at the speed set here.", ServerEnabled = () => Cfg.EnablePass, HasPassSpeed = true },
                    new CmdDef { Name = "Clear pass", Command = "/unpass", Detail = "Forget the pass position and remove the shooter.", ServerEnabled = () => Cfg.EnablePass },
                    new CmdDef { Name = "Pop", Command = "/pop", Detail = "Pop the last puck you touched straight up.", ServerEnabled = () => Cfg.EnablePop },
                }
            },
            new CmdGroup
            {
                Title = "Stickhandling",
                Subtitle = "Frozen cones you can skate and stickhandle around. They stop pucks, not you.",
                Items = new[]
                {
                    new CmdDef { Name = "Cones", Command = "/cones", Detail = "Five cones in a line in front of you.", ServerEnabled = () => Cfg.EnableCones },
                    new CmdDef { Name = "Minefield", Command = "/minefield", Detail = "Ten cones scattered around you.", ServerEnabled = () => Cfg.EnableMinefield },
                    new CmdDef { Name = "Clear cones", Command = "/clearcones", Detail = "Remove your cones and reset the use counter." },
                    new CmdDef { Name = "Clear minefield", Command = "/clearminefield", Detail = "Remove your scattered cones." },
                }
            },
            new CmdGroup
            {
                Title = "Shooting",
                Subtitle = "A net to shoot at, one per player.",
                Items = new[]
                {
                    new CmdDef { Name = "Mini net", Command = "/mininet", Detail = "Drop a small net ahead of you to shoot at. Run it again to move it.", ServerEnabled = () => Cfg.EnableMiniNet },
                    new CmdDef { Name = "Clear mini net", Command = "/clearmininet", Detail = "Take your net away.", ServerEnabled = () => Cfg.EnableMiniNet },
                }
            },
            new CmdGroup
            {
                Title = "Drills",
                Items = new[]
                {
                    new CmdDef { Name = "Save practice", Command = "/saveprac", Detail = "Two minutes of shots at varying angles, speeds and targets. Goalies only.", ServerEnabled = () => Cfg.EnableSavePrac },
                    new CmdDef { Name = "Stop save practice", Command = "/stopsaveprac", Detail = "End the drill early.", ServerEnabled = () => Cfg.EnableSavePrac },
                    new CmdDef { Name = "Tip practice", Command = "/tipprac", Detail = "Pucks fly through your crease for you to redirect.", ServerEnabled = () => Cfg.EnableTipPrac },
                    new CmdDef { Name = "Stop tip practice", Command = "/stoptipprac", Detail = "End the drill early.", ServerEnabled = () => Cfg.EnableTipPrac },
                    new CmdDef { Name = "AI goalie", Command = "/dummy", Detail = "Spawn an AI goalie for your team.", ServerEnabled = () => Cfg.EnableDummy },
                    new CmdDef { Name = "Vote for AI goalies", Command = "/votegoalies", Detail = "Majority vote to fill empty goalie slots for the rest of the session.", ServerEnabled = () => Cfg.EnableGoalieVoting },
                }
            },
            new CmdGroup
            {
                Title = "Practice sheets",
                Subtitle = "Extra copies of the rink, built when someone asks for one and taken down once they're empty.",
                Items = new[]
                {
                    new CmdDef { Name = "Rink list", Command = "/rinks", Detail = "Show every practice rink and who's on it.", ServerEnabled = () => Cfg.EnableRinkSheets },
                    new CmdDef { Name = "New rink", Command = "/rink new", Detail = "Move to an empty practice rink. If there isn't one yet, the server builds it.", ServerEnabled = () => Cfg.EnableRinkSheets },
                    new CmdDef { Name = "Join rink 2", Command = "/rink 2", Detail = "Join a specific rink by number. Rink 1 is the arena's own.", ServerEnabled = () => Cfg.EnableRinkSheets && Cfg.MaxRinkSheets >= 2 },
                    new CmdDef { Name = "Join rink 3", Command = "/rink 3", Detail = "Join the third sheet. The server builds it on demand like the rest.", ServerEnabled = () => Cfg.EnableRinkSheets && Cfg.MaxRinkSheets >= 3 },
                    new CmdDef { Name = "Back to main", Command = "/mainrink", Detail = "Return to the arena rink.", ServerEnabled = () => Cfg.EnableRinkSheets },
                },
                Footnote = "Dalf worked the rink cloning out first in Puck-MultiSheet, and we learned it " +
                           "from his code. Thanks, Dalf: github.com/Dalfan4Puck/Puck-MultiSheet",
            },
            new CmdGroup
            {
                Title = "Teleports",
                Subtitle = "Jump to a spot on the rink you're standing on.",
                Items = new[]
                {
                    new CmdDef { Name = "Centre ice", Command = "/tp center", Detail = "Centre ice, facing the net you shoot at.", ServerEnabled = () => Cfg.EnableTeleport },
                    new CmdDef { Name = "Red net", Command = "/tp red", Detail = "The red net: the crease if you're a goalie, the slot if you're a skater.", ServerEnabled = () => Cfg.EnableTeleport },
                    new CmdDef { Name = "Blue net", Command = "/tp blue", Detail = "The blue net: the crease if you're a goalie, the slot if you're a skater.", ServerEnabled = () => Cfg.EnableTeleport },
                }
            },
            new CmdGroup
            {
                Title = "Traffic",
                Subtitle = "Record a skating line, then replay it as an AI skater to work around.",
                Items = new[]
                {
                    new CmdDef { Name = "Record traffic", Command = "/recordtraffic", Detail = "Start recording your movement.", ServerEnabled = () => Cfg.EnableTraffic },
                    new CmdDef { Name = "Stop recording", Command = "/stoprecord", Detail = "Save what you just skated.", ServerEnabled = () => Cfg.EnableTraffic },
                    new CmdDef { Name = "Spawn traffic", Command = "/traffic", Detail = "Spawn an AI skater. It plays back your recording if you have one.", ServerEnabled = () => Cfg.EnableTraffic },
                    new CmdDef { Name = "Clear traffic", Command = "/cleartraffic", Detail = "Remove all of your traffic.", ServerEnabled = () => Cfg.EnableTraffic },
                }
            },
            new CmdGroup
            {
                Title = "Stick taps",
                Subtitle = "Tap your stick on the ice three times to fire these. Handy when you can't reach the keyboard.",
                Items = new[]
                {
                    new CmdDef { Name = "Tap to pass", Command = "/tappass", Detail = "Pass from your saved pass position, at your pass speed.", ServerEnabled = () => Cfg.EnableTapCommands },
                    new CmdDef { Name = "Tap to spawn", Command = "/tapspawn", Detail = "Spawn a puck above your stick.", ServerEnabled = () => Cfg.EnableTapCommands },
                    new CmdDef { Name = "Tap to yoyo", Command = "/tapyoyo", Detail = "Yoyo-return the last puck you shot.", ServerEnabled = () => Cfg.EnableTapCommands },
                    new CmdDef { Name = "Tap to backpass", Command = "/tapbackpass", Detail = "Backpass to yourself.", ServerEnabled = () => Cfg.EnableTapCommands },
                }
            },
            new CmdGroup
            {
                Title = "Utilities",
                Items = new[]
                {
                    new CmdDef { Name = "Yoyo", Command = "/yoyo", Detail = "After shooting, yank your stick back to magnetically return the puck.", ServerEnabled = () => Cfg.EnableYoyo },
                    new CmdDef { Name = "Infinite stamina", Command = "/infinitestamina", Detail = "Toggle infinite stamina for yourself.", ServerEnabled = () => Cfg.EnableInfiniteStamina },
                    new CmdDef { Name = "Clear pucks", Command = "/clearpucks", Detail = "Clear loose pucks but keep one near each player." },
                    new CmdDef { Name = "Clear everything", Command = "/clearall", Detail = "Pucks, cones, traffic, AI goalies. All of it." },
                    new CmdDef { Name = "Print commands", Command = "/practice", Detail = "Dump the full command list into chat." },
                }
            },
        };

        // ------------------------------------------------------------------
        // State
        // ------------------------------------------------------------------

        private enum UiTab { Actions, Commands, Wheel, Server }

        // The game UI root the panel was built under. UIManager replaces it when the UI
        // reloads, which orphans everything we added to the old one.
        private UITK.VisualElement _root;
        private UITK.VisualElement _panel;
        private UITK.VisualElement _backdrop;
        private UITK.ScrollView _actionsBody;
        private UITK.ScrollView _commandsBody;
        private UITK.ScrollView _serverBody;
        private UITK.VisualElement _captureOverlay;
        private UITK.Label _captureTitle;
        private UITK.Label _captureLabel;
        private UITK.VisualElement _captureKeys;
        private UITK.Button _clearBinds, _resetWheel;

        private UiTab _activeTab = UiTab.Actions;

        /// <summary>An Actions-tab button, and the line in it that shows its keys, or its command without any.</summary>
        private sealed class ActionTile
        {
            public string Command;
            public UITK.Button Button;
            public UITK.VisualElement Line;
            public Face Face;
        }

        private readonly List<ActionTile> _actionTiles = new List<ActionTile>();

        // ------------------------------------------------------------------
        // Search
        //
        // A field in the header, every row tagged with the text it can be found by, and a
        // filter pass that hides rows, then hides any section left with nothing in it.
        //
        // The index is rebuilt with the bodies on every open (ShowUI clears it first), so it
        // never holds a VisualElement from a previous visit.
        // ------------------------------------------------------------------
        private sealed class SearchTarget
        {
            public UITK.VisualElement Element;   // the row or tile to show or hide
            public UITK.VisualElement Section;   // the section box it sits in
            public string Haystack;              // lower-cased, matched with Contains
        }

        private readonly List<SearchTarget> _searchTargets = new List<SearchTarget>();
        private readonly List<UITK.VisualElement> _searchSections = new List<UITK.VisualElement>();

        /// <summary>Intro blurbs - hidden while a query is active so results are not buried.</summary>
        private readonly List<UITK.VisualElement> _searchChrome = new List<UITK.VisualElement>();

        /// <summary>One line in each body, shown when a query finds nothing there.</summary>
        private readonly List<UITK.VisualElement> _searchMisses = new List<UITK.VisualElement>();

        // Reused by the filter pass so a keystroke does not allocate.
        private readonly HashSet<UITK.VisualElement> _sectionsWithMatch = new HashSet<UITK.VisualElement>();

        private UITK.TextField _searchField;
        private string _searchQuery = string.Empty;

        private bool _isVisible;

        /// <summary>
        /// True while the panel is up and therefore owns the keyboard.
        ///
        /// Static because the thing that needs to read it is <see cref="MenuInputBlock"/>,
        /// the UIView that stands in for this panel in the game's view list and so
        /// decides whether the mouse is required, game input is blocked and Esc is taken. Kept in lockstep with
        /// <c>_isVisible</c> by <see cref="ShowUI"/> / <see cref="HideUI"/>, and
        /// force-cleared in <see cref="OnDestroy"/> so a mod reload can't strand the
        /// game with chat permanently blocked.
        /// </summary>
        internal static bool MenuOwnsKeyboard { get; private set; }

        private bool _savedCursorState;
        private CursorLockMode _prevLockState = CursorLockMode.None;
        private bool _prevCursorVisible;

        private bool _isCapturing;
        private UITK.Button _captureButton;
        private Face _captureFace;
        private Action<string> _captureCommit;
        private bool _captureStarted;
        private float _captureWindowEnd;
        private float _captureLastBestAt;
        private int _captureBestWeight;
        private MaxPracticeKeybindManager.KeyChord _captureBestChord;

        /// <summary>What a rebind changes on a row of the Binds tab.</summary>
        private sealed class BindRow
        {
            public string Command;
            public UITK.VisualElement Keys;
            public UITK.Button Clear;
        }

        private readonly List<BindRow> _bindRows = new List<BindRow>();

        // ------------------------------------------------------------------
        // Pass speed
        //
        // The stepper on the Actions and Binds tabs. The value is this player's own and is
        // saved with their binds; the server only learns it by being sent "/pass <speed>",
        // which sets the speed and does nothing else.
        //
        // Two things keep the menu and the server telling the same story:
        //
        //   A change is sent a moment after the last click rather than on each one, so
        //   stepping from 22 to 30 is one command and one line of chat, not eight.
        //
        //   The server forgets the speed when the player disconnects, and a server joined
        //   later never heard it. So the menu remembers whether THIS connection has been
        //   told, and if not, sends the speed just ahead of the first pass command it is
        //   asked to send. Not while the value is normal: that is what a server starts
        //   everyone on, so there is nothing to say, and a player who has never touched
        //   the stepper sends nothing they did not ask for.
        // ------------------------------------------------------------------
        private sealed class PassSpeedStepper
        {
            public UITK.Label Value;
            public UITK.Button Minus;
            public UITK.Button Plus;
        }

        private readonly List<PassSpeedStepper> _passSteppers = new List<PassSpeedStepper>();

        private const float PassSpeedSendDelay = 0.6f;
        private bool _passSpeedSendPending;
        private float _passSpeedSendAt;
        private bool _passSpeedSynced;

        // ------------------------------------------------------------------
        // Lifecycle
        // ------------------------------------------------------------------

        private void Start()
        {
            try { MaxPracticeKeybindManager.Initialize(); }
            catch (Exception e) { Debug.LogError("[MaxPractice] Keybind init failed: " + e); }
        }

        private void OnDestroy()
        {
            // Unconditionally, and first: this runs on mod disable and on session end, and
            // a stuck `true` here would leave the player unable to open chat at all with no
            // panel on screen to explain why.
            MenuOwnsKeyboard = false;

            // A stepper change still waiting out its delay is at least kept on disk. It is
            // not sent: there may be no session left to send it to, and the next one is told
            // before its first pass either way.
            if (_passSpeedSendPending)
            {
                _passSpeedSendPending = false;
                try { MaxPracticeKeybindManager.SaveConfig(); } catch { }
            }

            // No-op when the game owns the cursor (see ShowUI): with MenuOwnsKeyboard
            // cleared, MenuInputBlock stops capturing and the game recomputes on its own.
            RestoreCursor();

            if (_backdrop != null) _backdrop.RemoveFromHierarchy();
            if (_panel != null) _panel.RemoveFromHierarchy();
            if (_captureOverlay != null) _captureOverlay.RemoveFromHierarchy();
        }

        public void ToggleUI()
        {
            if (_isVisible) HideUI();
            else ShowUI();
        }

        private void ShowUI()
        {
            DiscardOrphanedUI();
            if (_panel == null) CreateUI();
            if (_panel == null) return;

            // Mouse and input capture are the game's job now: MenuInputBlock is a
            // registered UIView that reports itself visible while MenuOwnsKeyboard is set
            // (below), and UIManager derives "mouse required / game input blocked" from
            // that every frame. ApplicationManager then shows the cursor, and locks it
            // again by itself once we close - unless another view still wants it.
            //
            // Only if that view never got attached do we fall back to driving the cursor
            // by hand, remembering what to put back.
            if (!MenuInputBlock.IsAttached)
            {
                _prevLockState = UnityEngine.Cursor.lockState;
                _prevCursorVisible = UnityEngine.Cursor.visible;
                _savedCursorState = true;
                UnityEngine.Cursor.lockState = CursorLockMode.None;
                UnityEngine.Cursor.visible = true;
            }

            // Rebuild on open: the config can be reloaded between visits, and the
            // enabled/disabled state is baked into the rows and tiles.
            //
            // The search index points at the elements those rebuilds are about to throw
            // away, so it has to be dropped first. The builders below refill it.
            ResetSearchIndex();
            _passSteppers.Clear();
            BuildActionsBody();
            BuildCommandsBody();
            BuildWheelBody();
            BuildServerBody();
            RefreshBinds();
            RefreshPassSteppers();

            // The query survives between visits (the field keeps its text - CreateUI runs
            // once), so the rebuilt rows have to be put through it again or an open panel
            // would show everything while the field still reads as filtered.
            ApplySearchFilter();

            foreach (Face face in _lasting) face.Reset();

            // The game darkens the rink behind the panel, as it does behind its own windows, for
            // as long as MenuInputBlock says so. Without that view the backdrop does it.
            _backdrop.style.backgroundColor = MenuInputBlock.IsAttached ? Color.clear : new Color(0f, 0f, 0f, 0.6f);
            _backdrop.style.display = UITK.DisplayStyle.Flex;
            _backdrop.BringToFront();
            _panel.BringToFront();
            SetPanelShown(true);
            _isVisible = true;
            MenuOwnsKeyboard = true;

            // Chat may already have been open when F3 was pressed. Blocking the open
            // action from here on isn't enough on its own - the text field would keep
            // focus and eat every keystroke aimed at the panel.
            CloseGameChat();
        }

        private void HideUI()
        {
            if (_panel == null) return;
            if (_isCapturing) CancelCapture();
            CancelDrag();

            // Closing the menu is as good as the delay running out.
            FlushPassSpeed();

            _backdrop.style.display = UITK.DisplayStyle.None;
            SetPanelShown(false);
            _isVisible = false;
            MenuOwnsKeyboard = false;

            // Nothing to hand back when the game owns the cursor: MenuInputBlock stops
            // capturing now that MenuOwnsKeyboard is clear, and the game re-derives the
            // mouse requirement from whatever views are still up. That is also what makes
            // Esc safe - if the pause menu opened in the same frame it keeps the cursor.
            RestoreCursor();
        }

        /// <summary>
        /// Drop a panel that was built under a UI root the game has since replaced.
        /// UIManager swaps RootVisualElement when its UI reloads; our elements stay parented
        /// to the old tree, so they would "show" without ever being drawn. Clearing _panel
        /// makes the next ShowUI build a fresh one under the live root.
        /// </summary>
        private void DiscardOrphanedUI()
        {
            if (_panel == null) return;

            UITK.VisualElement liveRoot = null;
            try { liveRoot = Game.UIManager != null ? Game.UIManager.RootVisualElement : null; }
            catch { }

            bool orphaned = _panel.panel == null || (liveRoot != null && !ReferenceEquals(liveRoot, _root));
            if (!orphaned) return;

            try { _backdrop?.RemoveFromHierarchy(); } catch { }
            try { _panel.RemoveFromHierarchy(); } catch { }
            try { _captureOverlay?.RemoveFromHierarchy(); } catch { }
            _backdrop = null;
            _panel = null;
            _captureOverlay = null;
            _fade = null;
            _root = null;
            _bindRows.Clear();
            ForgetWheelRows();
        }

        private void RestoreCursor()
        {
            if (!_savedCursorState) return;
            UnityEngine.Cursor.lockState = _prevLockState;
            UnityEngine.Cursor.visible = _prevCursorVisible;
            _savedCursorState = false;
        }

        private void Update()
        {
            TickPassSpeed();

            if (!_isVisible && !_isCapturing)
            {
                ProcessKeybindInputs();

                var hk = Keyboard.current;
                if (hk != null && !IsChatOpen() && hk.f3Key.wasPressedThisFrame)
                {
                    ShowUI();
                    return;
                }
            }

            if (!_isVisible) return;

            // The game replaced its UI root while we were open: the panel is gone from
            // the screen but would still be holding the mouse and the keyboard.
            if (_panel == null || _panel.panel == null)
            {
                if (_isCapturing) CancelCapture();
                CancelDrag();
                _isVisible = false;
                MenuOwnsKeyboard = false;
                RestoreCursor();
                return;
            }

            UpdateWheelTab();

            var kb = Keyboard.current;
            if (kb == null && !_isCapturing) return;

            if (_isCapturing)
            {
                if (kb != null && kb.escapeKey.wasPressedThisFrame)
                {
                    CancelCapture();
                    return;
                }

                if (!_captureStarted)
                {
                    if (AnyInputPressedThisFrame())
                    {
                        _captureStarted = true;
                        _captureWindowEnd = Time.unscaledTime + 1.0f;
                        if (_captureLabel != null)
                            _captureLabel.text = CaptureRelease;
                    }
                }

                if (_captureStarted)   // from the very frame the key went down: a tap can be over by the next
                {
                    var chord = SnapshotCurrentChord();
                    bool any = (chord.Keys != null && chord.Keys.Length > 0) || chord.Ctrl || chord.Shift || chord.Alt;
                    if (any)
                    {
                        int w = ChordWeight(chord);
                        if (w > _captureBestWeight)
                        {
                            _captureBestChord = chord;
                            _captureBestWeight = w;
                            _captureLastBestAt = Time.unscaledTime;
                            ShowCaptured(chord);
                        }
                    }

                    // The capture arms on ANY input, but only keys that pass IsAllowedKey can
                    // form a chord - so starting it with an unbindable key left _captureBestWeight
                    // at -1, which the exit test below requires to be >= 0. The capture then sat
                    // there re-snapshotting every frame, showing "Release to confirm" while
                    // nothing could ever confirm it, until the player found Escape. Re-arm when
                    // it is let go, or the window closes, with nothing usable, and say why.
                    bool allReleased = !HasAnyInputDown();
                    if (_captureBestWeight < 0 && (allReleased || Time.unscaledTime >= _captureWindowEnd))
                    {
                        _captureStarted = false;
                        if (_captureLabel != null)
                            _captureLabel.text = "That key can't be bound. Try another one.";
                        return;
                    }

                    // A key settles it at once. A modifier on its own is left time for the key that
                    // goes with it: Shift, then G, is two presses a moment apart.
                    if (_captureBestWeight >= 0 &&
                        (allReleased || Time.unscaledTime >= _captureWindowEnd ||
                         (_captureBestChord.Keys.Length > 0 && Time.unscaledTime - _captureLastBestAt > 0.15f)))
                    {
                        FinishCapture(MaxPracticeKeybindManager.ChordToString(_captureBestChord));
                        return;
                    }
                }
            }
            else if (kb != null)
            {
                if (kb.escapeKey.wasPressedThisFrame || kb.f3Key.wasPressedThisFrame)
                {
                    HideUI();
                    return;
                }
            }

            if (UnityEngine.Cursor.lockState != CursorLockMode.None)
                UnityEngine.Cursor.lockState = CursorLockMode.None;
            if (!UnityEngine.Cursor.visible)
                UnityEngine.Cursor.visible = true;
        }

        // ------------------------------------------------------------------
        // Panel construction
        // ------------------------------------------------------------------

        private void CreateUI()
        {
            try
            {
                // UIManager renders through a PanelRenderer now and publishes the root it
                // was handed; there is no UIDocument to go through. Null until the game's
                // UI has loaded - ShowUI simply tries again on the next F3.
                var uiMgr = Game.UIManager;
                var root = uiMgr != null ? uiMgr.RootVisualElement : null;
                if (root == null) return;
                _root = root;
                _lasting.Clear();

                // Behind the panel: a click out here closes it. The darkening is the game's own
                // (MenuInputBlock.DimsScene); see ShowUI for when it isn't there.
                _backdrop = new UITK.VisualElement { name = "MaxPractice_Backdrop" };
                Cover(_backdrop);
                _backdrop.style.display = UITK.DisplayStyle.None;
                _backdrop.RegisterCallback<UITK.PointerUpEvent>(_ => HideUI());
                root.Add(_backdrop);

                _panel = new UITK.VisualElement { name = "MaxPractice_Panel" };
                Glass.Make(_panel);
                var ps = _panel.style;
                ps.position = UITK.Position.Absolute;
                ps.left = UITK.Length.Percent(50f);
                ps.top = UITK.Length.Percent(50f);
                ps.translate = new UITK.Translate(UITK.Length.Percent(-50f), UITK.Length.Percent(-50f));
                ps.width = Mathf.Clamp(Mathf.RoundToInt(Screen.width * 0.58f), 720, 1040);
                ps.height = UITK.Length.Percent(78f);
                ps.flexDirection = UITK.FlexDirection.Column;
                ps.display = UITK.DisplayStyle.None;
                // Clicks inside the panel must not reach the backdrop's close handler.
                _panel.RegisterCallback<UITK.PointerUpEvent>(e => e.StopPropagation());
                root.Add(_panel);

                // Title block and search share one row, bottom-aligned: the title column takes
                // the slack and the search keeps its width on the right.
                var header = MakeHeader();
                _panel.Add(header);

                var titles = new UITK.VisualElement();
                titles.style.flexGrow = 1f;
                titles.style.flexShrink = 1f;
                titles.style.minWidth = 0f;
                titles.Add(MakeText("MAX PRACTICE", Glass.Heading, Glass.RedText));
                titles.Add(MakeText("F3 to toggle  ·  Esc to close", Glass.Small, Glass.Muted));
                header.Add(titles);
                header.Add(BuildSearchBar());

                var tabBar = new UITK.VisualElement();
                tabBar.style.flexDirection = UITK.FlexDirection.Row;
                tabBar.style.flexShrink = 0f;
                tabBar.style.marginLeft = tabBar.style.marginRight = tabBar.style.marginTop = Pad;
                _panel.Add(tabBar);

                tabBar.Add(MakeTab("Actions", UiTab.Actions));
                tabBar.Add(MakeTab("Binds", UiTab.Commands));
                tabBar.Add(MakeTab("Prop wheel", UiTab.Wheel));
                tabBar.Add(MakeTab("Server", UiTab.Server));

                _actionsBody = MakeBody();
                _commandsBody = MakeBody();
                _wheelBody = MakeBody();
                _serverBody = MakeBody();
                _panel.Add(_actionsBody);
                _panel.Add(_commandsBody);
                _panel.Add(_wheelBody);
                _panel.Add(_serverBody);

                // The bodies are deliberately left empty here. CreateUI has exactly one
                // caller - ShowUI, immediately before it fills them itself so the rows pick up
                // any config reloaded since the last visit - so building them here only ever
                // produced a full set of rows and tiles that were thrown away microseconds
                // later on the very first F3 press.

                var footer = new UITK.VisualElement();
                footer.style.flexDirection = UITK.FlexDirection.Row;
                footer.style.flexShrink = 0f;
                SetPadding(footer, Pad, Pad);
                _panel.Add(footer);

                // By itself on the left, the rest on the right.
                UITK.Button coffee = MakeFooterButton("Coffee?", Glass.Film, true, () => Application.OpenURL(CoffeePage));
                coffee.style.marginLeft = 0f;
                coffee.style.marginRight = UITK.StyleKeyword.Auto;
                footer.Add(coffee);

                _clearBinds = MakeFooterButton("Clear all binds", Glass.Film, true, () =>
                {
                    if (_isCapturing) CancelCapture();
                    MaxPracticeKeybindManager.Config.commandBinds.Clear();
                    MaxPracticeKeybindManager.SaveConfig();
                    RefreshBinds();
                });
                _resetWheel = MakeFooterButton("Reset wheel", Glass.Film, true, ResetWheel);
                footer.Add(_clearBinds);
                footer.Add(_resetWheel);
                footer.Add(MakeFooterButton("Close", Glass.Red, false, HideUI));

                BuildCaptureOverlay(root);
                ShowTab(_activeTab);
            }
            catch (Exception e)
            {
                Debug.LogError("[MaxPractice] Failed to build the menu: " + e);
            }
        }

        /// <summary>
        /// The window that listens for a key, over the panel and laid out like the game's own
        /// rebind window. What it hangs in covers the whole screen, so nothing else can be
        /// clicked while it listens - a mouse button may be the bind.
        /// </summary>
        private void BuildCaptureOverlay(UITK.VisualElement root)
        {
            _captureOverlay = new UITK.VisualElement { name = "MaxPractice_Capture" };
            Cover(_captureOverlay);
            _captureOverlay.style.alignItems = UITK.Align.Center;
            _captureOverlay.style.justifyContent = UITK.Justify.Center;
            _captureOverlay.style.backgroundColor = new Color(0f, 0f, 0f, 0.5f);   // the window is glass on glass without it
            _captureOverlay.style.display = UITK.DisplayStyle.None;
            _captureOverlay.RegisterCallback<UITK.PointerUpEvent>(e => e.StopPropagation());

            var window = new UITK.VisualElement();
            Glass.Make(window);
            window.style.width = 640;
            _captureOverlay.Add(window);

            var header = MakeHeader();
            _captureTitle = MakeText(string.Empty, Glass.Heading, Glass.RedText);
            header.Add(_captureTitle);
            window.Add(header);

            var content = new UITK.VisualElement();
            content.style.alignItems = UITK.Align.Center;
            SetPadding(content, Pad, 24f);
            window.Add(content);

            _captureLabel = MakeText(CapturePrompt, Glass.Body, Glass.Text);
            content.Add(_captureLabel);

            // The keys pressed so far. It keeps its height, so the window does not jump.
            _captureKeys = new UITK.VisualElement();
            _captureKeys.style.height = 40;
            _captureKeys.style.flexDirection = UITK.FlexDirection.Row;
            _captureKeys.style.alignItems = UITK.Align.Center;
            content.Add(_captureKeys);

            content.Add(MakeText("Esc to cancel", Glass.Small, Glass.Muted));

            root.Add(_captureOverlay);
        }

        /// <summary>
        /// The quick-launch grid: every command as a button you can just click.
        /// Anything that can be bound to a key can be fired from here instead, so
        /// the mod is fully usable without binding anything or typing in chat.
        /// The panel stays open on a click so you can lay out a whole drill -
        /// cones, then traffic, then a goalie - in one visit.
        /// </summary>
        private void BuildActionsBody()
        {
            _actionsBody.Clear();
            _actionTiles.Clear();

            AddBodyChrome(_actionsBody, Note(
                "Click to run. Each button shows its key, or its command if it has none. " +
                "The menu stays open, so you can set up a whole drill in one go."));

            foreach (var group in CATALOGUE)
            {
                var section = SearchableSection(_actionsBody, group.Title, group.Subtitle);

                var grid = new UITK.VisualElement();
                grid.style.flexDirection = UITK.FlexDirection.Row;
                grid.style.flexWrap = UITK.Wrap.Wrap;
                grid.style.marginRight = -Gap;   // every tile carries a gap on its right
                section.Add(grid);

                // Five to a row at most, and more than five in two even rows.
                int count = group.Items.Length;
                int columns = count <= 5 ? count : (count + 1) / 2;

                CmdDef speedDef = null;
                foreach (var def in group.Items)
                {
                    var tile = MakeActionTile(def, columns);
                    grid.Add(tile);
                    // Findable by label, by the slash command it runs and by its description,
                    // so "cone", "/cones" and "stickhandling" all reach the same tile.
                    MarkSearchable(tile, section, def.Name, def.Command, def.Detail, group.Title);
                    if (def.HasPassSpeed) speedDef = def;
                }

                // The pass speed sits under the tiles of the group Pass is in, on a row of
                // its own: a tile is one click target, and a stepper inside one would fire
                // the pass on every nudge.
                if (speedDef != null)
                {
                    var speedRow = NewRow();
                    speedRow.Add(MakePassSpeedStepper("PASS SPEED", IsOn(speedDef)));
                    section.Add(speedRow);
                    MarkSearchable(speedRow, section, "Pass speed", speedDef.Name, speedDef.Command, group.Title);
                }

                if (!string.IsNullOrEmpty(group.Footnote))
                    section.Add(SectionFootnote(group.Footnote));
            }
        }

        private UITK.VisualElement MakeActionTile(CmdDef def, int columns)
        {
            var button = new UITK.Button();
            Flatten(button);
            button.style.height = 56;
            button.style.minWidth = 158;
            button.style.flexGrow = 1;
            button.style.flexBasis = UITK.Length.Percent(100f / Mathf.Max(1, columns) - 2f);
            button.style.marginRight = Gap;
            button.style.marginBottom = Gap;
            button.style.paddingLeft = button.style.paddingRight = 12;
            button.style.flexDirection = UITK.FlexDirection.Column;
            button.style.alignItems = UITK.Align.FlexStart;
            button.style.justifyContent = UITK.Justify.Center;
            button.focusable = false;

            var name = MakeText(def.Name.ToUpperInvariant(), Glass.Small, Glass.Text);
            var line = new UITK.VisualElement { pickingMode = UITK.PickingMode.Ignore };
            line.style.flexDirection = UITK.FlexDirection.Row;
            line.style.alignItems = UITK.Align.Center;
            line.style.height = 22;   // a keycap's
            line.style.maxWidth = UITK.Length.Percent(100f);
            line.style.overflow = UITK.Overflow.Hidden;
            line.RegisterCallback<UITK.GeometryChangedEvent>(_ => FitKeys(line));
            button.Add(name);
            button.Add(line);

            var face = new Face(button);
            face.Add(name, Glass.Text, Glass.InkOnLit);

            if (IsOn(def))
            {
                button.clicked += () =>
                {
                    SendCommand(def.Command);
                    face.Blink();
                };
            }
            else
            {
                // The server has this switched off - the command would no-op, so
                // don't pretend the button does anything.
                line.Add(MakeText("off on this server", Glass.Tiny, Glass.Muted));
                button.SetEnabled(false);
                button.style.opacity = Off;
            }

            _actionTiles.Add(new ActionTile { Command = def.Command, Button = button, Line = line, Face = face });
            return button;
        }

        /// <summary>A server can switch most commands off, and then they do nothing at all.</summary>
        private static bool IsOn(CmdDef def)
        {
            try { return def.ServerEnabled == null || def.ServerEnabled(); }
            catch { return true; }
        }

        /// <summary>Show each action's keys on its tile.</summary>
        private void RefreshActionKeys()
        {
            foreach (var tile in _actionTiles)
            {
                if (!tile.Button.enabledSelf) continue;   // keeps the "disabled" note

                tile.Face.Forget(tile.Line);
                tile.Line.Clear();

                List<MaxPracticeKeybindManager.KeyChord> chords = MaxPracticeKeybindManager.ChordsOf(tile.Command);
                foreach (var chord in chords)
                {
                    UITK.VisualElement keys = MakeKeys(chord, tile.Face);
                    keys.style.flexWrap = UITK.Wrap.NoWrap;
                    keys.RegisterCallback<UITK.GeometryChangedEvent>(_ => FitKeys(tile.Line));
                    tile.Line.Add(keys);
                }
                if (chords.Count > 0) continue;

                var command = MakeText(tile.Command, Glass.Tiny, Glass.Muted);
                tile.Face.Add(command, Glass.Muted, Glass.MutedOnLit);
                tile.Line.Add(command);
            }
        }

        /// <summary>
        /// A tile has little room. Its first bind is drawn as small as it takes, and the ones after
        /// it only show if they fit. The Binds tab has them all.
        /// </summary>
        private static void FitKeys(UITK.VisualElement line)
        {
            float room = line.layout.width;
            for (int i = 0; i < line.childCount; i++)
            {
                UITK.VisualElement keys = line[i];
                Rect box = keys.layout;
                if (i > 0)
                {
                    // Not taken out of the layout: that would change what is being measured.
                    keys.style.visibility = box.xMax <= room + 1f ? UITK.Visibility.Visible : UITK.Visibility.Hidden;
                }
                else if (box.width > 0f && room > 0f)
                {
                    float fit = Mathf.Min(1f, room / box.width);
                    keys.style.transformOrigin = new UITK.TransformOrigin(0f, UITK.Length.Percent(50f));
                    keys.style.scale = new UITK.Scale(new Vector2(fit, fit));
                }
            }
        }

        // The Binds tab's columns: what it is, then its keys, then BIND and CLEAR.
        private const float WordsShare = 3f, KeysShare = 2f, RowButton = 80f;

        private void BuildCommandsBody()
        {
            _commandsBody.Clear();
            _bindRows.Clear();

            AddBodyChrome(_commandsBody, Note(
                "Give a command a key and use it without opening this menu. BIND adds a key, CLEAR takes them all off. " +
                "Most of these only work during warmup."));

            foreach (var group in CATALOGUE)
            {
                var section = SearchableSection(_commandsBody, group.Title, group.Subtitle);
                AddCaptions(section, WordsShare, MakeCaption("KEYS", KeysShare), Spacer(2f * (Gap + RowButton)));
                foreach (var def in group.Items)
                {
                    var row = MakeCommandRow(def);
                    section.Add(row);
                    MarkSearchable(row, section, def.Name, def.Command, def.Detail, group.Title);
                }

                if (!string.IsNullOrEmpty(group.Footnote))
                    section.Add(SectionFootnote(group.Footnote));
            }
        }

        private UITK.VisualElement MakeCommandRow(CmdDef def)
        {
            var row = NewRow();
            LiftUnderPointer(row);

            var text = new UITK.VisualElement();
            TakeShare(text, WordsShare);
            row.Add(text);

            var nameRow = new UITK.VisualElement();
            nameRow.style.flexDirection = UITK.FlexDirection.Row;
            nameRow.style.alignItems = UITK.Align.Center;
            text.Add(nameRow);

            bool on = IsOn(def);
            nameRow.Add(MakeText(def.Name.ToUpperInvariant(), Glass.Small, on ? Glass.Text : Glass.Muted));

            var slash = MakeText(def.Command, Glass.Small, Glass.Muted);
            slash.style.marginLeft = Gap;
            nameRow.Add(slash);

            // Saying so beats a command that silently does nothing.
            if (!on)
            {
                var off = MakeBadge("OFF", false);
                off.style.marginLeft = Gap;
                nameRow.Add(off);
            }

            if (!string.IsNullOrEmpty(def.Detail))
            {
                var detail = MakeText(def.Detail, Glass.Small, Glass.Muted);
                detail.style.whiteSpace = UITK.WhiteSpace.Normal;
                text.Add(detail);
            }

            if (def.HasPassSpeed)
            {
                var speedLine = MakePassSpeedStepper("SPEED", on);
                speedLine.style.marginTop = Gap;
                text.Add(speedLine);
            }

            var keys = new UITK.VisualElement();
            TakeShare(keys, KeysShare);
            keys.style.flexDirection = UITK.FlexDirection.Row;
            keys.style.flexWrap = UITK.Wrap.Wrap;
            keys.style.alignItems = UITK.Align.Center;
            row.Add(keys);

            UITK.Button bind = null;
            bind = MakeRowButton(BindText, RowButton, () => bind != null && _captureButton == bind, out Face bindFace);
            bind.clicked += () => StartCapture(bind, bindFace, def.Name, spec =>
            {
                if (string.IsNullOrEmpty(spec)) return;
                string displaced = MaxPracticeKeybindManager.BindCommand(def.Command, spec);
                RefreshBinds();
                if (!string.IsNullOrEmpty(displaced))
                    Debug.Log($"[MaxPractice] {spec} was bound to {displaced}; moved it to {def.Command}.");
            });
            row.Add(bind);

            var clear = MakeRowButton("CLEAR", RowButton, null, out _);
            clear.clicked += () =>
            {
                MaxPracticeKeybindManager.ClearCommand(def.Command);
                RefreshBinds();
            };
            row.Add(clear);

            _bindRows.Add(new BindRow { Command = def.Command, Keys = keys, Clear = clear });
            return row;
        }

        /// <summary>Redraw the keys on every row and every action tile.</summary>
        private void RefreshBinds()
        {
            foreach (BindRow row in _bindRows)
            {
                row.Keys.Clear();
                List<MaxPracticeKeybindManager.KeyChord> chords = MaxPracticeKeybindManager.ChordsOf(row.Command);
                foreach (var chord in chords) row.Keys.Add(MakeKeys(chord));
                SetOn(row.Clear, chords.Count > 0);
            }

            RefreshActionKeys();
        }

        // ------------------------------------------------------------------
        // Keys
        // ------------------------------------------------------------------

        private static bool _cannotDrawKeys;

        /// <summary>
        /// One bind, drawn as the game draws keys and mouse buttons, filled with the mod's red.
        /// <paramref name="face"/>: the button it sits on, if it is on one.
        /// </summary>
        private static UITK.VisualElement MakeKeys(MaxPracticeKeybindManager.KeyChord chord, Face face = null)
        {
            UITK.VisualElement keys = null;
            if (!_cannotDrawKeys)
            {
                try { keys = MakeKeycaps(chord, face); }
                catch (Exception e)
                {
                    _cannotDrawKeys = true;
                    Debug.Log("[MaxPractice] The menu writes keys out instead of drawing them: " + e.Message);
                }
            }

            if (keys == null)
            {
                keys = MakeText(MaxPracticeKeybindManager.ChordToString(chord).ToUpperInvariant(), Glass.Small, Glass.Text);
                keys.style.backgroundColor = Glass.Red;
                SetPadding(keys, 6f, 0f);
            }
            keys.style.flexShrink = 0f;
            keys.style.marginRight = Pad;   // two binds apart: one bind's keys have a + between them
            return keys;
        }

        // In a method of its own, like the fade below: an update that drops the game's element
        // for this costs the drawing and not the menu.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static UITK.VisualElement MakeKeycaps(MaxPracticeKeybindManager.KeyChord chord, Face face)
        {
            var paths = new List<string>();
            if (chord.Ctrl) paths.Add("<Keyboard>/ctrl");
            if (chord.Shift) paths.Add("<Keyboard>/shift");
            if (chord.Alt) paths.Add("<Keyboard>/alt");
            foreach (KeyCode key in chord.Keys)
            {
                string path = PathOf(key);
                if (path == null) return null;
                paths.Add(path);
            }

            var keys = new global::UI.ControlText { Text = global::UI.ControlText.FormatControls(paths) };
            keys.style.fontSize = Glass.Small;   // the + between two keys
            keys.style.alignItems = UITK.Align.Center;

            foreach (UITK.VisualElement part in keys.Children())
            {
                if (part is UITK.Label plus)
                {
                    face?.Add(plus, Glass.Text, Glass.InkOnLit);
                    continue;
                }
                if (!(part is global::UI.ControlGlyph glyph)) continue;

                if (glyph.Glyph.Kind == InputGlyphKind.Mouse)
                {
                    // An outline of a mouse, which red on glass would lose: it gets a red key to sit on.
                    glyph.style.backgroundColor = Glass.Red;
                    glyph.style.borderTopLeftRadius = glyph.style.borderTopRightRadius = 4f;
                    glyph.style.borderBottomLeftRadius = glyph.style.borderBottomRightRadius = 4f;
                    glyph.style.paddingLeft = glyph.style.paddingRight = 4f;
                    continue;
                }

                UITK.VisualElement cap = glyph.Q("KeyCap");
                if (cap == null) continue;
                cap.style.backgroundColor = Glass.Red;
                cap.style.borderTopColor = cap.style.borderBottomColor = cap.style.borderLeftColor = cap.style.borderRightColor = Glass.Red;

                // The game leaves the space bar blank, which on its own could be anything.
                var word = cap.Q<UITK.Label>();
                if (word == null) continue;
                word.style.color = Glass.Text;
                if (string.IsNullOrEmpty(word.text)) word.text = "SPACE";
            }
            return keys;
        }

        /// <summary>What the Input System calls a key or a mouse button, which is what the game's drawing goes by.</summary>
        private static string PathOf(KeyCode key)
        {
            switch (key)
            {
                case KeyCode.Mouse0: return "<Mouse>/leftButton";
                case KeyCode.Mouse1: return "<Mouse>/rightButton";
                case KeyCode.Mouse2: return "<Mouse>/middleButton";
                case KeyCode.Mouse3: return "<Mouse>/forwardButton";
                case KeyCode.Mouse4: return "<Mouse>/backButton";
            }

            Key control = KeyCodeToKey(key);
            return control != Key.None && Keyboard.current != null ? "<Keyboard>/" + Keyboard.current[control].name : null;
        }

        // ------------------------------------------------------------------
        // Pass speed stepper
        // ------------------------------------------------------------------

        /// <summary>
        /// The speed the menu holds, as it would be sent: the saved value inside the range
        /// this install allows. The top of that range is this machine's own MaxPassSpeed -
        /// the live server's on a listen server, and only a copy of the default anywhere
        /// else, since nothing carries a server's config to a client. A server with a lower
        /// cap answers a higher request by setting its cap and saying so in chat.
        /// </summary>
        private static float MenuPassSpeed
        {
            get
            {
                float stored = MaxPracticeKeybindManager.SanitizePassSpeed(MaxPracticeKeybindManager.Config.passSpeed);
                return Mathf.Clamp(stored, PracticeConstants.PassSpeedMin, YoyoManager.MaxPassSpeed);
            }
        }

        /// <summary>
        /// "PASS SPEED [-] 22 [+]". Built twice, once per tab; every copy is registered so a click
        /// on either repaints both.
        /// </summary>
        private UITK.VisualElement MakePassSpeedStepper(string caption, bool on)
        {
            var line = new UITK.VisualElement();
            line.style.flexDirection = UITK.FlexDirection.Row;
            line.style.alignItems = UITK.Align.Center;
            line.style.flexShrink = 1f;
            line.Add(MakeText(caption, Glass.Small, on ? Glass.Text : Glass.Muted));

            UITK.Button minus = MakeRowButton("−", StepButton, null, out _);
            minus.clicked += () => NudgePassSpeed(-1);
            line.Add(minus);

            var value = MakeText(string.Empty, Glass.Small, on ? Glass.Text : Glass.Muted);
            value.style.width = 48;
            value.style.flexShrink = 0f;
            value.style.unityTextAlign = TextAnchor.MiddleCenter;
            line.Add(value);

            UITK.Button plus = MakeRowButton("+", StepButton, null, out _);
            plus.style.marginLeft = 0f;
            plus.clicked += () => NudgePassSpeed(+1);
            line.Add(plus);

            var note = MakeText(on
                ? "Shift-click moves by 5. Normal is " + YoyoManager.FormatPassSpeed(PracticeConstants.PassSpeedNormal) + "."
                : "off on this server", Glass.Small, Glass.Muted);
            note.style.marginLeft = Pad;
            note.style.flexShrink = 1f;
            note.style.whiteSpace = UITK.WhiteSpace.Normal;
            line.Add(note);

            if (!on)
            {
                // The server has /pass switched off, so there is no speed to set.
                SetOn(minus, false);
                SetOn(plus, false);
            }

            _passSteppers.Add(new PassSpeedStepper { Value = value, Minus = minus, Plus = plus });
            return line;
        }
        private const float StepButton = 32f;

        /// <summary>Step the speed by one, or by five with Shift held, inside the allowed range.</summary>
        private void NudgePassSpeed(int direction)
        {
            var kb = Keyboard.current;
            bool shift = kb != null && kb.shiftKey.isPressed;
            float step = shift ? 5f : 1f;

            float current = MenuPassSpeed;
            float next = Mathf.Clamp(Mathf.Round(current) + direction * step,
                PracticeConstants.PassSpeedMin, YoyoManager.MaxPassSpeed);
            if (Mathf.Approximately(next, current)) return;

            MaxPracticeKeybindManager.Config.passSpeed = next;

            // Saved and sent together once the clicking stops - see FlushPassSpeed.
            _passSpeedSendPending = true;
            _passSpeedSendAt = Time.unscaledTime + PassSpeedSendDelay;

            RefreshPassSteppers();
        }

        private void RefreshPassSteppers()
        {
            float speed = MenuPassSpeed;
            string text = YoyoManager.FormatPassSpeed(speed);
            bool atMin = speed <= PracticeConstants.PassSpeedMin;
            bool atMax = speed >= YoyoManager.MaxPassSpeed;

            foreach (var stepper in _passSteppers)
            {
                stepper.Value.text = text;

                // Dim the end you have run into, without disabling it: a disabled button
                // under the cursor swallows the click-and-hold feel of stepping back off it.
                if (stepper.Minus.enabledSelf) stepper.Minus.style.opacity = atMin ? Off : 1f;
                if (stepper.Plus.enabledSelf) stepper.Plus.style.opacity = atMax ? Off : 1f;
            }
        }

        /// <summary>True while there is a server on the other end to send a command to.</summary>
        private static bool InSession()
        {
            try
            {
                var nm = Unity.Netcode.NetworkManager.Singleton;
                return nm != null && nm.IsListening && (nm.IsConnectedClient || nm.IsHost);
            }
            catch { return false; }
        }

        /// <summary>Every frame: forget "told" once the session is gone, and send a change that has waited out its delay.</summary>
        private void TickPassSpeed()
        {
            if (!InSession()) _passSpeedSynced = false;

            if (_passSpeedSendPending && Time.unscaledTime >= _passSpeedSendAt)
                FlushPassSpeed();
        }

        /// <summary>Save a waiting stepper change and, if there is a server, tell it.</summary>
        private void FlushPassSpeed()
        {
            if (!_passSpeedSendPending) return;
            _passSpeedSendPending = false;

            try { MaxPracticeKeybindManager.SaveConfig(); }
            catch (Exception e) { Debug.LogWarning("[MaxPractice] Could not save the pass speed: " + e.Message); }

            // With no session the value simply waits; SendCommand sends it ahead of the
            // first pass once there is one.
            if (InSession()) SendPassSpeed();
        }

        private void SendPassSpeed()
        {
            TrySendChat("/pass " + YoyoManager.FormatPassSpeed(MenuPassSpeed));
            _passSpeedSynced = true;
        }

        private static bool IsPassCommand(string command)
        {
            if (string.IsNullOrEmpty(command)) return false;
            string c = command.Trim();
            return string.Equals(c, "/pass", StringComparison.OrdinalIgnoreCase)
                || string.Equals(c, "/tappass", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Send a catalogue command for a tile or a keybind.
        ///
        /// A pass command is preceded by the menu's speed whenever the server may not have
        /// it: a stepper change still inside its delay, or a connection that has not been
        /// told yet. Both lines go out in the same frame over the same ordered channel, so
        /// the speed is in place before the pass that follows it.
        /// </summary>
        private void SendCommand(string command)
        {
            if (IsPassCommand(command) && InSession())
            {
                if (_passSpeedSendPending)
                    FlushPassSpeed();
                else if (!_passSpeedSynced && !Mathf.Approximately(MenuPassSpeed, PracticeConstants.PassSpeedNormal))
                    SendPassSpeed();
            }

            TrySendChat(command);
        }

        // ------------------------------------------------------------------
        // Server tab
        // ------------------------------------------------------------------

        private void BuildServerBody()
        {
            if (_serverBody == null) return;
            _serverBody.Clear();

            var cfg = ConfigManager.Config;
            if (cfg == null)
            {
                _serverBody.Add(Note("No config loaded."));
                return;
            }

            AddBodyChrome(_serverBody, Note(
                "What this copy of MaxPractice has switched on, from config/maxpractice.json. " +
                "If you joined someone else's server, the host's may differ."));

            var commands = SearchableSection(_serverBody, "Commands");
            AddRow(commands, MakeStateRow("Spawn puck", cfg.EnableSpawnPuck), "Spawn puck");
            AddRow(commands, MakeStateRow("Backpass", cfg.EnableBackpass), "Backpass");
            AddRow(commands, MakeStateRow("Pass", cfg.EnablePass), "Pass");
            AddRow(commands, MakeStateRow("Yoyo", cfg.EnableYoyo), "Yoyo");
            AddRow(commands, MakeStateRow("Pop", cfg.EnablePop), "Pop");
            AddRow(commands, MakeStateRow("Save practice", cfg.EnableSavePrac), "Save practice");
            AddRow(commands, MakeStateRow("Tip practice", cfg.EnableTipPrac), "Tip practice");
            AddRow(commands, MakeStateRow("Cones", cfg.EnableCones), "Cones");
            AddRow(commands, MakeStateRow("Minefield", cfg.EnableMinefield), "Minefield");
            AddRow(commands, MakeStateRow("Traffic", cfg.EnableTraffic), "Traffic");
            AddRow(commands, MakeStateRow("AI goalie", cfg.EnableDummy), "AI goalie");
            AddRow(commands, MakeStateRow("Infinite stamina", cfg.EnableInfiniteStamina), "Infinite stamina");
            AddRow(commands, MakeStateRow("Stick taps", cfg.EnableTapCommands), "Stick taps");
            AddRow(commands, MakeStateRow("Practice sheets", cfg.EnableRinkSheets), "Practice sheets");
            AddRow(commands, MakeStateRow("Teleports", cfg.EnableTeleport), "Teleports");

            var limits = SearchableSection(_serverBody, "Limits");
            AddRow(limits, MakeValueRow("Cone sets per player", cfg.ConesPerPlayer.ToString()), "Cone sets per player");
            AddRow(limits, MakeValueRow("Minefields per player", cfg.MinefieldPerPlayer.ToString()), "Minefields per player");
            AddRow(limits, MakeValueRow("Traffic per player", cfg.TrafficPerPlayer.ToString()), "Traffic per player");
            AddRow(limits, MakeValueRow("Save practice length", cfg.SavePracDurationSeconds + "s"), "Save practice length");
            AddRow(limits, MakeValueRow("Puck cleanup threshold", cfg.MaxPucksBeforeCleanup.ToString()), "Puck cleanup threshold");
            AddRow(limits, MakeValueRow("Max pass speed", YoyoManager.FormatPassSpeed(YoyoManager.MaxPassSpeed)), "Max pass speed");
            AddRow(limits, MakeValueRow("Clear-command cooldown",
                cfg.ClearCommandCooldownSeconds <= 0f ? "OFF" : cfg.ClearCommandCooldownSeconds + "s"), "Clear-command cooldown");

            var behaviour = SearchableSection(_serverBody, "Behaviour");
            AddRow(behaviour, MakeStateRow("Cone visuals", cfg.ConeVisuals), "Cone visuals");
            AddRow(behaviour, MakeStateRow("AI goalies persist through every phase", cfg.GoalieAIPersistDuringGame), "AI goalies persist through every phase");
            AddRow(behaviour, MakeStateRow("Vote for AI goalies", cfg.EnableGoalieVoting), "Vote for AI goalies");
            AddRow(behaviour, MakeStateRow("Warmup timer paused", cfg.PauseWarmupTimer), "Warmup timer paused");
            AddRow(behaviour, MakeStateRow("Game-start voting blocked", cfg.DisableVoting), "Game-start voting blocked");
            AddRow(behaviour, MakeStateRow("AI hidden from the scoreboard", cfg.HideAIFromScoreboard), "AI hidden from the scoreboard");

            if (cfg.EnableRinkSheets)
            {
                var sheets = SearchableSection(_serverBody, "Practice sheets");
                AddRow(sheets, MakeValueRow("Rinks (including the arena's)", cfg.MaxRinkSheets.ToString()), "Rinks (including the arena's)");
                AddRow(sheets, MakeValueRow("Layout", (cfg.RinkSheetLayout ?? string.Empty).ToUpperInvariant()), "Layout");
                AddRow(sheets, MakeValueRow("Spacing",
                    MaxPractice.SheetLayout.ParseMode(cfg.RinkSheetLayout) == MaxPractice.SheetLayoutMode.Vertical
                        ? cfg.RinkSheetVerticalSpacing + "m down"
                        : cfg.RinkSheetGridSpacingX + "m x " + cfg.RinkSheetGridSpacingZ + "m"), "Spacing");
                AddRow(sheets, MakeValueRow("Empty rink torn down after",
                    cfg.RinkSheetIdleTimeoutSeconds <= 0f ? "NEVER" : cfg.RinkSheetIdleTimeoutSeconds + "s"), "Empty rink torn down after");
            }
        }

        private UITK.VisualElement MakeStateRow(string label, bool on)
        {
            var row = NewInfoRow(label, on ? Glass.Text : Glass.Muted);
            row.Add(MakeBadge(on ? "ON" : "OFF", on));
            return row;
        }

        private UITK.VisualElement MakeValueRow(string label, string value)
        {
            var row = NewInfoRow(label, Glass.Text);
            row.Add(MakeText(value, Glass.Small, Glass.Muted));
            return row;
        }

        /// <summary>A Server tab row: nothing to click, so it sits lower than one on the Binds tab.</summary>
        private static UITK.VisualElement NewInfoRow(string label, Color ink)
        {
            var row = NewRow();
            row.style.minHeight = 40;
            row.style.marginBottom = 4;
            row.style.paddingTop = row.style.paddingBottom = 0;
            row.style.paddingRight = 12;

            var name = MakeText(label.ToUpperInvariant(), Glass.Small, ink);
            name.style.flexGrow = 1;
            name.style.flexShrink = 1;
            name.style.whiteSpace = UITK.WhiteSpace.Normal;
            row.Add(name);
            return row;
        }

        // ------------------------------------------------------------------
        // Widgets
        // ------------------------------------------------------------------

        /// <summary>
        /// How something clickable looks: a film on the glass at rest, white with black text
        /// under the pointer, red while it is chosen (the open tab, the bind being set), and a
        /// blink of red when it has done something.
        ///
        /// The game's stylesheet does this for its own buttons. A colour set on an element, as
        /// the film is, beats the stylesheet's, so it has to be done here.
        /// </summary>
        private sealed class Face
        {
            private const int BlinkMs = 170;

            private sealed class Ink
            {
                public UITK.Label Label;
                public Color Rest, Dark;
            }

            private readonly UITK.VisualElement _element;
            private readonly Color _rest;
            private readonly Func<bool> _chosen;
            private readonly List<Ink> _inks = new List<Ink>();
            private bool _under, _blinking;

            public Face(UITK.VisualElement element, Func<bool> chosen = null) : this(element, Glass.Film, chosen) { }

            public Face(UITK.VisualElement element, Color rest, Func<bool> chosen = null)
            {
                _element = element;
                _rest = rest;
                _chosen = chosen;
                element.RegisterCallback<UITK.PointerEnterEvent>(_ => { _under = true; Paint(); });
                element.RegisterCallback<UITK.PointerLeaveEvent>(_ => { _under = false; Paint(); });
                Paint();
            }

            /// <summary>A label on it, and its colour at rest and on white.</summary>
            public void Add(UITK.Label label, Color rest, Color dark)
            {
                _inks.Add(new Ink { Label = label, Rest = rest, Dark = dark });
                Paint();
            }

            /// <summary>Let go of the labels in <paramref name="holder"/>, which are about to be replaced.</summary>
            public void Forget(UITK.VisualElement holder) => _inks.RemoveAll(ink => holder.Contains(ink.Label));

            public void Blink()
            {
                _blinking = true;
                Paint();
                _element.schedule.Execute(() => { _blinking = false; Paint(); }).ExecuteLater(BlinkMs);
            }

            /// <summary>It was put away with the pointer still on it.</summary>
            public void Reset()
            {
                _under = false;
                _blinking = false;
                Paint();
            }

            public void Paint()
            {
                bool chosen = _chosen != null && _chosen();
                bool under = _under && _element.enabledSelf;
                bool dark = under && !chosen && !_blinking;
                _element.style.backgroundColor = _blinking || chosen ? Glass.Red : under ? Glass.Lit : _rest;
                _element.style.color = dark ? Glass.InkOnLit : Glass.Text;
                foreach (Ink ink in _inks) ink.Label.style.color = dark ? ink.Dark : ink.Rest;
            }
        }

        /// <summary>
        /// The faces of what lasts from one visit to the next: the tabs and the footer. Everything
        /// in the bodies is built again each time.
        /// </summary>
        private readonly List<Face> _lasting = new List<Face>();

        /// <summary>A label with nothing round it. The font comes from the game's own root.</summary>
        private static UITK.Label MakeText(string text, float size, Color color)
        {
            var l = new UITK.Label(text) { pickingMode = UITK.PickingMode.Ignore };
            SetPadding(l, 0f, 0f);
            SetMargin(l, 0f);
            l.style.fontSize = size;
            l.style.color = color;
            return l;
        }

        /// <summary>A window's top, a step into the glass.</summary>
        private static UITK.VisualElement MakeHeader()
        {
            var header = new UITK.VisualElement();
            header.style.flexDirection = UITK.FlexDirection.Row;
            header.style.alignItems = UITK.Align.FlexEnd;
            header.style.flexShrink = 0f;
            header.style.backgroundColor = Glass.Shade;
            SetPadding(header, Pad, Pad);
            return header;
        }

        private static UITK.ScrollView MakeBody()
        {
            var sv = new UITK.ScrollView(UITK.ScrollViewMode.Vertical);
            sv.style.flexGrow = 1;
            sv.style.flexShrink = 1;
            sv.style.width = UITK.StyleKeyword.Auto;   // the game's is 100%, and that is before the margins
            sv.style.marginLeft = sv.style.marginRight = sv.style.marginTop = Pad;
            sv.style.display = UITK.DisplayStyle.None;

            // The bar as the game's chat has it, which sits on glass too.
            UITK.Scroller bar = sv.verticalScroller;
            bar.style.backgroundColor = Glass.Shade;
            UITK.VisualElement track = bar.Q(className: "unity-base-slider__tracker");
            if (track != null) track.style.backgroundColor = Color.clear;
            UITK.VisualElement dragger = bar.Q(className: "unity-base-slider__dragger");
            if (dragger != null) dragger.style.backgroundColor = Glass.Red;
            return sv;
        }

        private UITK.Button MakeTab(string text, UiTab tab)
        {
            var b = new UITK.Button { text = text.ToUpperInvariant() };
            Flatten(b);
            b.style.height = 48;
            b.style.flexGrow = 1;
            b.style.flexBasis = 0;
            b.style.marginRight = tab == UiTab.Server ? 0f : Gap;
            b.style.fontSize = Glass.Body;
            b.style.unityTextAlign = TextAnchor.MiddleCenter;
            b.focusable = false;
            b.clicked += () => ShowTab(tab);
            _lasting.Add(new Face(b, () => _activeTab == tab));
            return b;
        }

        private void ShowTab(UiTab t)
        {
            _activeTab = t;
            if (_actionsBody != null)
                _actionsBody.style.display = t == UiTab.Actions ? UITK.DisplayStyle.Flex : UITK.DisplayStyle.None;
            if (_commandsBody != null)
                _commandsBody.style.display = t == UiTab.Commands ? UITK.DisplayStyle.Flex : UITK.DisplayStyle.None;
            if (_wheelBody != null)
                _wheelBody.style.display = t == UiTab.Wheel ? UITK.DisplayStyle.Flex : UITK.DisplayStyle.None;
            if (_serverBody != null)
                _serverBody.style.display = t == UiTab.Server ? UITK.DisplayStyle.Flex : UITK.DisplayStyle.None;

            // Each on the tabs that show what it clears.
            if (_clearBinds != null) _clearBinds.style.display = t == UiTab.Actions || t == UiTab.Commands ? UITK.DisplayStyle.Flex : UITK.DisplayStyle.None;
            if (_resetWheel != null) _resetWheel.style.display = t == UiTab.Wheel ? UITK.DisplayStyle.Flex : UITK.DisplayStyle.None;

            foreach (Face face in _lasting) face.Paint();
        }

        // ------------------------------------------------------------------
        // Search
        // ------------------------------------------------------------------

        /// <summary>
        /// The search: a caption and a fixed-width field, handed to the header so it sits
        /// bottom-aligned to the right of the title rather than on a row of its own.
        ///
        /// No placeholder and no clear button - the caption already says what the field is for.
        /// </summary>
        private UITK.VisualElement BuildSearchBar()
        {
            var row = new UITK.VisualElement();
            row.style.flexDirection = UITK.FlexDirection.Row;
            row.style.alignItems = UITK.Align.Center;
            row.style.flexShrink = 0f;

            var caption = MakeText("SEARCH", Glass.Small, Glass.Muted);
            caption.style.marginRight = Gap;
            caption.style.flexShrink = 0f;
            row.Add(caption);

            var field = new UITK.TextField { value = _searchQuery };
            Flatten(field);
            field.style.width = 240;
            field.style.height = 32;
            field.style.backgroundColor = Glass.Well;
            field.textSelection.cursorColor = Glass.Text;
            field.textSelection.selectionColor = Glass.Red;

            // The inner input element carries its own background, padding and border. Flatten
            // it onto the field's own so the control reads as one box.
            var input = field.Q(className: "unity-base-text-field__input");
            if (input != null)
            {
                Flatten(input);
                input.style.paddingLeft = input.style.paddingRight = Gap;
                input.style.backgroundColor = Color.clear;
                input.style.justifyContent = UITK.Justify.Center;
                input.style.overflow = UITK.Overflow.Hidden;
            }

            // The element that actually draws the typed text. Left alone it renders at the game's
            // default size, taller than the box, and the glyphs spill out of it.
            var text = field.Q<UITK.TextElement>();
            if (text != null)
            {
                Flatten(text);
                text.style.color = Glass.Text;
                text.style.backgroundColor = Color.clear;
                text.style.fontSize = Glass.Small;
                text.style.unityTextAlign = TextAnchor.MiddleLeft;
                text.style.whiteSpace = UITK.WhiteSpace.NoWrap;
                text.style.overflow = UITK.Overflow.Hidden;
                text.style.flexGrow = 1f;
            }

            field.RegisterValueChangedCallback(e => SetSearchQuery(e.newValue));
            _searchField = field;
            row.Add(field);

            return row;
        }

        private void SetSearchQuery(string raw)
        {
            _searchQuery = string.IsNullOrWhiteSpace(raw) ? string.Empty : raw.Trim().ToLowerInvariant();
            ApplySearchFilter();
        }

        /// <summary>Drop the index. Called before the bodies are rebuilt.</summary>
        private void ResetSearchIndex()
        {
            _searchTargets.Clear();
            _searchSections.Clear();
            _searchChrome.Clear();
            _searchMisses.Clear();
        }

        /// <summary>
        /// Register a row or tile under <paramref name="section"/>, findable by any of
        /// <paramref name="parts"/>. Null and blank parts are skipped.
        /// </summary>
        private SearchTarget MarkSearchable(UITK.VisualElement element, UITK.VisualElement section, params string[] parts)
        {
            if (element == null) return null;

            var sb = new System.Text.StringBuilder();
            if (parts != null)
            {
                for (int i = 0; i < parts.Length; i++)
                {
                    if (string.IsNullOrEmpty(parts[i])) continue;
                    if (sb.Length > 0) sb.Append(' ');
                    sb.Append(parts[i]);
                }
            }

            var target = new SearchTarget
            {
                Element = element,
                Section = section,
                Haystack = sb.ToString().ToLowerInvariant(),
            };
            _searchTargets.Add(target);
            return target;
        }

        /// <summary>AddSection, plus registration so the box can be hidden once it empties.</summary>
        private UITK.VisualElement SearchableSection(UITK.VisualElement parent, string label, string subtitle = null)
        {
            var box = AddSection(parent, label, subtitle);
            _searchSections.Add(box);
            return box;
        }

        /// <summary>
        /// Add a row to a section and index it under the label it displays.
        ///
        /// The Server tab is a flat list of label/value rows rather than catalogue entries, so
        /// there is no CmdDef to search by - the visible label is the whole haystack.
        /// </summary>
        private void AddRow(UITK.VisualElement section, UITK.VisualElement row, string label)
        {
            if (section == null || row == null) return;
            section.Add(row);
            MarkSearchable(row, section, label);
        }

        /// <summary>
        /// A body's intro blurb. Registered as chrome so it steps aside while a query is
        /// active, as the section headers do. Under it goes the line for a query with no results.
        /// </summary>
        private void AddBodyChrome(UITK.VisualElement body, UITK.Label intro)
        {
            if (intro == null) return;
            body.Add(intro);
            _searchChrome.Add(intro);

            var miss = Note("Nothing on this tab matches.");
            body.Add(miss);
            _searchMisses.Add(miss);
        }

        /// <summary>
        /// Show the rows whose text contains the query, hide every section left with nothing
        /// showing, and let a body that matched nothing at all say so.
        /// </summary>
        private void ApplySearchFilter()
        {
            bool searching = _searchQuery.Length > 0;

            _sectionsWithMatch.Clear();

            for (int i = 0; i < _searchTargets.Count; i++)
            {
                SearchTarget t = _searchTargets[i];
                if (t.Element == null) continue;

                bool show = !searching || t.Haystack.IndexOf(_searchQuery, StringComparison.Ordinal) >= 0;
                t.Element.style.display = show ? UITK.DisplayStyle.Flex : UITK.DisplayStyle.None;
                if (show && t.Section != null) _sectionsWithMatch.Add(t.Section);
            }

            for (int i = 0; i < _searchSections.Count; i++)
            {
                UITK.VisualElement section = _searchSections[i];
                if (section == null) continue;

                // The header goes while a query is up, so results read as one flat list
                // instead of a column of group titles with a row under each. AddSection
                // always adds MakeSectionHeader first, so child 0 is the header.
                if (section.childCount > 0)
                {
                    section[0].style.display = searching ? UITK.DisplayStyle.None : UITK.DisplayStyle.Flex;
                }

                bool show = !searching || _sectionsWithMatch.Contains(section);
                section.style.display = show ? UITK.DisplayStyle.Flex : UITK.DisplayStyle.None;
            }

            for (int i = 0; i < _searchChrome.Count; i++)
            {
                if (_searchChrome[i] != null)
                    _searchChrome[i].style.display = searching ? UITK.DisplayStyle.None : UITK.DisplayStyle.Flex;
            }

            foreach (UITK.VisualElement miss in _searchMisses)
            {
                bool found = false;
                foreach (UITK.VisualElement section in _sectionsWithMatch) found |= section.parent == miss.parent;
                miss.style.display = found ? UITK.DisplayStyle.None : UITK.DisplayStyle.Flex;
            }
        }

        private static UITK.VisualElement AddSection(UITK.VisualElement parent, string label, string subtitle = null)
        {
            var box = new UITK.VisualElement();
            box.style.marginBottom = Pad;
            box.style.backgroundColor = Glass.Shade;
            SetPadding(box, Pad, 12f);
            box.style.paddingBottom = Gap;   // the last thing in it leaves a gap of its own
            box.Add(MakeSectionHeader(label, subtitle));
            parent.Add(box);
            return box;
        }

        private static UITK.VisualElement MakeSectionHeader(string label, string subtitle = null)
        {
            var wrap = new UITK.VisualElement();
            wrap.style.marginBottom = Gap;
            wrap.Add(MakeText(label.ToUpperInvariant(), Glass.Body, Glass.Text));

            if (!string.IsNullOrEmpty(subtitle))
            {
                var sub = MakeText(subtitle, Glass.Small, Glass.Muted);
                sub.style.whiteSpace = UITK.WhiteSpace.Normal;
                wrap.Add(sub);
            }
            return wrap;
        }

        /// <summary>
        /// Turn a section's title into the head of a table: the title over the words of its rows, and
        /// captions over what follows them. Inset like a row, so that the columns line up. The title
        /// itself stays at the section's edge, where the other tabs have theirs.
        /// </summary>
        private static void AddCaptions(UITK.VisualElement section, float titleShare, params UITK.VisualElement[] captions)
        {
            UITK.VisualElement title = section[0];
            var head = new UITK.VisualElement();
            head.style.flexDirection = UITK.FlexDirection.Row;
            head.style.alignItems = UITK.Align.FlexEnd;
            head.style.marginBottom = Gap;
            head.style.paddingLeft = Pad;
            head.style.paddingRight = Gap;
            section.Insert(0, head);

            var words = new UITK.VisualElement();
            TakeShare(words, titleShare);
            head.Add(words);
            title.style.marginBottom = 0f;
            title.style.marginLeft = -Pad;
            words.Add(title);
            foreach (UITK.VisualElement caption in captions) head.Add(caption);
        }

        private static UITK.Label MakeCaption(string text, float share)
        {
            var caption = MakeText(text, Glass.Small, Glass.Muted);
            TakeShare(caption, share);
            return caption;
        }

        private static UITK.VisualElement Spacer(float width)
        {
            var space = new UITK.VisualElement { pickingMode = UITK.PickingMode.Ignore };
            space.style.width = width;
            space.style.flexShrink = 0f;
            return space;
        }

        /// <summary>Its share of a row's width, whatever is in it, so that the rows' columns line up.</summary>
        private static void TakeShare(UITK.VisualElement e, float share)
        {
            e.style.flexGrow = share;
            e.style.flexShrink = 1f;
            e.style.flexBasis = 0f;
            e.style.minWidth = 0f;
        }

        /// <summary>A row lights up a little with the pointer on it: enough to follow it across to its buttons.</summary>
        private static void LiftUnderPointer(UITK.VisualElement row)
        {
            row.RegisterCallback<UITK.PointerEnterEvent>(_ => row.style.backgroundColor = FilmLifted);
            row.RegisterCallback<UITK.PointerLeaveEvent>(_ => row.style.backgroundColor = Glass.Film);
        }

        private static UITK.VisualElement NewRow()
        {
            var row = new UITK.VisualElement();
            row.style.flexDirection = UITK.FlexDirection.Row;
            row.style.alignItems = UITK.Align.Center;
            row.style.minHeight = 48;
            row.style.marginBottom = Gap;
            row.style.backgroundColor = Glass.Film;
            SetPadding(row, Pad, Gap);
            row.style.paddingRight = Gap;
            return row;
        }

        /// <summary>A word on a small block: red for what is on.</summary>
        private static UITK.Label MakeBadge(string text, bool lit)
        {
            var badge = MakeText(text, Glass.Small, lit ? Glass.Text : Glass.Muted);
            badge.style.minWidth = 48;
            badge.style.flexShrink = 0f;
            badge.style.unityTextAlign = TextAnchor.MiddleCenter;
            badge.style.backgroundColor = lit ? Glass.Red : new Color(1f, 1f, 1f, 0.12f);
            SetPadding(badge, Gap, 1f);
            return badge;
        }

        /// <summary>Small line under a section's rows - credits, caveats.</summary>
        private static UITK.Label SectionFootnote(string text)
        {
            var l = MakeText(text, Glass.Tiny, Glass.Muted);
            l.style.whiteSpace = UITK.WhiteSpace.Normal;
            l.style.marginBottom = Gap;
            return l;
        }

        private static UITK.Label Note(string text)
        {
            var l = MakeText(text, Glass.Small, Glass.Muted);
            l.style.whiteSpace = UITK.WhiteSpace.Normal;
            l.style.marginBottom = 12;
            return l;
        }

        private UITK.Button MakeFooterButton(string text, Color rest, bool blinks, Action onClick)
        {
            var b = new UITK.Button { text = text.ToUpperInvariant() };
            Flatten(b);
            b.style.height = 48;
            b.style.minWidth = 128;
            b.style.marginLeft = Gap;
            b.style.paddingLeft = b.style.paddingRight = Pad;
            b.style.fontSize = Glass.Body;
            b.style.unityTextAlign = TextAnchor.MiddleCenter;
            b.focusable = false;

            var face = new Face(b, rest);
            _lasting.Add(face);
            b.clicked += () =>
            {
                onClick();
                if (blinks) face.Blink();
            };
            return b;
        }

        /// <summary>A button on a row: darker than the row, as the game has them.</summary>
        private static UITK.Button MakeRowButton(string text, float width, Func<bool> chosen, out Face face)
        {
            var b = new UITK.Button { text = text };
            Flatten(b);
            b.style.height = 32;
            b.style.width = width;
            b.style.flexShrink = 0;
            b.style.marginLeft = Gap;
            b.style.fontSize = Glass.Small;
            b.style.unityTextAlign = TextAnchor.MiddleCenter;
            b.focusable = false;
            face = new Face(b, Glass.Well, chosen);
            return b;
        }

        /// <summary>Switch a button on, or off and dimmed.</summary>
        private static void SetOn(UITK.Button button, bool on)
        {
            button.SetEnabled(on);
            button.style.opacity = on ? 1f : Off;
        }

        /// <summary>Stretch an element over the whole of what it is in.</summary>
        private static void Cover(UITK.VisualElement e)
        {
            e.style.position = UITK.Position.Absolute;
            e.style.left = e.style.top = e.style.right = e.style.bottom = 0;
        }

        /// <summary>Square corners, no border, and nothing round or inside it but what is put there.</summary>
        private static void Flatten(UITK.VisualElement e)
        {
            SetMargin(e, 0f);
            SetPadding(e, 0f, 0f);
            e.style.borderTopWidth = e.style.borderBottomWidth = e.style.borderLeftWidth = e.style.borderRightWidth = 0f;
            e.style.borderTopLeftRadius = e.style.borderTopRightRadius = 0f;
            e.style.borderBottomLeftRadius = e.style.borderBottomRightRadius = 0f;
        }

        private static void SetMargin(UITK.VisualElement e, float margin) =>
            e.style.marginLeft = e.style.marginRight = e.style.marginTop = e.style.marginBottom = margin;

        private static void SetPadding(UITK.VisualElement e, float sides, float ends)
        {
            e.style.paddingLeft = e.style.paddingRight = sides;
            e.style.paddingTop = e.style.paddingBottom = ends;
        }

        // ------------------------------------------------------------------
        // Fading
        // ------------------------------------------------------------------

        // The game's own window fade. Kept as an object, and only touched in methods of their own,
        // so that an update which drops the class costs the fade and not the menu.
        private object _fade;
        private bool _cannotFade;

        private void SetPanelShown(bool shown)
        {
            if (!_cannotFade)
            {
                try
                {
                    if (shown) FadeIn();
                    else FadeOut();
                    return;
                }
                catch (Exception e)
                {
                    _cannotFade = true;
                    Debug.Log("[MaxPractice] The menu opens and closes without its fade: " + e.Message);
                }
            }
            _panel.style.opacity = 1f;
            _panel.style.display = shown ? UITK.DisplayStyle.Flex : UITK.DisplayStyle.None;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void FadeIn()
        {
            if (!(_fade is UITransitionPlayer)) _fade = new UITransitionPlayer(_panel);
            ((UITransitionPlayer)_fade).Show(FadeTransition.Window);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void FadeOut()
        {
            if (!(_fade is UITransitionPlayer)) _fade = new UITransitionPlayer(_panel);
            ((UITransitionPlayer)_fade).Hide(FadeTransition.Window);
        }

        // ------------------------------------------------------------------
        // Keybind capture
        // ------------------------------------------------------------------

        // The game's own words for it.
        private const string CapturePrompt = "Press a key or a key combination";
        private const string CaptureRelease = "Release to confirm";
        private const string BindText = "BIND";

        private void StartCapture(UITK.Button button, Face face, string title, Action<string> onCommit)
        {
            _isCapturing = true;
            _captureButton = button;
            _captureFace = face;
            _captureCommit = onCommit;
            _captureStarted = false;
            _captureWindowEnd = 0f;
            _captureLastBestAt = 0f;
            _captureBestWeight = -1;
            _captureBestChord = default;

            if (_captureButton != null) _captureButton.text = "...";
            _captureFace?.Paint();

            if (_captureTitle != null) _captureTitle.text = title.ToUpperInvariant();
            if (_captureLabel != null) _captureLabel.text = CapturePrompt;
            _captureKeys?.Clear();
            if (_captureOverlay != null)
            {
                _captureOverlay.style.display = UITK.DisplayStyle.Flex;
                _captureOverlay.BringToFront();
            }
        }

        /// <summary>The keys held so far, in the window that listens for them.</summary>
        private void ShowCaptured(MaxPracticeKeybindManager.KeyChord chord)
        {
            if (_captureLabel != null) _captureLabel.text = CaptureRelease;
            if (_captureKeys == null) return;
            _captureKeys.Clear();
            UITK.VisualElement keys = MakeKeys(chord);
            keys.style.marginRight = 0f;
            _captureKeys.Add(keys);
        }

        private void FinishCapture(string spec)
        {
            _isCapturing = false;
            if (_captureOverlay != null) _captureOverlay.style.display = UITK.DisplayStyle.None;
            _captureCommit?.Invoke(spec);
            ResetCaptureButton();
        }

        private void CancelCapture()
        {
            if (!_isCapturing) return;
            _isCapturing = false;
            if (_captureOverlay != null) _captureOverlay.style.display = UITK.DisplayStyle.None;
            ResetCaptureButton();
        }

        private void ResetCaptureButton()
        {
            Face face = _captureFace;
            if (_captureButton != null) _captureButton.text = BindText;
            _captureButton = null;
            _captureFace = null;
            _captureCommit = null;
            face?.Paint();   // no longer the chosen one
        }

        private int ChordWeight(MaxPracticeKeybindManager.KeyChord chord)
        {
            int w = chord.Keys != null ? chord.Keys.Length : 0;
            if (chord.Ctrl) w++;
            if (chord.Shift) w++;
            if (chord.Alt) w++;
            return w;
        }

        /// <summary>
        /// Every KeyCode that can appear in a chord, in ascending order, resolved once.
        ///
        /// SnapshotCurrentChord used to walk `Enum.GetValues(typeof(KeyCode))` directly, and it
        /// is called on every frame of a keybind capture. That allocates a fresh ~430-entry
        /// array each time, and `foreach` over the non-generic Array enumerator BOXES every
        /// element - so holding a key down for a second cost tens of thousands of short-lived
        /// objects. The allowed set is a pure function of two static predicates and never
        /// changes, so it is built on first use and kept.
        /// </summary>
        private static KeyCode[] _capturableKeys;

        private static KeyCode[] CapturableKeys()
        {
            if (_capturableKeys != null) return _capturableKeys;

            var found = new List<KeyCode>();
            foreach (KeyCode k in Enum.GetValues(typeof(KeyCode)))
            {
                if (!MaxPracticeKeybindManager.IsAllowedKey(k)) continue;
                if (MaxPracticeKeybindManager.IsModifierKey(k)) continue;
                if (k == KeyCode.F3) continue;   // this menu's own: it would run the command each time it opens
                found.Add(k);
            }
            found.Sort();
            _capturableKeys = found.ToArray();
            return _capturableKeys;
        }

        // Refilled per call rather than reallocated. Only the ToArray below escapes.
        private readonly List<KeyCode> _chordScratch = new List<KeyCode>();

        private MaxPracticeKeybindManager.KeyChord SnapshotCurrentChord()
        {
            var kb = Keyboard.current;
            bool ctrl = (kb?.leftCtrlKey?.isPressed ?? false) || (kb?.rightCtrlKey?.isPressed ?? false);
            bool shift = (kb?.leftShiftKey?.isPressed ?? false) || (kb?.rightShiftKey?.isPressed ?? false);
            bool alt = (kb?.leftAltKey?.isPressed ?? false) || (kb?.rightAltKey?.isPressed ?? false);

            var keys = _chordScratch;
            keys.Clear();

            // CapturableKeys is already sorted ascending and this appends in order, so the
            // explicit re-sort the old code did here is redundant.
            KeyCode[] candidates = CapturableKeys();
            for (int i = 0; i < candidates.Length; i++)
            {
                if (IsKeyPressed(candidates[i])) keys.Add(candidates[i]);
            }

            return new MaxPracticeKeybindManager.KeyChord
            {
                Keys = keys.ToArray(),
                Ctrl = ctrl,
                Shift = shift,
                Alt = alt,
            };
        }

        private bool AnyInputPressedThisFrame()
        {
            var kb = Keyboard.current;
            var mouse = Mouse.current;
            return (kb != null && kb.anyKey.wasPressedThisFrame) ||
                   (mouse?.leftButton.wasPressedThisFrame ?? false) ||
                   (mouse?.rightButton.wasPressedThisFrame ?? false) ||
                   (mouse?.middleButton.wasPressedThisFrame ?? false) ||
                   (mouse?.forwardButton?.wasPressedThisFrame ?? false) ||
                   (mouse?.backButton?.wasPressedThisFrame ?? false);
        }

        private bool HasAnyInputDown()
        {
            var kb = Keyboard.current;
            var mouse = Mouse.current;
            return (kb != null && kb.anyKey.isPressed) ||
                   (mouse != null &&
                    (mouse.leftButton.isPressed || mouse.rightButton.isPressed || mouse.middleButton.isPressed ||
                     (mouse.forwardButton?.isPressed ?? false) || (mouse.backButton?.isPressed ?? false)));
        }

        private void ProcessKeybindInputs()
        {
            var kb = Keyboard.current;
            if (kb == null && Mouse.current == null) return;
            if (kb == null) return;
            if (IsChatOpen()) return;

            var bindings = MaxPracticeKeybindManager.GetBindings();
            foreach (var kvp in bindings)
            {
                var chord = kvp.Key;
                if (chord.Ctrl != kb.ctrlKey.isPressed) continue;
                if (chord.Shift != kb.shiftKey.isPressed) continue;
                if (chord.Alt != kb.altKey.isPressed) continue;

                bool hasKeys = chord.Keys != null && chord.Keys.Length > 0;
                bool allPressed = true;
                bool anyPressedThisFrame = false;

                if (hasKeys)
                {
                    for (int i = 0; i < chord.Keys.Length; i++)
                    {
                        var key = chord.Keys[i];
                        if (!IsKeyPressed(key)) { allPressed = false; break; }
                        if (WasKeyPressedThisFrame(key)) anyPressedThisFrame = true;
                    }
                    if (!allPressed || !anyPressedThisFrame) continue;
                }
                else
                {
                    bool modPressed = (chord.Ctrl && (kb.leftCtrlKey.wasPressedThisFrame || kb.rightCtrlKey.wasPressedThisFrame)) ||
                                      (chord.Shift && (kb.leftShiftKey.wasPressedThisFrame || kb.rightShiftKey.wasPressedThisFrame)) ||
                                      (chord.Alt && (kb.leftAltKey.wasPressedThisFrame || kb.rightAltKey.wasPressedThisFrame));
                    if (!modPressed) continue;
                }

                SendCommand(kvp.Value);
            }
        }

        private static bool IsKeyPressed(KeyCode kc)
        {
            var mouse = Mouse.current;
            switch (kc)
            {
                case KeyCode.Mouse0: return mouse?.leftButton.isPressed ?? false;
                case KeyCode.Mouse1: return mouse?.rightButton.isPressed ?? false;
                case KeyCode.Mouse2: return mouse?.middleButton.isPressed ?? false;
                case KeyCode.Mouse3: return mouse?.forwardButton?.isPressed ?? false;
                case KeyCode.Mouse4: return mouse?.backButton?.isPressed ?? false;
            }

            var kb = Keyboard.current;
            if (kb == null) return false;
            var key = KeyCodeToKey(kc);
            return key != Key.None && kb[key].isPressed;
        }

        private static bool WasKeyPressedThisFrame(KeyCode kc)
        {
            var mouse = Mouse.current;
            switch (kc)
            {
                case KeyCode.Mouse0: return mouse?.leftButton.wasPressedThisFrame ?? false;
                case KeyCode.Mouse1: return mouse?.rightButton.wasPressedThisFrame ?? false;
                case KeyCode.Mouse2: return mouse?.middleButton.wasPressedThisFrame ?? false;
                case KeyCode.Mouse3: return mouse?.forwardButton?.wasPressedThisFrame ?? false;
                case KeyCode.Mouse4: return mouse?.backButton?.wasPressedThisFrame ?? false;
            }

            var kb = Keyboard.current;
            if (kb == null) return false;
            var key = KeyCodeToKey(kc);
            return key != Key.None && kb[key].wasPressedThisFrame;
        }

        private static Key KeyCodeToKey(KeyCode kc)
        {
            if (kc >= KeyCode.A && kc <= KeyCode.Z)
                return (Key)((int)Key.A + (kc - KeyCode.A));
            // Here 0 comes after 9, not before 1.
            if (kc == KeyCode.Alpha0) return Key.Digit0;
            if (kc >= KeyCode.Alpha1 && kc <= KeyCode.Alpha9)
                return (Key)((int)Key.Digit1 + (kc - KeyCode.Alpha1));
            if (kc >= KeyCode.Keypad0 && kc <= KeyCode.Keypad9)
                return (Key)((int)Key.Numpad0 + (kc - KeyCode.Keypad0));
            if (kc >= KeyCode.F1 && kc <= KeyCode.F12)
                return (Key)((int)Key.F1 + (kc - KeyCode.F1));
            switch (kc)
            {
                case KeyCode.Space: return Key.Space;
                case KeyCode.Tab: return Key.Tab;
                case KeyCode.Escape: return Key.Escape;
                case KeyCode.Backspace: return Key.Backspace;
                case KeyCode.Return: return Key.Enter;
                case KeyCode.LeftControl: return Key.LeftCtrl;
                case KeyCode.RightControl: return Key.RightCtrl;
                case KeyCode.LeftShift: return Key.LeftShift;
                case KeyCode.RightShift: return Key.RightShift;
                case KeyCode.LeftAlt: return Key.LeftAlt;
                case KeyCode.RightAlt: return Key.RightAlt;
                case KeyCode.UpArrow: return Key.UpArrow;
                case KeyCode.DownArrow: return Key.DownArrow;
                case KeyCode.LeftArrow: return Key.LeftArrow;
                case KeyCode.RightArrow: return Key.RightArrow;
                case KeyCode.LeftBracket: return Key.LeftBracket;
                case KeyCode.RightBracket: return Key.RightBracket;
                case KeyCode.Semicolon: return Key.Semicolon;
                case KeyCode.Quote: return Key.Quote;
                case KeyCode.Comma: return Key.Comma;
                case KeyCode.Period: return Key.Period;
                case KeyCode.Slash: return Key.Slash;
                case KeyCode.Backslash: return Key.Backslash;
                case KeyCode.BackQuote: return Key.Backquote;
                case KeyCode.Minus: return Key.Minus;
                case KeyCode.Equals: return Key.Equals;
                default: return Key.None;
            }
        }

        // ------------------------------------------------------------------
        // Chat
        // ------------------------------------------------------------------

        // UIManager no longer exposes its views; the chat is found once and cached. A
        // destroyed UIChat compares equal to null, which sends us looking again.
        private static UIChat _gameChat;
        private static float _nextChatLookup;
        private static System.Reflection.MethodInfo _chatStopInput;
        private static bool _chatStopInputResolved;

        private static UIChat GameChat()
        {
            if (_gameChat != null) return _gameChat;
            if (Time.unscaledTime < _nextChatLookup) return null;

            _nextChatLookup = Time.unscaledTime + 1f;
            _gameChat = FindAnyObjectByType<UIChat>(FindObjectsInactive.Include);
            return _gameChat;
        }

        private static bool IsChatOpen()
        {
            try
            {
                var chat = GameChat();
                if (chat != null && chat.IsFocused) return true;
            }
            catch { }
            return false;
        }

        /// <summary>
        /// Drop the game's chat input if it is focused, and give the keyboard back to the
        /// panel. StopInput is UIChat's own close path - the same one its Esc and submit
        /// handlers use - so it tears down the text field the way the game expects,
        /// rather than us hiding a still-focused field. It is private, hence the lookup.
        /// </summary>
        private static void CloseGameChat()
        {
            try
            {
                var chat = GameChat();
                if (chat == null || !chat.IsFocused) return;

                if (!_chatStopInputResolved)
                {
                    _chatStopInputResolved = true;
                    _chatStopInput = HarmonyLib.AccessTools.Method(typeof(UIChat), "StopInput", Type.EmptyTypes);
                    if (_chatStopInput == null)
                        Debug.LogWarning("[MaxPractice] UIChat.StopInput not found; an already-open chat " +
                                         "will stay open over the F3 panel.");
                }

                _chatStopInput?.Invoke(chat, null);
            }
            catch { }
        }

        /// <summary>
        /// Send a chat line as the local player. This is the request the chat box itself
        /// raises on submit; ChatManager answers it by trimming the text and sending the
        /// RPC. (ChatManager.Client_SendChatMessage is private now.)
        /// </summary>
        private static void TrySendChat(string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            try
            {
                EventManager.Trigger(new ChatMessageSendRequested(text, false));
            }
            catch { }
        }
    }
}
