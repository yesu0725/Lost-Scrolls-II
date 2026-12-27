using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using LostScrollsII.Companions;
using LostScrollsII.Economy;
using LostScrollsII.Integration;
using LostScrollsII.Ranking;
using UnityEngine;

namespace LostScrollsII.Claims
{
    // The claim box (docs/Claim-Box.md): everything the server owes a player —
    // returned totems, Coins, prizes, Valcoin credits — is written to disk first,
    // then delivered, and removed only when delivery is confirmed.
    //
    //  client -> server  LSII_ClaimReq   "anything for me?" (spawn, every 10 s, de_claim)
    //  server -> client  LSII_ClaimGive  the waiting entries
    //  client -> server  LSII_ClaimAck   applied AND saved to the character
    //
    // The request doubles as the capability signal: a client too old to send it is
    // never sent anything, so its entries simply wait for the update.
    public static class ClaimSync
    {
        private const string RpcRequest = "LSII_ClaimReq";
        private const string RpcGive = "LSII_ClaimGive";
        private const string RpcAck = "LSII_ClaimAck";
        private const string RpcDied = "LSII_EscrowDied";

        private static int _sweepIn;

        // Server: match companions reported dead ("escrowId|companionId").
        private static readonly HashSet<string> _died = new HashSet<string>();

        private static ClaimStore _store;

        // Server, per session: peers that speak the claim protocol.
        private static readonly HashSet<long> _capable = new HashSet<long>();
        private static readonly Dictionary<long, float> _firstSeen = new Dictionary<long, float>();
        private static readonly HashSet<long> _toldOld = new HashSet<long>();
        private static readonly Dictionary<string, float> _nextCredit = new Dictionary<string, float>();

        // Client, per session: entries the player has already been told about.
        private static readonly HashSet<string> _told = new HashSet<string>();

        public static void Register()
        {
            ZRoutedRpc.instance.Register<ZPackage>(RpcRequest, OnRequest);
            ZRoutedRpc.instance.Register<ZPackage>(RpcGive, OnGive);
            ZRoutedRpc.instance.Register<ZPackage>(RpcAck, OnAck);
            ZRoutedRpc.instance.Register<string>(RpcDied, OnDied);
        }

        public static void Reset()
        {
            _store = null;
            _capable.Clear();
            _firstSeen.Clear();
            _toldOld.Clear();
            _nextCredit.Clear();
            _told.Clear();
            _died.Clear();
            _sweepIn = 0;
        }

        // ---- match companions (MatchEscrow) -----------------------------------

        public static bool IsReturned(string escrowId) => _store != null && _store.Returned(escrowId);

        // Only a client that speaks the claim protocol writes the companion's tag,
        // so nothing is summoned from escrow for any other.
        public static bool CanSummon(long ownerId)
        {
            var local = Player.m_localPlayer;
            if (local != null && local.GetPlayerID() == ownerId) return true;
            if (ZNet.instance == null) return false;
            return ZNet.instance.GetPeers().Any(p => p != null && p.IsReady() && _capable.Contains(p.m_uid)
                                                     && RpcTrust.SenderPlayerId(p.m_uid) == ownerId);
        }

        public static void ReportDied(string escrowId, string companionId)
        {
            if (ZRoutedRpc.instance != null)
                ZRoutedRpc.instance.InvokeRoutedRPC(ZRoutedRpc.instance.GetServerPeerID(), RpcDied,
                    escrowId + "\n" + companionId);
        }

        private static void OnDied(long sender, string value)
        {
            if (ZNet.instance != null && ZNet.instance.IsServer()) _died.Add(value);
        }

        public static bool Died(string escrowId, string companionId) => _died.Contains(escrowId + "\n" + companionId);

        // ---- server: recording ------------------------------------------------

        public static void LoadForCurrentWorld()
        {
            var path = Path.Combine(LeaderboardStore.DataDir(), $"claims.{LeaderboardStore.WorldTag()}.json");
            _store = new ClaimStore(path, m => Plugin.Log.LogWarning($"[claim] {m}"));
            _store.Load();
            Plugin.Log.LogInfo($"[claim] {_store.All.Count} item(s) waiting to be claimed.");
        }

        public static string NewId() => Guid.NewGuid().ToString("N");

        private static void Add(string id, long ownerId, string ownerName, string kind, int amount,
            string payload, string reason)
        {
            if (ZNet.instance == null || !ZNet.instance.IsServer()) return;
            if (_store == null) LoadForCurrentWorld();
            var entry = new ClaimEntry
            {
                id = (string.IsNullOrEmpty(id) ? NewId() : id).Replace(';', '_'),
                ownerId = ownerId,
                ownerName = ownerName ?? string.Empty,
                kind = kind,
                amount = amount,
                payload = payload ?? string.Empty,
                reason = reason ?? string.Empty,
            };
            if (_store.Add(entry))
                Plugin.Log.LogInfo($"[claim] recorded {Describe(entry)} for '{entry.ownerName}' ({entry.reason}).");
        }

