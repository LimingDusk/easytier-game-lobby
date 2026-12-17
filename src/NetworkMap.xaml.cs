using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Shapes;

namespace GameLobby;

public partial class NetworkMap : UserControl
{
    public NetworkMap() => InitializeComponent();

    internal void ShowPeers(NetworkReport.PeerState? snapshot)
    {
        var self = snapshot?.Players.FirstOrDefault(member => member.Local);
        var peers = snapshot == null || self == null ? [] : snapshot.Players.Where(member => !member.Local)
            .Select(member => PeerRow.From(snapshot, member)).ToArray();

        SetNode(local, null, snapshot == null || self == null ? null : PeerRow.From(snapshot, self));
        noPeers.Visibility = self == null ? Visibility.Visible : Visibility.Collapsed;
        // Use two representatives, preferring different routes when available.
        var first = peers.FirstOrDefault();
        var second = peers.FirstOrDefault(peer => peer.Route != first?.Route) ?? peers.ElementAtOrDefault(1);
        SetNode(left, leftLine, first);
        SetNode(right, rightLine, second);
        overflow.Text = peers.Length > 2 ? $"另有 {peers.Length - 2} 人" : "";
        AutomationProperties.SetName(this, snapshot?.Summary ?? "暂无网络状态");
    }

    private static void SetNode(ContentPresenter node, Line? line, PeerRow? peer)
    {
        if (Equals(node.Content, peer)) return;
        node.Content = peer;
        node.ToolTip = peer == null ? null : $"{peer.Member.Name} · {peer.Route}";
        node.Visibility = peer == null ? Visibility.Collapsed : Visibility.Visible;
        if (line == null) return;
        line.DataContext = peer;
        line.Visibility = node.Visibility;
    }
}
