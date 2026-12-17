using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;

namespace GameLobby;

public partial class PeerDetails : UserControl
{
    private NetworkReport.PeerState? snapshot;
    private NetworkReport.Member? selected;
    private PeerRow? row;

    public PeerDetails() => InitializeComponent();

    internal void ShowMember(NetworkReport.Member member)
    {
        selected = member;
        face.NameKey = member.Name;
        face.Visibility = member.Shared ? Visibility.Collapsed : Visibility.Visible;
        server.Visibility = member.Shared ? Visibility.Visible : Visibility.Collapsed;
        device.Text = string.IsNullOrWhiteSpace(member.Name) ? "未命名设备" : member.Name;
        device.ToolTip = device.Text;
        row = null;
        RefreshDetails(member);
    }

    internal void ShowPeers(NetworkReport.PeerState? state)
    {
        snapshot = state;
        if (selected != null) RefreshDetails(selected);
    }

    private void RefreshDetails(NetworkReport.Member target)
    {
        // A new device can acquire the old address while the sheet is open.
        // Never silently retarget the copy action to another device.
        var current = snapshot?.Nodes.FirstOrDefault(member => member.Name == target.Name &&
            member.Ip == target.Ip && member.Local == target.Local);
        var next = snapshot == null || current == null ? null : PeerRow.From(snapshot, current);
        if (next == row && next != null) return;
        row = next;
        address.Text = row?.Member.Address ?? "—";
        route.Text = row?.Route ?? "暂未查询到该节点";
        route.ToolTip = route.Text;
        copyIp.IsEnabled = row?.CopyAddress != null;
        copyIp.Content = copyIp.IsEnabled ? "复制虚拟 IP" : target.Shared ? "引导节点无需复制" : "地址尚未确认";
    }

    private void CopyIp(object sender, RoutedEventArgs e)
    {
        if (row?.CopyAddress is not { } ip) return;
        try
        {
            Clipboard.SetText(ip);
            copyIp.Content = "虚拟 IP 已复制";
        }
        catch (ExternalException) { copyIp.Content = "剪贴板正忙，请重试"; }
    }
}
