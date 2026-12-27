using System;
using HarmonyLib;
using UnityEngine;

namespace LostScrollsII.Integration
{
    // Who a routed RPC really came from (docs/Changelog.md, 0.12.2).
    //
    // The `sender` every routed handler receives is a number the sending machine
    // writes into the packet itself. RoutedSenderGuardPatch makes the server check
    // it against the connection the packet arrived on; only with that in place do
    // the two helpers below mean anything.
    internal static class RpcTrust
    {
        // For handlers that only the server may call. On a listen server the
        // host's own broadcasts carry the server id too, so they still pass.
        public static bool FromServer(long sender)
            => ZRoutedRpc.instance != null && sender == ZRoutedRpc.instance.GetServerPeerID();

        // Server side: the player name behind a sender. 0 is the host calling a
        // handler directly; empty means nobody we can identify.
        public static string SenderName(long sender)
        {
            if (sender == 0L || sender == ZNet.GetUID())
                return Player.m_localPlayer != null ? Player.m_localPlayer.GetPlayerName() : string.Empty;
            var peer = ZNet.instance != null ? ZNet.instance.GetPeer(sender) : null;
            return peer?.m_playerName ?? string.Empty;
        }

        // Server side: the character's player id behind a sender, read from the
        // connection's own character. 0 means not known (not spawned yet).
        public static long SenderPlayerId(long sender)
        {
            if (sender == 0L || sender == ZNet.GetUID())
                return Player.m_localPlayer != null ? Player.m_localPlayer.GetPlayerID() : 0L;
            var peer = ZNet.instance != null ? ZNet.instance.GetPeer(sender) : null;
            if (peer == null || peer.m_characterID.IsNone() || ZDOMan.instance == null) return 0L;
            var zdo = ZDOMan.instance.GetZDO(peer.m_characterID);
            return zdo != null ? zdo.GetLong(ZDOVars.s_playerID, 0L) : 0L;
        }
    }

    // Server only: drop a routed packet whose claimed sender is not the peer that
    // owns the connection it arrived on. Vanilla clients always write their own id.
    // Fails open, so a surprise here can never cut off the game's own traffic.
    [HarmonyPatch(typeof(ZRoutedRpc), "RPC_RoutedRPC", new[] { typeof(ZRpc), typeof(ZPackage) })]
    internal static class RoutedSenderGuardPatch
    {
        private const float WarnInterval = 30f;
        private static float _nextWarn;
        private static int _dropped;

        [HarmonyPriority(Priority.First)]
        private static bool Prefix(ZRoutedRpc __instance, ZRpc rpc, ZPackage pkg)
        {
            try
            {
                if (!__instance.m_server || ZNet.instance == null) return true;

                long sender;
                int pos = pkg.GetPos();
                try
                {
                    pkg.ReadLong();          // message id
                    sender = pkg.ReadLong(); // claimed sender
                }
                finally { pkg.SetPos(pos); }

                var peer = ZNet.instance.GetPeer(rpc);
                if (peer == null || peer.m_uid == 0L || peer.m_uid == sender) return true;

                _dropped++;
                if (Time.realtimeSinceStartup >= _nextWarn)
                {
                    _nextWarn = Time.realtimeSinceStartup + WarnInterval;
                    Plugin.Log.LogWarning($"[rpc] dropped {_dropped} packet(s) with a wrong sender id " +
                        $"(latest from peer {peer.m_uid}, '{peer.m_playerName}').");
                    _dropped = 0;
                }
                return false;
            }
            catch (Exception e)
            {
                Plugin.Log.LogDebug($"[rpc] sender check skipped: {e.Message}");
                return true;
            }
        }
    }
}