        public static void AddTotem(string id, long ownerId, string ownerName, string payload, string reason)
        {
            if (!string.IsNullOrEmpty(payload))
                Add(id, ownerId, ownerName, ClaimEntry.Totem, 1, payload, reason);
        }

        public static void AddCoins(string id, long ownerId, string ownerName, int amount, string reason)
        {
            if (amount > 0) Add(id, ownerId, ownerName, ClaimEntry.Coins, amount, string.Empty, reason);
        }

        public static void AddValcoin(string id, long ownerId, string ownerName, int amount, string sku, string reason)
        {
            if (amount > 0) Add(id, ownerId, ownerName, ClaimEntry.Valcoin, amount, sku, reason);
        }

        public static void AddPrize(string id, long ownerId, string ownerName, string currency, int amount, string reason)
            => Add(id, ownerId, ownerName, ClaimEntry.Prize, amount, currency, reason);

        private static string Describe(ClaimEntry c)
        {
            switch (c.kind)
            {
                case ClaimEntry.Totem: return "a companion totem";
                case ClaimEntry.Coins: return $"{c.amount} Coins";
                case ClaimEntry.Prize: return $"a tournament prize ({c.amount} {c.payload})";
                case ClaimEntry.Valcoin: return $"{c.amount} Valcoins";
                default: return c.kind;
            }
        }

        // For the admin command (already behind the admin check).
        public static string DescribePending()
        {
            if (_store == null) return "Claim box not loaded.";
            var all = _store.All;
            if (all.Count == 0) return "Claim box is empty.";
            var lines = new List<string> { $"Claim box: {all.Count} item(s) waiting" };
            foreach (var c in all.Take(40))
            {
                var flag = c.state == ClaimEntry.Unconfirmed ? " [UNCONFIRMED - check the ledger by hand]" : "";
                var age = (DateTime.UtcNow - new DateTime(c.createdTicks, DateTimeKind.Utc)).TotalHours;
                lines.Add($"  {c.ownerName}: {Describe(c)} - {c.reason} ({age:0}h){flag}");
            }
            if (all.Count > 40) lines.Add($"  ...and {all.Count - 40} more.");
            return string.Join("\n", lines);
        }

        // ---- client: asking ---------------------------------------------------

        public static void Request(bool manual)
        {
            if (ZRoutedRpc.instance == null || Player.m_localPlayer == null) return;
            var pkg = new ZPackage();
            pkg.Write(manual);
            ZRoutedRpc.instance.InvokeRoutedRPC(ZRoutedRpc.instance.GetServerPeerID(), RpcRequest, pkg);
        }

        // ---- server: answering ------------------------------------------------

        private static void OnRequest(long sender, ZPackage pkg)
        {
            if (ZNet.instance == null || !ZNet.instance.IsServer() || _store == null) return;
            bool manual = pkg.ReadBool();
            _capable.Add(sender);

            // Identity comes from the connection, never from the packet.
            long ownerId = RpcTrust.SenderPlayerId(sender);
            if (ownerId == 0L) return;

            var entries = _store.DeliverableFor(ownerId);
            // Never hand over a totem while its stand-in is still in the world.
            if (entries.Any(c => c.kind == ClaimEntry.Totem)) MatchEscrow.Sweep(_store);
            if (manual)
                foreach (var c in _store.All.Where(c => c.ownerId == ownerId && c.kind == ClaimEntry.Valcoin))
                    _nextCredit.Remove(c.id);
            if (entries.Count == 0 && !manual) return;

            var reply = new ZPackage();
            reply.Write(manual);
            reply.Write(_store.All.Count(c => c.ownerId == ownerId && c.kind == ClaimEntry.Valcoin));
            reply.Write(entries.Count);
            foreach (var c in entries)
            {
                reply.Write(c.id);
                reply.Write(c.kind);
                reply.Write(c.amount);
                reply.Write(c.payload ?? string.Empty);
                reply.Write(c.reason ?? string.Empty);
            }
            ZRoutedRpc.instance.InvokeRoutedRPC(sender, RpcGive, reply);
        }

        private static void OnAck(long sender, ZPackage pkg)
        {
            if (ZNet.instance == null || !ZNet.instance.IsServer() || _store == null) return;
            int n = pkg.ReadInt();
            var ids = new HashSet<string>();
            for (int i = 0; i < n && i < 1000; i++) ids.Add(pkg.ReadString());
            int settled = _store.Ack(RpcTrust.SenderPlayerId(sender), ids);
            if (settled > 0) Plugin.Log.LogInfo($"[claim] {settled} item(s) delivered and confirmed.");
        }

