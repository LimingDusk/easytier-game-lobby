using System.Windows;
using System.Windows.Controls;

namespace GameLobby;

public partial class PeerTable : UserControl
{
    private PeerRow[] previous = [];

    public PeerTable() => InitializeComponent();
    public bool Diagnostic { get; set; }
    internal event Action<NetworkReport.Member>? MemberRequested;

    internal void ShowPeers(NetworkReport.PeerState? snapshot)
    {
        PeerRow[] rows = snapshot == null ? [] : (Diagnostic ? snapshot.Nodes : snapshot.Players)
            .Select(member => PeerRow.From(snapshot, member)).ToArray();
        if (previous.SequenceEqual(rows)) return;
        previous = rows;
        table.ItemsSource = rows;
    }

    private void OpenDetails(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: PeerRow row }) MemberRequested?.Invoke(row.Member);
    }
}
