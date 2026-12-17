using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;

namespace GameLobby;

internal static class NetworkReport
{
    private static string Field(JsonElement row, string key) =>
        row.TryGetProperty(key, out var value) ? value.ToString() : "";

    internal sealed record Member(string Name, string Ip, string Cost)
    {
        public bool Local => Cost == "Local";
        public bool Shared => !Local && Name.StartsWith("PublicServer_", StringComparison.Ordinal);
        public string Route => Local ? "本机" : Cost switch
        {
            "p2p" => "直连", var value when value.StartsWith("relay") => "中转", _ => Cost
        };
        public string Address => Ip.Length > 0 ? Ip : Shared ? "—" : "等待虚拟 IP";
    }

    // One projection drives the roster, status and chat. Never attribute a message
    // to either of two members claiming the same address.
    internal sealed record PeerState
    {
        public Member[] Nodes { get; }
        public Member[] Players { get; }
        public IReadOnlyDictionary<IPAddress, string> ChatTargets { get; }
        public int WaitingCount { get; }
        private IPAddress? LocalIp { get; }
        private string RosterSummary { get; }
        public string Summary => AssignedAddress == null && LocalStatus.Length != 0 ? LocalStatus : RosterSummary;
        public IPAddress? AssignedAddress { get; private init; }
        public string LocalStatus { get; private init; } = "";
        public bool HasTeammates => AssignedAddress != null && ChatTargets.Count != 0;
        public bool HasAddressConflict { get; private init; }
        public string RoomLabel => HasAddressConflict ? "本机 IP 冲突" : AssignedAddress == null ? "正在组网"
            : HasTeammates ? $"已发现 {ChatTargets.Count} 位队友"
            : WaitingCount > 0 ? "好友正在加入" : "本机就绪，等待好友";

        public PeerState(Member[] nodes)
        {
            Nodes = nodes;
            Players = nodes.Where(n => !n.Shared).ToArray();
            var local = Players.FirstOrDefault(n => n.Local);
            LocalIp = ParseAddress(local?.Ip);
            var targets = new Dictionary<IPAddress, string>();
            int remoteCount = 0;
            var seen = new HashSet<IPAddress>();
            foreach (var member in Players)
            {
                if (member.Local) continue;
                remoteCount++;
                if (ParseAddress(member.Ip) is not { } ip || ip.Equals(LocalIp)) continue;
                if (!seen.Add(ip)) targets.Remove(ip);
                else targets.Add(ip, string.IsNullOrWhiteSpace(member.Name) ? ip.ToString() : member.Name);
            }
            ChatTargets = targets;
            WaitingCount = remoteCount - targets.Count;
            RosterSummary = local == null ? "内核尚未返回本机节点，正在等待组网。"
                : LocalIp == null ? "正在等待本机虚拟 IP。"
                : remoteCount == 0 ? "尚未发现队友。请确认好友已加入同一房间。"
                : $"已发现 {targets.Count} 位队友。" +
                  (WaitingCount == 0 ? "" : $"另有 {WaitingCount} 位成员的虚拟 IP 尚未确认。");
        }

        // The core may publish its IP before Windows finishes configuring the adapter.
        public PeerState CheckLocalAddress(IPAddress? expected, Func<IPAddress, HostNetwork.AddressState> check)
        {
            var address = LocalIp;
            PeerState Waiting(string reason, bool conflict = false) =>
                this with { AssignedAddress = null, LocalStatus = reason, HasAddressConflict = conflict };
            if (address is null || (expected is not null && !expected.Equals(address)))
                return Waiting(expected is null ? "正在等待本机虚拟 IP。" : $"正在配置本机虚拟网卡　{expected}");

            try
            {
                var state = check(address);
                if (state == HostNetwork.AddressState.Conflict)
                    return Waiting($"本机地址 {address} 已被占用，请检查其他 VPN 或虚拟网卡。", conflict: true);
                if (state != HostNetwork.AddressState.Ready) return Waiting($"正在配置本机虚拟网卡　{address}");
                return this with { AssignedAddress = address, LocalStatus = $"本机虚拟 IP　{address}（Windows 网卡已就绪）",
                    HasAddressConflict = false };
            }
            catch (NetworkInformationException error)
            {
                return Waiting($"正在核实本机网卡地址 {address}（{error.ErrorCode}）");
            }
        }

        public string Details => string.Join(Environment.NewLine, Nodes.Select(n =>
            $"{(n.Local ? "本机" : n.Shared ? "共享节点（引导）" : "远端节点")}   {n.Name}   {n.Address}   {n.Cost}").Prepend(Summary));
    }

    internal static IPAddress? ParseAddress(string? text) =>
        IPAddress.TryParse(text, out var address) && address.AddressFamily == AddressFamily.InterNetwork &&
        !address.Equals(IPAddress.Any) && !address.Equals(IPAddress.Broadcast) && !IPAddress.IsLoopback(address)
            ? address : null;

    public static PeerState ReadPeers(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var nodes = doc.RootElement.EnumerateArray().Select(r =>
            new Member(DisplayName(Field(r, "hostname")), Field(r, "ipv4"), Field(r, "cost"))).ToArray();
        return new PeerState(nodes);
    }

    // The host announces a display hint, never an identity or permission.
    internal const string HostPrefix = "GLHost-";
    private static string DisplayName(string host) => host.StartsWith(HostPrefix, StringComparison.Ordinal)
        ? "房主 · " + host[HostPrefix.Length..] : host;

    public static string Peers(string json) => ReadPeers(json).Details;

    public static string Connectors(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var rows = doc.RootElement.EnumerateArray().Select(row =>
        {
            var address = row.GetProperty("url").GetProperty("url").GetString();
            var state = Field(row, "status");
            return $"{address} {(state == "0" ? "已连接" : $"未就绪（{state}）")}";
        }).ToArray();
        return rows.Length == 0 ? "暂无引导连接" : string.Join("  ", rows);
    }

    internal sealed record BroadcastCounts(string Captured, string Forwarded, string Failed)
    {
        public override string ToString() => $"捕获 {Captured}，转发 {Forwarded}，转发失败 {Failed}（本机全部 UDP 广播）";
    }

    public static string Broadcast(string json) => ReadBroadcast(json)?.ToString() ?? "内核尚未报告广播计数。";

    public static BroadcastCounts? ReadBroadcast(string json)
    {
        using var doc = JsonDocument.Parse(json);
        const string prefix = "udp_broadcast_relay_packets_";
        string captured = "—", forwarded = "—", failed = "—";
        bool available = false;
        foreach (var row in doc.RootElement.EnumerateArray())
        {
            string name = Field(row, "name");
            if (!name.StartsWith(prefix, StringComparison.Ordinal)) continue;
            available = true;
            switch (name)
            {
                case prefix + "captured": captured = Field(row, "value"); break;
                case prefix + "forwarded": forwarded = Field(row, "value"); break;
                case prefix + "forward_failed": failed = Field(row, "value"); break;
            }
        }
        return available ? new BroadcastCounts(captured, forwarded, failed) : null;
    }
}
