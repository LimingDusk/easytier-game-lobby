using GameLobby;
using GameLobby.Games;

if (args is ["--network-name" or "-p", ..])
{
    await TunnelChecks.RunToolAsync(args);
    return;
}

var game = GameProfile.All.Single(g => g.Id == "CIV6");
var host = Room.Create(game);
var guest = Room.Parse(game, "  " + host.Invite.ToLowerInvariant() + " ");
if (guest.Network != host.Network || guest.Secret != host.Secret || !game.RelayBroadcast)
    throw new Exception("Invite round trip or discovery profile failed.");
if (Room.Create(game).Network == host.Network || host.Network.Contains(host.Secret))
    throw new Exception("Room isolation failed.");
foreach (string bad in new[] { "", host.Invite + "|extra", host.Invite.Replace("CIV6", "OTHER") })
{
    try { Room.Parse(game, bad); }
    catch (FormatException) { continue; }
    throw new Exception("Accepted an invalid invitation.");
}
foreach (string id in new[] { "MCLAN", "CUSTOM" })
{
    var profile = GameProfile.All.Single(g => g.Id == id);
    var moduleRoom = Room.Create(profile);
    if (Room.ParseInvite(moduleRoom.Invite.ToLowerInvariant()).Game != profile ||
        Room.ParseInvite($"GL1-{id}-{moduleRoom.Secret}").Game != profile)
        throw new Exception("Invitation module detection failed.");
    if (Room.Parse(profile, moduleRoom.Invite).Network != moduleRoom.Network)
        throw new Exception($"Invite round trip failed for {id}.");
    foreach (var other in GameProfile.All.Where(g => g != profile))
    {
        try { Room.Parse(other, moduleRoom.Invite); }
        catch (FormatException) { continue; }
        throw new Exception($"{other.Id} accepted an invitation for {id}.");
    }
}
Console.WriteLine("Room checks passed.");
LobbyChecks.Run();

const string archiveDigest = "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad";
using (var payload = new MemoryStream("abc"u8.ToArray()))
{
    EngineBundle.VerifyArchive(payload, archiveDigest);
    if (payload.Position != 0) throw new Exception("Verified archive was not rewound for extraction.");
}
using (var payload = new MemoryStream("abd"u8.ToArray()))
{
    bool rejected = false;
    try { EngineBundle.VerifyArchive(payload, archiveDigest); }
    catch (InvalidDataException) { rejected = true; }
    if (!rejected) throw new Exception("Unexpected archive was accepted.");
}
Console.WriteLine("Engine archive integrity checks passed.");
EngineChecks.Run();

var localOnly = """[{"hostname":"self","cost":"Local","ipv4":"10.0.0.1"},{"hostname":"PublicServer_test","cost":"p2p","ipv4":""}]""";
if (!NetworkReport.Peers(localOnly).Contains("尚未发现队友") ||
    !NetworkReport.Peers("[]").Contains("尚未返回本机")) throw new Exception("Waiting state missing");
var pair = """[{"hostname":"self","cost":"Local","ipv4":"10.0.0.1"},{"hostname":"other","cost":"p2p","ipv4":"10.0.0.2"}]""";
if (!NetworkReport.Peers(pair).Contains("已发现 1") || !NetworkReport.Peers(pair).Contains("10.0.0.2"))
    throw new Exception("Remote peer missing");
var joined = NetworkReport.ReadPeers(pair);
var localIp = System.Net.IPAddress.Parse("10.0.0.1");
HostNetwork.Binding vpn = new("old", localIp, 24, HostNetwork.AddressState.Ready);
var adapter = vpn with { Interface = "new" };
if (HostNetwork.Check(localIp, [vpn], [vpn]) != HostNetwork.AddressState.Conflict ||
    HostNetwork.Check(localIp, [], [vpn, adapter]) != HostNetwork.AddressState.Conflict ||
    HostNetwork.Check(localIp, [vpn], []) != HostNetwork.AddressState.Pending ||
    HostNetwork.Check(localIp, [vpn], [adapter with { State = HostNetwork.AddressState.Pending }]) != HostNetwork.AddressState.Pending ||
    HostNetwork.Check(localIp, [], [adapter with { State = HostNetwork.AddressState.Conflict }]) != HostNetwork.AddressState.Conflict ||
    HostNetwork.Check(localIp, [vpn], [adapter]) != HostNetwork.AddressState.Ready ||
    joined.CheckLocalAddress(null, _ => HostNetwork.AddressState.Conflict) is not { HasAddressConflict: true, AssignedAddress: null })
    throw new Exception("Existing, tentative and overlapping network adapters must not enable chat");
