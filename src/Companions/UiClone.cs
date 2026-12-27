using UnityEngine;

namespace LostScrollsII.Companions
{
    // Clones a vanilla UI widget into one of our own panels.
    //
    // Our full-screen panels (the F7 tournament panel, the F8 bounty board) are
    // DontDestroyOnLoad so they survive world loads, and they are furnished with
    // CLONES of InventoryGui's widgets — Valheim's own text and button, so the mod
    // stays vanilla-assets-only. Unity 6 (Valheim 1.0) refuses the obvious call:
    //
    //     Instantiate(sceneObject, persistentParent)
    //
    // logs "Cannot instantiate objects with a parent which is persistent. New
    // object will be created without a parent." — and does exactly that. The
    // clone is orphaned at the scene root, outside every Canvas, so it never
    // renders. On 1.0 that left both panels with nothing on them but the backing
    // image, nine error lines per open, and no exception to catch.
    //
    // Reparenting AFTER the clone exists is allowed and moves it into the
    // persistent scene, which is all the one-argument form ever meant. Every
    // clone into a DontDestroyOnLoad hierarchy must go through here.
    internal static class UiClone
    {
        public static GameObject Under(GameObject source, Transform parent)
        {
            var clone = Object.Instantiate(source);
            if (parent != null) clone.transform.SetParent(parent, false);
            return clone;
        }
    }
}
