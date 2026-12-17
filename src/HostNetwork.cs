using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace GameLobby;

internal static class HostNetwork
{
    internal enum AddressState { Pending, Ready, Conflict }
    internal readonly record struct Binding(string Interface, IPAddress Address, int Prefix, AddressState State);

    internal static Binding[] Capture() =>
        NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses
                .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork)
                .Select(a => new Binding(n.Id, a.Address, a.PrefixLength, OperatingSystem.IsWindows()
                    ? a.DuplicateAddressDetectionState switch
                    {
                        DuplicateAddressDetectionState.Preferred => AddressState.Ready,
                        DuplicateAddressDetectionState.Duplicate => AddressState.Conflict,
                        _ => AddressState.Pending
                    }
                    : AddressState.Ready)))
            .ToArray();

    // A pre-existing VPN binding, a duplicate or a tentative address cannot
    // establish that the adapter for this session is ready.
    internal static AddressState Check(IPAddress ip, Binding[] before, Binding[] now)
    {
        var matches = now.Where(b => b.Address.Equals(ip)).ToArray();
        if (matches.Length == 0) return AddressState.Pending;
        if (matches.Length > 1 || before.Any(b => b.Interface == matches[0].Interface && b.Address.Equals(ip)))
            return AddressState.Conflict;
        return matches[0].State;
    }

    internal static IPAddress Choose((IPAddress Address, int Prefix)[] existing)
    {
        // Work in /24 units. A broader link can rule out thousands of candidates at once.
        var occupied = new (uint First, uint Last)[existing.Length];
        for (int i = 0; i < existing.Length; i++)
        {
            var (address, prefix) = existing[i];
            uint subnet = BinaryPrimitives.ReadUInt32BigEndian(address.GetAddressBytes()) >> 8;
            uint wildcard = (1u << (24 - Math.Min(24, prefix))) - 1;
            occupied[i] = (subnet & ~wildcard, subnet | wildcard);
        }

        // Start at 10.126.126.0, wrap within 10/8, then try 172.16/12.
        ReadOnlySpan<(uint First, uint Last)> pools =
            [(0x0A7E7E, 0x0AFFFF), (0x0A0000, 0x0A7E7D), (0xAC1000, 0xAC1FFF)];
        foreach (var pool in pools)
        {
            uint candidate = pool.First;
            while (candidate <= pool.Last)
            {
                uint next = candidate;
                foreach (var link in occupied)
                    if (candidate >= link.First && candidate <= link.Last)
                        next = Math.Max(next, link.Last + 1);
                if (candidate == next)
                    return new IPAddress([(byte)(candidate >> 16), (byte)(candidate >> 8), (byte)candidate, 1]);
                candidate = next;
            }
        }
        throw new InvalidOperationException("本机已有网络覆盖了候选房间网段。请检查其他 VPN 或虚拟网卡。");
    }
}
