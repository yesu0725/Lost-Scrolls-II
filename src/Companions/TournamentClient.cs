using System.Collections.Generic;
using UnityEngine;
using LostScrollsII.Ranking;

namespace LostScrollsII.Companions
{
    // A tag put on a companion summoned for a tournament match, so the client can
    // find it again to reseal + despawn when the match resolves.
    public class TournamentCombatant : MonoBehaviour
    {
        public string EntrantId;
        public bool Party;
        public int Round;

        // Which system summoned this companion — the tournament bracket or the
        // staked duel-invite board (LeaderboardSync.ContextTournament / ContextInvite).
        // The summon, reseal and despawn are identical for both; only "is my match
        // over?" is looked up in a different place.
        public string Context = Ranking.LeaderboardSync.ContextTournament;

        // The deposit this companion stands in for (also on its ZDO).
        public string EscrowId;

        // Restore the tag on a companion loaded after a relog or restart.
        public static void Attach(DvergrCompanion companion, ZDO zdo)
        {
            var escrowId = zdo.GetString(Claims.MatchEscrow.KeyEscrow, "");
            if (string.IsNullOrEmpty(escrowId)) return;
            var tag = companion.GetComponent<TournamentCombatant>() ?? companion.gameObject.AddComponent<TournamentCombatant>();
            tag.EscrowId = escrowId;
            tag.EntrantId = zdo.GetString(Claims.MatchEscrow.KeyEntrant, "");
            tag.Context = zdo.GetString(Claims.MatchEscrow.KeyContext, Ranking.LeaderboardSync.ContextTournament);
            tag.Round = zdo.GetInt(Claims.MatchEscrow.KeyRound, 0);
            tag.Party = zdo.GetBool(Claims.MatchEscrow.KeyParty, false);
        }
    }

    // Client-side driver for the escrow tournament (docs/Tournaments.md — escrow &
    // auto-summon). Lives on the plugin GameObject (added in Plugin.Awake).
    //
    //  - SummonForMatch: on the owner's client, rebuild the escrowed companion(s)
    //    from their totem payload(s), place them by the owner, enter duel mode
    //    against the assigned opponent, and tag them.
    //  - Update (1 Hz): when a summoned entrant's match has resolved (read from the
    //    synced TournamentState) — or the tournament ended / the entrant was
    //    released — reseal the companion(s) back into escrow with their updated
    //    level/XP and despawn them. Each client only ever touches its OWN
    //    combatants (1v1: one; party: the whole team, sharing an entrant id), so no
    //    cross-client coordination is needed.
    public class TournamentClient : MonoBehaviour
    {
        private static TournamentClient _instance;
        private float _tick;

        private void Awake() => _instance = this;

        public static void SummonForMatch(Player owner, string entrantId, string mode,
            string opponentEntrantId, string opponentLabel, int round, List<string> payloads,
            string context = null, string escrowId = null)
        {
            if (owner == null || payloads == null || payloads.Count == 0) return;

            // An earlier stand-in for this deposit (already folded into these
            // payloads by the server) must not outlive the new one.
            if (!string.IsNullOrEmpty(escrowId))
                foreach (var old in new List<DvergrCompanion>(DvergrCompanion.All))
                {
                    var t = old != null ? old.GetComponent<TournamentCombatant>() : null;
                    if (t != null && t.EscrowId == escrowId) { t.EscrowId = null; t.EntrantId = null; old.DespawnToTotem(true); }
                }

            bool party = mode == "party";
            long opponentOwner = 0L;
            if (party) long.TryParse(opponentEntrantId, out opponentOwner);

            int i = 0;
            int summoned = 0;
            foreach (var payload in payloads)
            {
                var totem = TotemConversionService.BuildTotemFromPayload(payload);
                if (totem == null) continue;

                // Spread members out beside the owner.
                Vector3 pos = owner.transform.position
                    + owner.transform.forward * 1.5f
                    + owner.transform.right * (i % 2 == 0 ? 1.4f : -1.4f) * (1 + i / 2);

                var go = TotemConversionService.SummonAt(owner, totem, pos);
                var comp = go != null ? go.GetComponent<DvergrCompanion>() : null;
                if (comp == null) continue;

                // Enter every match at full health regardless of the HP it was
                // sealed at (Heal, never SetHealth — see MeadFeedingService).
                var character = go.GetComponent<Character>();
                if (character != null) character.Heal(character.GetMaxHealth(), true);

                if (party)
                {
                    comp.DuelOpponentOwner = opponentOwner;
                    comp.EnterPartyDuelMode();
                }
                else
                {
                    comp.DuelOpponentId = opponentEntrantId;
                    comp.EnterDuelMode();
                }

                var tag = go.GetComponent<TournamentCombatant>() ?? go.AddComponent<TournamentCombatant>();
                tag.EntrantId = entrantId;
                tag.Party = party;
                tag.Round = round;
                tag.Context = string.IsNullOrEmpty(context) ? LeaderboardSync.ContextTournament : context;
                tag.EscrowId = escrowId;
                Claims.MatchEscrow.Tag(comp, escrowId, entrantId, tag.Context, round, party);
                i++; summoned++;
            }

            // Top-left, not centred: a summon can land while the player still has
            // the F7 panel open (they just pressed Ready), and a centred line draws
            // behind it.
            if (summoned > 0 && MessageHud.instance != null)
                MessageHud.instance.ShowMessage(MessageHud.MessageType.TopLeft,
                    $"Your companion enters the arena — opponent: {opponentLabel}.");
        }

