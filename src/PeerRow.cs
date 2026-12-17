namespace GameLobby;

// The roster, details and connection map must agree about which endpoints are usable.
internal sealed record PeerRow(NetworkReport.Member Member, string Route, string? CopyAddress)
{
    private const string HostHint = "房主 · ";
    public bool IsHost => Member.Name.StartsWith(HostHint, StringComparison.Ordinal);
    public string Name => IsHost ? Member.Name[HostHint.Length..] : Member.Name;
    public string DisplayName => (string.IsNullOrWhiteSpace(Name) ? "未命名设备" : Name) + (Member.Local ? "（我）" : "");
    public string Description => $"{Member.Name}，{Member.Address}，{Route}，查看详情";

    internal static PeerRow From(NetworkReport.PeerState state, NetworkReport.Member member)
    {
        if (member.Shared) return new(member, "共享引导节点", null);
        if (state.HasAddressConflict) return new(member, member.Local ? "IP 冲突" : "待确认", null);
        if (state.AssignedAddress == null || NetworkReport.ParseAddress(member.Ip) is not { } ip ||
            !(member.Local ? state.AssignedAddress.Equals(ip) : state.ChatTargets.ContainsKey(ip)))
            return new(member, member.Local ? "正在组网" : "待确认", null);
        return new(member, string.IsNullOrWhiteSpace(member.Route) ? "未知" : member.Route, ip.ToString());
    }
}