        // ---- server: upkeep ---------------------------------------------------

        public static void ServerTick()
        {
            if (_store == null || ZNet.instance == null || !ZNet.instance.IsServer()) return;
            _store.Flush();
            // Retry for stand-ins not removed when their totem was recorded (and
            // the first tick after a world load). Walks every ZDO, so not each tick.
            if (--_sweepIn <= 0) { _sweepIn = 6; MatchEscrow.Sweep(_store); }
            if (_store.All.Count == 0) return;
            SettleValcoins();
            WarnOldClients();
        }

        private static void SettleValcoins()
        {
            foreach (var c in _store.All.Where(c => c.kind == ClaimEntry.Valcoin && c.state == ClaimEntry.Waiting).ToList())
            {
                if (_nextCredit.TryGetValue(c.id, out var next) && Time.realtimeSinceStartup < next) continue;
                var name = OnlineName(c.ownerId);
                if (string.IsNullOrEmpty(name) || !ValcoinBridge.Available) continue;
                _nextCredit[c.id] = Time.realtimeSinceStartup + 60f;

                // On disk as "sending" before the request leaves.
                if (!_store.SetState(c.id, ClaimEntry.Sending)) continue;

                var store = _store;
                var id = c.id;
                var what = $"{c.amount} Valcoins to {name} ({c.reason})";
                bool inCall = true;
                ValcoinBridge.Credit(name, c.payload, c.amount, c.reason, (ok, msg) =>
                {
                    if (ok)
                    {
                        store.Complete(id);
                        Plugin.Log.LogInfo($"[claim] paid {what}.");
                    }
                    else if (inCall)
                    {
                        // Refused before anything was sent: safe to try again.
                        store.SetState(id, ClaimEntry.Waiting);
                        Plugin.Log.LogInfo($"[claim] not sent yet, will retry: {what}: {msg}");
                    }
                    else
                    {
                        store.SetState(id, ClaimEntry.Unconfirmed);
                        Plugin.Log.LogWarning($"[claim] UNCONFIRMED payment of {what}: {msg}. " +
                            "Check the ledger and settle by hand; it will not be resent.");
                    }
                });
                inCall = false;
            }
        }

        private static string OnlineName(long ownerId)
        {
            var local = Player.m_localPlayer;
            if (local != null && local.GetPlayerID() == ownerId) return local.GetPlayerName();
            foreach (var peer in ZNet.instance.GetPeers())
                if (peer != null && peer.IsReady() && RpcTrust.SenderPlayerId(peer.m_uid) == ownerId)
                    return peer.m_playerName;
            return null;
        }

        // A client that has been in the world a while and never asked is running an
        // older Lost Scrolls II (or none). Tell it once, with a vanilla message.
        private static void WarnOldClients()
        {
            foreach (var peer in ZNet.instance.GetPeers())
            {
                if (peer == null || !peer.IsReady() || peer.m_characterID.IsNone()) continue;
                long uid = peer.m_uid;
                if (_capable.Contains(uid) || _toldOld.Contains(uid)) continue;
                if (!_firstSeen.TryGetValue(uid, out var seen)) { _firstSeen[uid] = Time.realtimeSinceStartup; continue; }
                if (Time.realtimeSinceStartup - seen < 60f) continue;

                long ownerId = RpcTrust.SenderPlayerId(uid);
                if (!_store.All.Any(c => c.ownerId == ownerId && c.kind != ClaimEntry.Valcoin)) continue;
                _toldOld.Add(uid);
                ZRoutedRpc.instance.InvokeRoutedRPC(uid, "ShowMessage", (int)MessageHud.MessageType.Center,
                    "Lost Scrolls II: items are waiting for you. Update the mod to claim them.");
            }
        }

        // ---- client: applying -------------------------------------------------