        private void Update()
        {
            _tick += Time.deltaTime;
            if (_tick < 1f) return;
            _tick = 0f;
            ResolveFinishedMatches();

            // This component lives on the plugin GameObject, so it also ticks on a
            // dedicated server (where there is no local Player at all). That makes it
            // the natural home for the two server-side upkeep passes the wagered
            // systems need: expiring an unfilled tournament and clearing settled
            // duel invites. Both no-op instantly off the server.
            if (ZNet.instance != null && ZNet.instance.IsServer())
            {
                TournamentService.Tick();
                DuelInviteService.Tick();
            }
        }

        // Group this client's combatants by entrant, and finish any whose match is
        // decided (or whose tournament/entry is gone).
        private static readonly Dictionary<string, List<DvergrCompanion>> _byEntrant = new Dictionary<string, List<DvergrCompanion>>();

        private void ResolveFinishedMatches()
        {
            _byEntrant.Clear();
            var lp = Player.m_localPlayer;
            if (lp == null) return;
            foreach (var c in DvergrCompanion.All)
            {
                // Everyone sees the tag; only the owner's client settles it.
                if (c == null || c.OwnerId != lp.GetPlayerID()) continue;
                var tag = c.GetComponent<TournamentCombatant>();
                if (tag == null || string.IsNullOrEmpty(tag.EntrantId)) continue;
                var group = tag.EntrantId + "\n" + tag.EscrowId;
                if (!_byEntrant.TryGetValue(group, out var list))
                {
                    list = new List<DvergrCompanion>();
                    _byEntrant[group] = list;
                }
                list.Add(c);
            }
            if (_byEntrant.Count == 0) return;

            foreach (var kv in _byEntrant)
            {
                var members = kv.Value;
                var tag0 = members[0].GetComponent<TournamentCombatant>();
                var entrantId = tag0.EntrantId;
                int round = tag0?.Round ?? 0;
                var context = tag0?.Context ?? LeaderboardSync.ContextTournament;
                if (!MatchDecided(entrantId, tag0.EscrowId, round, context)) continue;

                // Reseal all members of this entrant with their current (leveled-up)
                // state, then despawn them back into escrow.
                var payloads = new List<string>();
                foreach (var c in members)
                {
                    var totem = TotemConversionService.CreateTotem(c, true);
                    if (totem != null) payloads.Add(TotemConversionService.SerializePayload(totem));
                }
                if (payloads.Count > 0) LeaderboardSync.SendReseal(entrantId, payloads, tag0.EscrowId);
                foreach (var c in members) c.DespawnToTotem(true);
            }
        }

        // A summoned entrant is "done" when its event ended, its entry is gone, or
        // its match now has a winner (EscrowRules.ClientShouldResolve). Both wagered
        // systems reach this from the same 1 Hz pass.
        private static bool MatchDecided(string entrantId, string escrowId, int round, string context)
        {
            bool anyDeposit = string.IsNullOrEmpty(escrowId);
            if (context == LeaderboardSync.ContextInvite)
            {
                var invite = DuelInviteService.FindByEntrant(entrantId);
                bool same = invite != null && (anyDeposit
                    || DuelInviteService.EscrowId(invite, invite.IsHostEntrant(entrantId)) == escrowId);
                // Running is the only phase with a companion out; anything else is over.
                return Claims.EscrowRules.ClientShouldResolve(true, DuelInviteService.HaveSnapshot,
                    invite != null, same, invite != null && invite.phase == "running", true, false);
            }

            var s = TournamentService.FindByEntrant(entrantId);
            var entrant = s?.Find(entrantId);
            TournamentMatch match = null;
            if (s != null)
                foreach (var m in s.matches)
                    if (m.round == round && (m.aId == entrantId || m.bId == entrantId)) { match = m; break; }
            return Claims.EscrowRules.ClientShouldResolve(true, TournamentService.HaveSnapshot,
                entrant != null,
                entrant != null && (anyDeposit || TournamentService.EscrowId(s, entrant) == escrowId),
                s != null && s.active && s.phase == "running",
                match != null, match != null && !string.IsNullOrEmpty(match.winnerId));
        }
    }
}
