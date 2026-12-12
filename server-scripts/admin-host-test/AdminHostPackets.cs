// AdminHostPackets -- TEST SERVERS ONLY. Adds packet.send to AdminHost.
//
// Design: docs/design/admin-host-packets.md. packet.send sends a server packet with any opcode and body
// to an online player, which can crash or disconnect their client. Never install this file on a server
// that real players use. Packet capture, which packet.send can mark, is part of AdminHost.cs.
//
// Install: copy this file next to AdminHost.cs in the server's scripts/ folder and restart. It is a
// part of AdminHost's partial class and doesn't work without AdminHost.cs.
//
// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.Globalization;
using DOL.GS;
using DOL.GS.PacketHandler;

namespace OpenDaocTools.Scripts
{
    public static partial class AdminHost
    {
        static partial void AddOps(Dictionary<string, OpSpec> ops)
        {
            ops["packet.send"] = new OpSpec { Run = PacketSend };
        }

        // ---- ops ---------------------------------------------------------------------------------

        private const int MaxSendBody = 4096;

        // One server packet with the given opcode and body, framed and encrypted by Core as any other.
        private static object PacketSend(Request req)
        {
            GamePlayer p = OnlinePlayer(req);
            GameClient client = p.Client ?? throw new OpError("failed", p.Name + " has no client");
            byte code = OpcodeArg(req) ?? throw new OpError("bad_request", "args.opcode (hex) is required");
            byte[] body = HexArg(req, "body");
            bool udp = BoolArg(req, "udp", false);

            // Optional: mark the send in a running capture of this player's account, just before the packet.
            Capture mark = null;
            string markId = OptStringArg(req, "capture");
            if (markId != null)
            {
                mark = CaptureById(req, "capture");
                if (!mark.Running || !string.Equals(mark.Account, client.Account?.Name, StringComparison.OrdinalIgnoreCase))
                    throw new OpError("invalid", "capture " + markId + " isn't running on " + p.Name + "'s account");
            }

            var result = new Dictionary<string, object>
            {
                ["name"] = p.Name,
                ["account"] = client.Account?.Name,
                ["opcode"] = code.ToString("X2", CultureInfo.InvariantCulture),
                ["opcodeName"] = OpcodeName("S>C", code.ToString("X2", CultureInfo.InvariantCulture)),
                ["length"] = body.Length,
                ["transport"] = udp ? "UDP" : "TCP",
            };

            if (mark != null)
                lock (_capLock)
                {
                    result["captureLine"] = mark.Lines.Count;
                    mark.Lines.Add(new[]
                    {
                        DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture),
                        "-", mark.Account, "EVT", "-", "-", "0",
                        "packet.send by " + (req.Actor ?? "unknown") + ": " + result["opcode"] + ", " + body.Length + " bytes",
                    });
                }

            if (udp)
            {
                GSUDPPacketOut pak = GameLoop.GetObjectForTick<GSUDPPacketOut>().Init(code);
                pak.Write(body, 0, body.Length);
                client.Out.SendUDP(pak); // as Core sends its own UDP packets: over TCP when UDP is not available
            }
            else
            {
                GSTCPPacketOut pak = GameLoop.GetObjectForTick<GSTCPPacketOut>().Init(code);
                pak.Write(body, 0, body.Length);
                client.Out.SendTCP(pak);
            }

            Audit(req, null, null, result);
            return result;
        }

        // Hex digits, spaces allowed, optional 0x; missing or empty is an empty body. A number is refused: its
        // leading zeros are gone (adminctl.py sends digits-only values as numbers; body=0x0012 stays text).
        private static byte[] HexArg(Request req, string key)
        {
            string text = Get(req.Args, key) switch
            {
                null => "",
                string s => s,
                double => throw new OpError("invalid", "args." + key + " must be a string of hex digits; " +
                    "a number loses its leading zeros (with adminctl.py, start it with 0x)"),
                _ => throw new OpError("invalid", "args." + key + " must be hex digits"),
            };
            text = text.Replace(" ", "");
            if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) text = text.Substring(2);
            if (text.Length % 2 != 0)
                throw new OpError("invalid", "args." + key + " must have an even number of hex digits");
            if (text.Length / 2 > MaxSendBody)
                throw new OpError("invalid", "args." + key + " is longer than " + MaxSendBody + " bytes");
            try { return Convert.FromHexString(text); }
            catch (FormatException) { throw new OpError("invalid", "args." + key + " must be hex digits"); }
        }

    }
}
