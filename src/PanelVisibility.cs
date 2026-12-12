namespace CodexUsageMonitor
{
    internal static class PanelVisibility
    {
        internal static bool ShouldDismiss(bool preview, bool pointerOverCapsule, bool pointerOverPanel,
            bool panelActive, bool ownedDialogOpen, bool targetForeground)
        {
            if (ownedDialogOpen) return false;
            if (preview) return !targetForeground || (!pointerOverCapsule && !pointerOverPanel);
            return !panelActive;
        }
    }
}
