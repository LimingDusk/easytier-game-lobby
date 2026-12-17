using System.Net;
using GameLobby;
using GameLobby.Games;

internal static class LobbyChecks
{
    internal static void Run()
    {
        static void Check(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
        }

        var civ = GameProfile.All.Single(p => p.Id == "CIV6");
        var custom = GameProfile.All.Single(p => p.Id == "CUSTOM");
        var java = GameProfile.All.Single(p => p.Id == "MCLAN");
        var ip = IPAddress.Parse("10.126.126.1");
        foreach (var game in GameProfile.All)
        {
            Check(game.ActionLabel(true) != game.ActionLabel(false), "Game actions distinguish hosts and guests");
            foreach (bool direct in new[] { false, true })
            {
                var steps = game.Steps(false, direct);
                Check(steps.Select(s => s.Number).SequenceEqual([1, 2, 3]), "Guests always have a complete guide");
                Check(game.Steps(true, direct).Length == (game.UsesAddress(direct) ? 0 : 3),
                    "Only address sharing replaces host instructions");
                Check(game.Endpoint(null, "25565") == null, "Unverified addresses are never offered");
            }
        }
        Check(!civ.UsesAddress(true) && civ.JoinMessage.Contains("本地网络"), "Civilization uses LAN discovery");
        Check(custom.CanSelectMethod && !custom.UsesAddress(false) && custom.UsesAddress(true) &&
              custom.Endpoint(ip, "") == ip.ToString() && custom.Endpoint(ip, "27015") == ip + ":27015",
              "Custom games support discovery and direct connections with an optional port");
        Check(!java.CanSelectMethod && java.UsesAddress(false) && java.Endpoint(ip, "25565") == ip + ":25565",
            "Minecraft uses the current LAN port");
        foreach (var invalid in new[] { "", " ", "0", "65536", "10.1.1.2", "-1", "abc" })
            Check(java.Endpoint(ip, invalid) == null, "Invalid Java port");
        Check(custom.Endpoint(ip, "65536") == null, "Custom port is optional but must be valid when specified");

        var host = new NetworkReport.Member("房主 · Ming", ip.ToString(), "Local");
        var directPeer = new NetworkReport.Member("小雨", "10.126.126.2", "p2p");
        var relay = new NetworkReport.Member("阿岚", "10.126.126.3", "relay(2)");
        var shared = new NetworkReport.Member("PublicServer_EasyTier", "10.126.126.4", "p2p");
        var waiting = new NetworkReport.Member("Nova", "", "p2p");
        var roster = new NetworkReport.PeerState([host, directPeer, relay, shared, waiting]);
        var ready = roster.CheckLocalAddress(null, _ => HostNetwork.AddressState.Ready);
        Check(PeerRow.From(ready, host) is { IsHost: true, Name: "Ming", CopyAddress: "10.126.126.1" }, "Host display");
        Check(PeerRow.From(ready, directPeer).Route == "直连" && PeerRow.From(ready, relay).Route == "中转", "Route labels");
        Check(PeerRow.From(ready, waiting).CopyAddress == null && PeerRow.From(ready, shared).CopyAddress == null, "Unavailable targets");
        var conflict = roster.CheckLocalAddress(null, _ => HostNetwork.AddressState.Conflict);
        Check(PeerRow.From(conflict, host).Route == "IP 冲突" &&
              conflict.Nodes.All(n => PeerRow.From(conflict, n).CopyAddress == null), "Address conflict");
        Check(roster.Nodes.All(n => PeerRow.From(roster, n).CopyAddress == null), "Pending adapter");
        var duplicate = new NetworkReport.PeerState([host, directPeer, relay with { Ip = directPeer.Ip }])
            .CheckLocalAddress(null, _ => HostNetwork.AddressState.Ready);
        Check(PeerRow.From(duplicate, directPeer).CopyAddress == null, "An address claimed twice cannot be shared");
        Console.WriteLine("Game guides, host/guest sharing, route labels and IP safety checks passed.");
    }
}
