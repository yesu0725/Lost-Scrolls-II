using System;
using System.Collections.Generic;
using System.Globalization;
using LostScrollsII.Companions;

namespace LostScrollsII.Claims
{
    // A companion summoned for a match is a stand-in for a totem the server holds.
    // The tag on its ZDO says so, and survives relogs and restarts, so there are
    // never both a returned totem and a companion in the world.
    public static class MatchEscrow
    {
        public const string KeyEscrow = "DE_Escrow";          // the deposit's escrow id
        public const string KeyEntrant = "DE_EscrowEntrant";
        public const string KeyContext = "DE_EscrowContext";
        public const string KeyRound = "DE_EscrowRound";
        public const string KeyParty = "DE_EscrowParty";

        public const string SwornMessage = "This companion is sworn to a match until it is settled.";

        private static readonly string[] Prefabs =
            { "Dverger", "DvergerMage", "DvergerMageFire", "DvergerMageIce", "DvergerMageSupport" };

        public static bool IsEscrowed(DvergrCompanion companion)
        {
            var znv = companion != null ? companion.GetComponent<ZNetView>() : null;
            return znv != null && znv.IsValid() && !string.IsNullOrEmpty(znv.GetZDO().GetString(KeyEscrow, ""));
        }

        public static void Tag(DvergrCompanion companion, string escrowId, string entrantId, string context,
            int round, bool party)
        {
            var znv = companion != null ? companion.GetComponent<ZNetView>() : null;
            if (znv == null || !znv.IsValid() || string.IsNullOrEmpty(escrowId)) return;
            var zdo = znv.GetZDO();
            zdo.Set(KeyEscrow, escrowId);
            zdo.Set(KeyEntrant, entrantId ?? string.Empty);
            zdo.Set(KeyContext, context ?? string.Empty);
            zdo.Set(KeyRound, round);
            zdo.Set(KeyParty, party);
        }

        // ---- server ------------------------------------------------------------

        private static List<ZDO> Tagged()
        {
            var found = new List<ZDO>();
            if (ZDOMan.instance == null) return found;
            var hashes = new HashSet<int>();
            foreach (var name in Prefabs) hashes.Add(name.GetStableHashCode());
            foreach (var zdo in ZDOMan.instance.m_objectsByID.Values)
                if (hashes.Contains(zdo.GetPrefab()) && !string.IsNullOrEmpty(zdo.GetString(KeyEscrow, "")))
                    found.Add(zdo);
            return found;
        }

        public static List<ZDO> Find(string escrowId)
        {
            var list = Tagged();
            list.RemoveAll(z => z.GetString(KeyEscrow, "") != escrowId);
            return list;
        }

        public static void Remove(List<ZDO> zdos)
        {
            foreach (var zdo in zdos)
            {
                // Only the owner may destroy, and the destroy is sent to every peer.
                zdo.SetOwner(ZDOMan.GetSessionID());
                ZDOMan.instance.DestroyZDO(zdo);
                Plugin.Log.LogInfo($"[claim] removed a match companion of '{zdo.GetString("DE_OwnerName", "?")}'.");
            }
        }

        // Any tagged companion whose totem has already gone back.
        public static void Sweep(ClaimStore store)
        {
            var stale = Tagged();
            stale.RemoveAll(z => !store.Returned(z.GetString(KeyEscrow, "")));
            if (stale.Count > 0) Remove(stale);
        }

        // Bring held totems up to date from the companions standing in the world, so
        // XP, level, name and pack survive even if the owner never reseals.
        public static List<string> Refresh(IList<string> payloads, List<ZDO> live)
        {
            var result = new List<string>(payloads);
            if (live.Count == 0) return result;
            for (int i = 0; i < result.Count; i++)
            {
                var id = CompanionIdOf(result[i]);
                var zdo = live.Find(z => z.GetString(DvergrCompanion.ZdoKeyCompanionId, "") == id);
                if (zdo == null) continue;
                result[i] = Patch(result[i],
                    zdo.GetInt(DvergrCompanion.ZdoKeyLevel, 0),
                    zdo.GetFloat(DvergrCompanion.ZdoKeyXp, -1f),
                    zdo.GetString(DvergrCompanion.ZdoKeyName, ""),
                    zdo.GetByteArray(ZDOVars.s_items));
            }
            return result;
        }

        // ---- payloads ----------------------------------------------------------
        // Same layout as TotemConversionService.SerializePayload.

        private static Dictionary<string, string> Read(string payload, out string crafter, out long crafterId)
        {
            var pkg = new ZPackage(payload);
            var data = new Dictionary<string, string>();
            int n = pkg.ReadInt();
            for (int i = 0; i < n; i++) { var k = pkg.ReadString(); data[k] = pkg.ReadString(); }
            crafter = pkg.ReadString();
            crafterId = pkg.ReadLong();
            return data;
        }

        public static string CompanionIdOf(string payload)
        {
            try { return Read(payload, out _, out _).TryGetValue("DE_TotemId", out var id) ? id : string.Empty; }
            catch { return string.Empty; }
        }

        public static string Patch(string payload, int level, float xp, string name, byte[] pack)
        {
            try
            {
                var data = Read(payload, out var crafter, out var crafterId);
                if (level > 0) data["DE_TotemLevel"] = level.ToString(CultureInfo.InvariantCulture);
                if (xp >= 0f) data["DE_TotemXp"] = xp.ToString("R", CultureInfo.InvariantCulture);
                if (!string.IsNullOrEmpty(name)) data["DE_TotemName"] = name;
                if (pack != null) data["DE_TotemInv"] = Convert.ToBase64String(pack);

                var pkg = new ZPackage();
                pkg.Write(data.Count);
                foreach (var kv in data) { pkg.Write(kv.Key); pkg.Write(kv.Value ?? string.Empty); }
                pkg.Write(crafter);
                pkg.Write(crafterId);
                return pkg.GetBase64();
            }
            catch (Exception) { return payload; }
        }
    }
}