int checks = 0;
var confirmed = joined.CheckLocalAddress(null, address => { checks++; return address.Equals(localIp) ? HostNetwork.AddressState.Ready : HostNetwork.AddressState.Pending; });
var solo = NetworkReport.ReadPeers(localOnly).CheckLocalAddress(null, _ => HostNetwork.AddressState.Ready);
var pendingFriend = NetworkReport.ReadPeers(pair.Replace("10.0.0.2", "")).CheckLocalAddress(null, _ => HostNetwork.AddressState.Ready);
var ambiguous = NetworkReport.ReadPeers("""
    [{"hostname":"self","cost":"Local","ipv4":"10.0.0.1"},
     {"hostname":"duplicate-a","cost":"p2p","ipv4":"10.0.0.2"},
     {"hostname":"duplicate-b","cost":"p2p","ipv4":"10.0.0.2"},
     {"hostname":"same-as-self","cost":"p2p","ipv4":"10.0.0.1"},
     {"hostname":"GLHost-PC","cost":"relay(2)","ipv4":"10.0.0.3"}]
    """).CheckLocalAddress(null, _ => HostNetwork.AddressState.Ready);
if (solo.Players.Length != 1 || solo.WaitingCount != 0 || solo.ChatTargets.Count != 0 ||
    !solo.RoomLabel.Contains("等待好友") || solo.HasTeammates ||
    pendingFriend.Players.Length != 2 || pendingFriend.WaitingCount != 1 ||
    pendingFriend.ChatTargets.Count != 0 || !pendingFriend.RoomLabel.Contains("正在加入") ||
    ambiguous.ChatTargets.Count != 1 || ambiguous.WaitingCount != 3 ||
    ambiguous.ChatTargets.Values.Single() != "房主 · PC" || !ambiguous.HasTeammates ||
    !confirmed.HasTeammates || !confirmed.RoomLabel.Contains("已发现 1"))
    throw new Exception("Roster, room indicator and chat destinations disagree");
if (Room.ShareAddress(localIp, "") != "10.0.0.1" || Room.ShareAddress(localIp, " 25565 ") != "10.0.0.1:25565" ||
    new[] { "00000", "65536", "100000", "-2", "1:2" }.Any(text => Room.ShareAddress(localIp, text) != null))
    throw new Exception("Game address sharing accepted an invalid port");
if (checks != 1 || !localIp.Equals(confirmed.AssignedAddress) || !confirmed.Summary.Contains("已发现 1") ||
    !confirmed.LocalStatus.Contains("已就绪"))
    throw new Exception("A guest's local adapter should be checked once for both lobby and chat");
foreach (var pending in new[] {
    joined.CheckLocalAddress(localIp, _ => HostNetwork.AddressState.Pending),
    joined.CheckLocalAddress(System.Net.IPAddress.Parse("10.1.0.1"), _ => HostNetwork.AddressState.Ready),
    joined.CheckLocalAddress(null, _ => throw new System.Net.NetworkInformation.NetworkInformationException()),
    NetworkReport.ReadPeers(pair.Replace("10.0.0.1", "0.0.0.0")).CheckLocalAddress(null, _ => HostNetwork.AddressState.Ready) })
    if (pending.AssignedAddress != null || pending.Summary.Contains("可进入游戏") || pending.LocalStatus.Length == 0)
        throw new Exception("A missing, mismatched or unverified local address must keep the room pending");
if (!NetworkReport.Broadcast("""[{"name":"udp_broadcast_relay_packets_forwarded","value":3}]""").Contains("转发 3"))
    throw new Exception("Missing broadcast metric");
var partialStats = """[{"name":"unrelated","value":42},{"name":"udp_broadcast_relay_packets_forwarded","value":0},{"name":"udp_broadcast_relay_packets_forwarded","value":7}]""";
if (NetworkReport.ReadBroadcast(partialStats) != new NetworkReport.BroadcastCounts("—", "7", "—") ||
    NetworkReport.ReadBroadcast("""[{"name":"unrelated","value":42}]""") != null)
    throw new Exception("Partial or absent broadcast counters are reported incorrectly.");
