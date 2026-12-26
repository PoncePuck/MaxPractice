// MenuInputBlock.cs - make the game treat the F3 panel as one of its own views.
//
// The game's UI is state-driven. Every frame UIManager walks its list of registered
// UIViews and derives GlobalStateManager.UIState from them:
//
//     IsMouseRequired    = any view CapturesInput
//     IsGameInputBlocked = any view BlocksGameInput, or captures input without
//                          AllowsGameInputWhileCapturing
//
// and everything else follows from that state: ApplicationManager shows or locks the
// cursor, PlayerInput stops feeding the skater, and UINavigator refuses to open chat or
// the scoreboard. Esc is offered to each view in turn (HandleCancel) before it is
// allowed to open the pause menu.
//
// MaxPracticeUI builds its panel by hand and was never in that list, so it used to
// fake the same effects from outside: it wrote isMouseRequired through
// GlobalStateManager.SetUIState, reflected into UIManager.CheckMouseRequirement to hand
// the mouse back, and Harmony-prefixed UIManager's two chat-open callbacks. None of
// those hooks exist any more - UIState is a read-only record recomputed from the views
// every frame, so a value written from outside lasts exactly one frame.
//
// The replacement is this component: a real UIView, registered through
// UIManager.RegisterView, that owns no visuals at all. It reports itself visible for
// exactly as long as the panel is open and lets the game draw its own conclusions.
// The panel's elements stay where MaxPracticeUI puts them; the view's "View" is an
// empty, unpickable host element, there because a UIView must resolve to something.
//
// Client-only by construction - the plugin adds it next to MaxPracticeUI, which is
// never created on a dedicated server.

using UnityEngine.UIElements;

namespace MaxPractice
{
    internal sealed class MenuInputBlock : UIView
    {
        private VisualElement _host;

        /// <summary>
        /// True once UIManager has attached this view, i.e. once the game is deriving
        /// cursor and input state from it. MaxPracticeUI falls back to driving the cursor
        /// itself while this is false.
        /// </summary>
        internal static bool IsAttached { get; private set; }

        public override void Awake()
        {
            base.Awake();

            // "While visible": the mouse is required, and game input blocked, for as long
            // as ShouldBeVisible holds.
            InputCapture = UIInputCapture.WhileVisible;
            UIManager.RegisterView(this);
        }

        public override void OnDestroy()
        {
            IsAttached = false;

            // Detaches the view, which removes the host element with it.
            UIManager.UnregisterView(this);
            _host = null;

            base.OnDestroy();
        }

        protected override bool ShouldBeVisible => MaxPracticeUI.MenuOwnsKeyboard;

        /// <summary>
        /// Read straight from the panel rather than from IsVisible, which only catches up
        /// on UIManager's next Update. UINavigator consults this from the Input System's
        /// own update when the chat or scoreboard key is pressed, so going through
        /// IsVisible would leave a one-frame gap right after the panel opens.
        /// </summary>
        public override bool BlocksGameInput => MaxPracticeUI.MenuOwnsKeyboard;

        /// <summary>The game darkens the rink behind its own windows. Have it do the same behind the panel.</summary>
        public override bool DimsScene => MaxPracticeUI.MenuOwnsKeyboard;

        /// <summary>
        /// Esc with the panel up belongs to the panel. Returning true stops UINavigator
        /// from also opening the pause menu behind it. The panel does its own closing (or
        /// cancels a key capture) from MaxPracticeUI.Update, which sees the same key
        /// press later in this frame - so there is nothing to do here but claim it.
        /// </summary>
        protected override bool HandleCancel()
        {
            return MaxPracticeUI.MenuOwnsKeyboard;
        }

        /// <summary>
        /// Called on attach, and again whenever the game reloads its UI and hands every
        /// view a new root.
        /// </summary>
        protected override VisualElement ResolveView(VisualElement root)
        {
            _host?.RemoveFromHierarchy();

            _host = new VisualElement { name = "MaxPractice_MenuView" };
            _host.pickingMode = PickingMode.Ignore;
            _host.style.position = Position.Absolute;
            _host.style.width = 0;
            _host.style.height = 0;
            root.Add(_host);

            IsAttached = true;
            return _host;
        }
    }
}
