using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using LostScrollsII.Ranking;

namespace LostScrollsII.Claims
{
    // The claim box's data and file handling (docs/Claim-Box.md). Deliberately free
    // of Unity and game types so it can be exercised outside the game.

    public class ClaimEntry
    {
        public const string Totem = "totem";       // payload = sealed totem
        public const string Coins = "coins";       // amount = vanilla Coins
        public const string Prize = "prize";       // payload = currency; fires the ServerGuide prize trigger
        public const string Valcoin = "valcoin";   // payload = ledger sku; settled by the server

        public const string Waiting = "";
        public const string Sending = "sending";           // Valcoin request in flight
        public const string Unconfirmed = "unconfirmed";   // Valcoin outcome unknown: never resent

        public string id = "";
        public long ownerId;
        public string ownerName = "";
        public string kind = "";
        public int amount;
        public string payload = "";
        public string reason = "";
        public long createdTicks;
        public string state = Waiting;
    }

    public class ClaimData
    {
        public List<ClaimEntry> pending = new List<ClaimEntry>();
        public List<string> done = new List<string>();   // ids already settled
    }

    public class ClaimStore
    {
        // Settled ids are remembered so a source that records the same return twice
        // (a crash between the claim file and the event's own file) pays once.
        public const int MaxDone = 4000;

        private readonly string _path;
        private readonly Action<string> _log;
        private ClaimData _data = new ClaimData();
        private bool _dirty;      // memory is ahead of the file
        private bool _readOnly;   // file exists but could not be read: never overwrite it

        public ClaimStore(string path, Action<string> log)
        {
            _path = path;
            _log = log ?? (_ => { });
        }

        public IReadOnlyList<ClaimEntry> All => _data.pending;

        public void Load()
        {
            _data = new ClaimData();
            _dirty = false;
            _readOnly = false;
            if (!File.Exists(_path)) return;

            string text;
            try { text = File.ReadAllText(_path); }
            catch (Exception e)
            {
                _readOnly = true;
                _log($"could not read '{_path}' ({e.Message}). Nothing will be delivered or saved until it can be read.");
                return;
            }

            var data = CompetitiveJson.ReadClaims(text);
            if (data == null)
            {
                var aside = _path + ".corrupt-" + DateTime.UtcNow.Ticks;
                try { File.Move(_path, aside); _log($"claim file was damaged; kept as '{aside}'."); }
                catch (Exception e) { _readOnly = true; _log($"claim file is damaged and could not be set aside: {e.Message}"); }
                return;
            }
            _data = data;

            // A Valcoin request that was in flight when the server stopped may or may
            // not have been paid. Resending could pay twice, so it waits for an admin.
            foreach (var c in _data.pending)
                if (c.state == ClaimEntry.Sending) { c.state = ClaimEntry.Unconfirmed; _dirty = true; }
            Flush();
        }

        // Record something owed. False if this id is already pending or settled.
        public bool Add(ClaimEntry entry)
        {
            if (entry == null || string.IsNullOrEmpty(entry.id)) return false;
            if (_data.done.Contains(entry.id) || _data.pending.Any(c => c.id == entry.id)) return false;
            if (entry.createdTicks == 0) entry.createdTicks = DateTime.UtcNow.Ticks;
            _data.pending.Add(entry);
            _dirty = true;
            Flush();
            return true;
        }

        // Has the totem deposited under this escrow id gone back to its owner? Only
        // true once that is on disk: it is what licenses removing a companion.
        public bool Returned(string escrowId)
            => Flush() && (_data.done.Any(d => EscrowRules.IsReturnOf(d, escrowId))
                           || _data.pending.Any(c => EscrowRules.IsReturnOf(c.id, escrowId)));

        // What may be sent to this owner. Empty while the file is behind memory:
        // nothing leaves the server before it is on disk.
        public List<ClaimEntry> DeliverableFor(long ownerId)
        {
            var list = new List<ClaimEntry>();
            if (ownerId == 0L || !Flush()) return list;
            list.AddRange(_data.pending.Where(c => c.ownerId == ownerId && c.kind != ClaimEntry.Valcoin));
            return list;
        }

        // The owner confirms receipt. Only that owner's entries can be removed.
        public int Ack(long ownerId, ICollection<string> ids)
        {
            if (ownerId == 0L || ids == null) return 0;
            var settled = _data.pending.Where(c => c.ownerId == ownerId && ids.Contains(c.id)).ToList();
            foreach (var c in settled) Settle(c);
            if (settled.Count > 0) Flush();
            return settled.Count;
        }

        public void Complete(string id)
        {
            var c = _data.pending.FirstOrDefault(x => x.id == id);
            if (c == null) return;
            Settle(c);
            Flush();
        }

        // Returns true only once the new state is on disk.
        public bool SetState(string id, string state)
        {
            var c = _data.pending.FirstOrDefault(x => x.id == id);
            if (c == null) return false;
            c.state = state;
            _dirty = true;
            return Flush();
        }

        private void Settle(ClaimEntry c)
        {
            _data.pending.Remove(c);
            _data.done.Add(c.id);
            if (_data.done.Count > MaxDone) _data.done.RemoveRange(0, _data.done.Count - MaxDone);
            _dirty = true;
        }

        // Atomic save: write a temp file, then swap it in.
        public bool Flush()
        {
            if (_readOnly) return false;
            if (!_dirty) return true;
            try
            {
                var tmp = _path + ".tmp";
                var bytes = new UTF8Encoding(false).GetBytes(CompetitiveJson.Write(_data, true));
                using (var stream = new FileStream(tmp, FileMode.Create, FileAccess.Write))
                {
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush(true);
                }
                if (File.Exists(_path)) File.Replace(tmp, _path, null);
                else File.Move(tmp, _path);
                _dirty = false;
                return true;
            }
            catch (Exception e)
            {
                _log($"claim file save failed: {e.Message}");
                return false;
            }
        }
    }

    // The client's memory of what it has already applied, kept in the character's
    // custom data so it is saved together with the inventory.
    public static class AppliedClaims
    {
        public const string DataKey = "LSII_ClaimsApplied";
        public const int Max = 400;

        public static List<string> Parse(string s)
            => string.IsNullOrEmpty(s)
                ? new List<string>()
                : s.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries).ToList();

        public static string Append(string s, string id)
        {
            var list = Parse(s);
            list.Remove(id);
            list.Add(id);
            if (list.Count > Max) list.RemoveRange(0, list.Count - Max);
            return string.Join(";", list);
        }
    }
}