if (args.Length == 3) // Accept captured v2.6.4 results during integration checks.
{
    Console.WriteLine(NetworkReport.Peers(File.ReadAllText(args[0])));
    Console.WriteLine(NetworkReport.Connectors(File.ReadAllText(args[1])));
    Console.WriteLine(NetworkReport.Broadcast(File.ReadAllText(args[2])));
}
var folder = Directory.CreateTempSubdirectory();
try
{
    var log = new SessionLog(folder.FullName);
    Parallel.For(0, 8, i => log.Write($"检查 {i} {host.Invite} {host.Secret.ToLowerInvariant()}"));
    log.Write($"network secret mismatch: value={host.Secret.ToLowerInvariant()}suffix");
    var snapshot = log.Snapshot();
    var saved = File.ReadAllText(folder.GetFiles().Single().FullName);
    if (log.DiskError != null || !snapshot.Contains("[已隐藏]") || !saved.Contains("检查 7") ||
        !saved.Contains("network secret mismatch: value=[已隐藏]suffix") ||
        saved.Contains(host.Secret, StringComparison.OrdinalIgnoreCase) ||
        snapshot.Contains(host.Secret, StringComparison.OrdinalIgnoreCase))
        throw new Exception("Session log persistence or secret redaction failed");
}
finally { folder.Delete(true); }
Console.WriteLine("Diagnostics checks passed.");

if (HostNetwork.Choose([]).ToString() != "10.126.126.1" ||
    HostNetwork.Choose([(System.Net.IPAddress.Parse("10.126.126.200"), 25)]).ToString() == "10.126.126.1" ||
    HostNetwork.Choose([(System.Net.IPAddress.Parse("10.99.0.1"), 8)]).ToString() != "172.16.0.1" ||
    HostNetwork.Choose([(System.Net.IPAddress.Parse("10.126.126.1"), 16)]).ToString() != "10.127.0.1" ||
    HostNetwork.Choose([(System.Net.IPAddress.Parse("10.128.0.1"), 9),
        (System.Net.IPAddress.Parse("10.97.0.1"), 10)]).ToString() != "10.0.0.1")
    throw new Exception("Host subnet conflict detection failed");
try
{
    HostNetwork.Choose([(System.Net.IPAddress.Any, 0)]);
    throw new Exception("A default network should cover all candidate subnets");
}
catch (InvalidOperationException) { }
if (NetworkReport.Peers(localOnly).Contains("等待虚拟 IP"))
    throw new Exception("Bootstrap is incorrectly waiting for a player IP");

if (Room.SharedBootstraps.Distinct().Count() < 2 ||
    !Room.SharedBootstraps.Contains(host.Bootstrap) || guest.Bootstrap != host.Bootstrap)
    throw new Exception("Selected shared node was not carried in the invitation");
var custom = Room.Create(game, "udp://[::1]:12345");
var customGuest = Room.Parse(game, custom.Invite, "tcp://other.example:1122");
if (custom.Bootstrap != "udp://[::1]:12345" ||
    customGuest.Bootstrap != custom.Bootstrap || customGuest.Network != custom.Network)
    throw new Exception("Host bootstrap should win over guest settings");
var legacy = $"GL1-{game.Id}-{host.Secret}";
var oldRoom = Room.Parse(game, legacy, "tcp://legacy.example:11010");
var legacyNetwork = "gl-" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
    System.Text.Encoding.ASCII.GetBytes(legacy)))[..24];
if (oldRoom.Bootstrap != "tcp://legacy.example:11010" || oldRoom.Network != legacyNetwork ||
    Room.Parse(game, legacy).Bootstrap != "tcp://150.158.142.253:11010" ||
    Room.Parse(game, oldRoom.Invite).Network != legacyNetwork)
    throw new Exception("Legacy join or reshare failed");
foreach (var invalid in new[] { "", "http://example.org:80", "tcp://example.org:0",
    "tcp://example.org:12345/path", "tcp://u:p@example.org:12", "tcp://example.org:99999" })
{
    try { Room.Parse(game, $"GL2-{game.Id}-{host.Secret}|{invalid}"); }
    catch (FormatException) { continue; }
    throw new Exception("Malformed invite endpoint accepted");
}
Console.WriteLine("Default, custom, legacy and invalid bootstrap invitation checks passed.");

var waitingRoster = NetworkReport.ReadPeers(localOnly);
if (waitingRoster.Nodes.Count(n => !n.Shared) != 1 ||
    waitingRoster.Nodes.Single(n => n.Local).Route != "本机" ||
    NetworkReport.ReadPeers(pair).Nodes.Single(n => !n.Local).Route != "直连" ||
    NetworkReport.ReadPeers(pair.Replace("p2p", "relay(2)")).Nodes.Last().Route != "中转")
    throw new Exception("Roster presentation lost player identity or connection type");
Console.WriteLine("Room members and connection labels passed.");

await ChatChecks.RunAsync(host.Secret, Room.Create(game).Secret);
await TunnelChecks.RunAsync(host);
