namespace LostScrollsII.Companions
{
    // Which of our full-screen panels currently owns input.
    //
    // The input-capture patches (TournamentPanelInputPatches) are deliberately shared
    // rather than duplicated per panel: they encode two fixes that were only found by
    // testing on a live server — that PlayerController.TakeInput is a *different*
    // method from Player.TakeInput (forcing only the latter froze the camera but left
    // click-to-attack and WASD live), and that the ZInput gate must be a postfix
    // because another mod on the server out-orders a prefix. A second copy of that
    // logic would drift from those fixes the first time one of them was revisited.
    //
    // Any new modal panel should be added here rather than growing its own patch set.
    public static class ModalPanels
    {
        // Renaming a companion counts. It is not a full-screen panel, but it wants
        // exactly the same thing: every bind dead until the player is done typing.
        // It used to carry its own ZInput prefixes (CompanionTypingInputPatch, now
        // deleted) and they silently did nothing on a live server — a prefix that
        // returns false is skipped when another mod's prefix returns false first,
        // which is the very reason the patches here are postfixes. Two copies of one
        // gate is how that fix got lost; there is now one.
        public static bool AnyOpen =>
            TournamentRegistration.IsOpen
            || Bounty.BountyBoardPanel.IsOpen
            || CompanionInventoryGui.IsTyping;

        private static int _closedFrame = -10;

        public static void NoteClosed() => _closedFrame = UnityEngine.Time.frameCount;

        // Escape closes our window, and the game's pause menu listens to the same key press.
        // Which of the two sees it first is up to Unity, so the menu is also held back in the
        // frame (and the one after) in which a window was closed. The ranking board (F6) and the
        // bracket are plain vanilla text windows that don't capture input: they count only here.
        public static bool HoldsBackPauseMenu =>
            TextOpen || AnyOpen || UnityEngine.Time.frameCount - _closedFrame <= 1;

        private static bool _textShown;

        public static void NoteTextShown() => _textShown = true;

        // The TextViewer closes itself, so ask it instead of tracking a close.
        private static bool TextOpen
        {
            get
            {
                if (_textShown && (TextViewer.instance == null || !TextViewer.instance.IsVisible()))
                    _textShown = false;
                return _textShown;
            }
        }
    }
}
