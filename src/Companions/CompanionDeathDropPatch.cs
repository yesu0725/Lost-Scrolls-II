using System.Collections.Generic;
using HarmonyLib;
using LostScrollsII.Companions;
using UnityEngine;

namespace LostScrollsII.Patches
{
    // When a recruited Dvergr dies, spill everything in its pack onto the ground so
    // the owner can recover it (feedback item) — the same courtesy a dropped chest
    // gives. Runs on the companion's ZDO owner only, so the items drop exactly once
    // in multiplayer. Vanilla `ItemDrop.DropItem` spawns the normal world pickups.
    [HarmonyPatch(typeof(Character), nameof(Character.OnDeath))]
    public static class CompanionDeathDropPatch
    {
        public static void Prefix(Character __instance)
        {
            if (__instance == null) return;
            var companion = __instance.GetComponent<DvergrCompanion>();
            if (companion == null) return;

            // Death marker on the OWNER's map (client-side like the live pins), placed
            // whether or not the pack held items. OnDeath runs on the ZDO owner, which
            // for a player's companion is normally the owner's client — so its local
            // player matches and the marker lands on the right map.
            var localOwner = Player.m_localPlayer;
            if (localOwner != null && companion.OwnerId != 0L && companion.IsOwner(localOwner))
                CompanionMapPins.AddDeathMarker(companion.DisplayName, __instance.transform.position);

                // The live pin is replaced by the death marker; stop remembering
                // where this ally was, or the map would show both.
                CompanionMapPins.Forget(companion);

            // A dead match companion is not resealed (party entries drop it).
            var sworn = __instance.GetComponent<TournamentCombatant>();
            if (sworn != null && !string.IsNullOrEmpty(sworn.EscrowId))
                Claims.ClaimSync.ReportDied(sworn.EscrowId, companion.CompanionId);

            var inv = __instance.GetComponent<CompanionInventory>();
            var inventory = inv != null ? inv.Inventory : null;
            if (inventory == null || inventory.NrOfItems() == 0) return;

            // Only the owner of the ZDO spills the pack, so the drops aren't
            // duplicated across clients.
            var nview = __instance.GetComponent<ZNetView>();
            if (nview != null && nview.IsValid() && !nview.IsOwner()) return;

            var pos = __instance.transform.position + Vector3.up * 0.5f;
            foreach (var item in new List<ItemDrop.ItemData>(inventory.GetAllItems()))
            {
                if (item == null) continue;
                // Small scatter so the drops don't all stack on one point.
                var offset = new Vector3(Random.Range(-0.6f, 0.6f), 0f, Random.Range(-0.6f, 0.6f));
                ItemDrop.DropItem(item, item.m_stack, pos + offset, Quaternion.identity);
            }
            inventory.RemoveAll();

            Plugin.Log.LogInfo("[inventory] Companion died — spilled its pack to the ground.");
        }
    }
}
