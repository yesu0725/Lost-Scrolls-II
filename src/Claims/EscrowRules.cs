using System;
using System.Collections.Generic;

namespace LostScrollsII.Claims
{
    // The decisions about a companion summoned out of escrow (docs/Claim-Box.md),
    // free of game types so they can be exercised outside the game.
    public static class EscrowRules
    {
        // Is this claim id a return of the totem(s) deposited under this escrow id?
        public static bool IsReturnOf(string claimId, string escrowId)
        {
            if (string.IsNullOrEmpty(claimId) || string.IsNullOrEmpty(escrowId)) return false;
            var id = "totem|" + escrowId;
            return claimId == id || claimId.StartsWith(id + "|", StringComparison.Ordinal);
        }

        // Should this client reseal and despawn its summoned companion now?
        // "No such event" only counts once the server's snapshot has arrived.
        public static bool ClientShouldResolve(bool ownsCompanion, bool haveSnapshot, bool entryExists,
            bool sameDeposit, bool running, bool matchFound, bool matchDecided)
        {
            if (!ownsCompanion || !haveSnapshot) return false;
            if (!entryExists || !sameDeposit || !running || !matchFound) return true;
            return matchDecided;
        }

        // Fold a reseal into the held totems, keyed by companion id. A held member
        // that was not resealed is kept (it may only be out of range) unless it is
        // known to have died.
        public static List<string> Merge(IList<string> held, IList<string> resealed,
            Func<string, string> companionId, Func<string, bool> died)
        {
            var result = new List<string>();
            foreach (var old in held)
            {
                var id = companionId(old);
                string replacement = null;
                foreach (var fresh in resealed)
                    if (companionId(fresh) == id) { replacement = fresh; break; }
                if (replacement != null) result.Add(replacement);
                else if (held.Count == 1 || !died(id)) result.Add(old);
            }
            return result;
        }
    }
}
