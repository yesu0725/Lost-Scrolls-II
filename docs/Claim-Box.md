# Claim box (0.13.0)

What the server owes a player is written to disk before it is sent and removed only
when the player's client confirms it. Code: `src/Claims/`.

**Held:** returned companion totems, Coin refunds, purses and prizes, the Valcoin
tournament prize, and Valcoin credits.

**Player:** delivery is automatic a few seconds after spawning and re-checked every
10 s. `de_claim` (console) or `/de_claim` (chat) asks at once. A full inventory keeps
the item held; nothing is dropped on the ground.

**Admin:** `de_claim_list` (or `/de_claim_list`) lists what is waiting. The server
checks the admin list.

**File:** `LostScrollsII/claims.<world>.json` beside the ladder and tournament files.
Saved to a `.tmp` file, then swapped in with `File.Replace`. A damaged file is renamed
to `.corrupt-<ticks>` and kept.

## Loss and duplication

| Interruption | Result |
|---|---|
| Server stops after recording a claim, before saving the event | The event records it again under the same id; ignored |
| Claim file cannot be written | Nothing is sent until it can |
| Packet lost, owner offline, client crash before the character save | Still held; sent again |
| Client crash or lost packet after the character save | Sent again; the character remembers the id and only confirms |
| Server stops before saving the confirmation | Same as above |

The client applies, saves the character, then confirms. The applied ids are stored in
the character's custom data, so they are saved together with the inventory.

Ids already settled are remembered (last 4000).

**Valcoin** credits are made by the server through the donations plugin, whose grant
call has no idempotency key. The entry is marked `sending` on disk first. If the answer
is a failure from the network, or the server stops while waiting, the entry becomes
`unconfirmed`: it is never resent, stays in `de_claim_list`, and must be settled by
hand. Removing it means editing the claim file with the server stopped.

**Identity:** the owner is the player id on the character ZDO of the connection that
asks, never an id carried in the packet.

## Mixed versions

- **Old client, new server:** it never asks, so nothing is sent and nothing is lost.
  It gets one on-screen notice per session to update.
- **New client, old server:** the old return and payout messages still work.
- Removing 0.13.0 from a server leaves held items in the claim file until it returns.

## Match companions

A companion summoned from escrow is a stand-in for a totem the server holds. Its ZDO
carries the tag (`DE_Escrow*`), so it survives relogs and restarts.

- Only the owner's client reseals and despawns it, and "the event is gone" counts only
  once this session's tournament/invite snapshot has arrived.
- When the server records the totem for return, it first copies the companion's level,
  XP, name and pack onto it, then removes the companion, near or far, owner online or
  not. A sweep (first server tick, then every 30 s, and before any totem is handed out)
  removes any tagged companion whose totem has already gone back.
- A tagged companion cannot be sealed, sacrificed, entered elsewhere or taken through
  a portal or to another server.
- A companion that dies is not resealed, as before.
- **Older clients (before 0.13.0)** would not write the tag, so nothing is summoned for
  an owner whose client has not sent a claim request this session: the match is not
  started and the player is told to press Ready again. A no-show timeout, if set, can
  then forfeit them. Right after joining, wait a few seconds before pressing Ready.

## Not covered

- A stake or totem is removed by the client before the server receives the join. A
  disconnect in that moment, or a server crash while a Valcoin entry charge is in
  flight, can still lose it.
- Companions summoned by 0.12.x carry no match tag. Nothing is done about them: one
  left out across the update is not removed.
- A summoned companion standing in the world when its totem is returned is removed with
  anything it gathered after the server last saw it.