        private static void OnGive(long sender, ZPackage pkg)
        {
            if (!RpcTrust.FromServer(sender)) return;
            var lp = Player.m_localPlayer;
            // Not while dead: the pack has just gone into the tombstone.
            if (lp == null || lp.IsDead() || Game.instance == null) return;

            bool manual = pkg.ReadBool();
            int valcoins = pkg.ReadInt();
            int n = pkg.ReadInt();
            if (manual && valcoins > 0) Msg($"{valcoins} Valcoin payment(s) are being handled by the server.");
            if (n == 0) { if (manual && valcoins == 0) Msg("Nothing is waiting for you."); return; }

            // Without a character save the record of what was applied would be lost.
            if (SaveSystem.HasSessionFlag(SaveSystemSessionFlags.DontSaveCharacter))
            {
                if (manual) Msg("Your character cannot be saved right now; claim later.");
                return;
            }

            var ack = new List<string>();
            int full = 0, newlyFull = 0;
            for (int i = 0; i < n; i++)
            {
                var c = new ClaimEntry
                {
                    id = pkg.ReadString(),
                    kind = pkg.ReadString(),
                    amount = pkg.ReadInt(),
                    payload = pkg.ReadString(),
                    reason = pkg.ReadString(),
                };
                lp.m_customData.TryGetValue(AppliedClaims.DataKey, out var applied);
                if (AppliedClaims.Parse(applied).Contains(c.id)) { ack.Add(c.id); continue; }

                var result = TryApply(lp, c);
                if (result == Applied.NoRoom)
                {
                    full++;
                    if (_told.Add(c.id)) newlyFull++;
                    continue;
                }
                if (result == Applied.Later)
                {
                    if (manual) Msg($"Cannot hand over {Describe(c)} yet.");
                    continue;
                }

                lp.m_customData[AppliedClaims.DataKey] = AppliedClaims.Append(applied, c.id);
                ack.Add(c.id);
                Msg($"Claimed {Describe(c)}" + (string.IsNullOrEmpty(c.reason) ? "." : $" - {c.reason}."));
            }

            if (full > 0 && (manual || newlyFull > 0))
                Msg($"Inventory full: {full} item(s) are being held for you. Make room, then they arrive (or /de_claim).");

            // Save first, confirm second. A crash before the save loses nothing
            // (the server still holds it); after the save the id is remembered.
            if (ack.Count == 0 || !SaveCharacter()) return;
            var reply = new ZPackage();
            reply.Write(ack.Count);
            foreach (var id in ack) reply.Write(id);
            ZRoutedRpc.instance.InvokeRoutedRPC(ZRoutedRpc.instance.GetServerPeerID(), RpcAck, reply);
        }

        private enum Applied { Yes, NoRoom, Later }

        private static Applied TryApply(Player lp, ClaimEntry c)
        {
            var inv = lp.GetInventory();
            if (inv == null) return Applied.Later;
            switch (c.kind)
            {
                case ClaimEntry.Totem:
                {
                    var item = TotemConversionService.BuildTotemFromPayload(c.payload);
                    if (item == null) return Applied.Later;
                    return inv.HaveEmptySlot() && inv.AddItem(item) ? Applied.Yes : Applied.NoRoom;
                }
                case ClaimEntry.Coins:
                {
                    var prefab = ObjectDB.instance != null ? ObjectDB.instance.GetItemPrefab(Wager.CoinPrefab) : null;
                    var drop = prefab != null ? prefab.GetComponent<ItemDrop>() : null;
                    if (drop == null) return Applied.Later;
                    var probe = drop.m_itemData.Clone();
                    probe.m_worldLevel = (byte)Game.m_worldLevel;
                    if (!inv.CanAddItem(probe, c.amount)) return Applied.NoRoom;
                    Wager.GiveCoins(lp, c.amount);
                    return Applied.Yes;
                }
                case ClaimEntry.Prize:
                    return ServerGuideBridge.RaiseTournamentPrize(c.payload, c.amount) ? Applied.Yes : Applied.Later;
                default:
                    return Applied.Later;
            }
        }

        private static bool SaveCharacter()
        {
            // SavePlayerProfile restarts the autosave countdown; put it back so
            // claims on a hosted world do not postpone the world save.
            var timer = Game.instance.m_saveTimer;
            try
            {
                Game.instance.SavePlayerProfile(false);
                return true;
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning($"[claim] character save failed, not confirming yet: {e.Message}");
                return false;
            }
            finally { Game.instance.m_saveTimer = timer; }
        }

        private static void Msg(string text)
        {
            if (MessageHud.instance != null)
                MessageHud.instance.ShowMessage(MessageHud.MessageType.TopLeft, text);
        }
    }

    // Lives on the plugin GameObject: clients poll, the server settles.
    public class ClaimRunner : MonoBehaviour
    {
        private Player _player;
        private float _poll;
        private float _server;

        private void Update()
        {
            _server += Time.deltaTime;
            if (_server >= 5f) { _server = 0f; ClaimSync.ServerTick(); }

            var lp = Player.m_localPlayer;
            if (lp == null) { _player = null; return; }
            if (lp != _player) { _player = lp; _poll = 5f; }   // first ask a few seconds after spawn
            _poll += Time.deltaTime;
            if (_poll < 10f) return;
            _poll = 0f;
            ClaimSync.Request(false);
        }
    }
}
