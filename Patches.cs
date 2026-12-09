using HarmonyLib;
using SFS.Input;
using SFS.World;

namespace WorldBuildMod
{
    /// <summary>
    /// Intercepts World scene pointer/scroll callbacks when WorldBuild UI or part dragging owns input.
    /// </summary>
    internal static class Patches
    {
        [HarmonyPatch(typeof(PlayerController), "OnDrag")]
        private static class Patch_PlayerController_OnDrag
        {
            private static bool Prefix(DragData data)
            {
                var ctrl = WorldBuildController.Instance;
                if (ctrl != null && ctrl.ShouldBlockWorldDrag())
                    return false;
                return true;
            }
        }

        [HarmonyPatch(typeof(PlayerController), "OnInputEnd")]
        private static class Patch_PlayerController_OnInputEnd
        {
            private static bool Prefix(OnInputEndData data)
            {
                var ctrl = WorldBuildController.Instance;
                if (ctrl != null && ctrl.ShouldBlockWorldClick())
                    return false;
                return true;
            }
        }

        [HarmonyPatch(typeof(PlayerController), "OnZoom")]
        private static class Patch_PlayerController_OnZoom
        {
            private static bool Prefix(ZoomData data)
            {
                var ctrl = WorldBuildController.Instance;
                if (ctrl != null && ctrl.ShouldBlockWorldZoom())
                    return false;
                return true;
            }
        }

        [HarmonyPatch(typeof(ArrowkeysDrawer), "PushTurnAxis")]
        private static class Patch_ArrowkeysDrawer_PushTurnAxis
        {
            private static bool Prefix(Arrowkeys_Local ___arrowkeys)
            {
                var ctrl = WorldBuildController.Instance;
                if (ctrl != null && ctrl.IsBuildModeActive)
                {
                    if (!object.ReferenceEquals(___arrowkeys, null) && ___arrowkeys.Value != null)
                        ___arrowkeys.Value.turnAxis.Value = 0f;
                    return false;
                }
                return true;
            }
        }
    }
}
