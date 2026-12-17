using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace GameLobby;

internal static class HostNetwork
{
    private static IEnumerable<UnicastIPAddressInformation> ActiveAddresses() =>
        NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork);

    public static IPAddress Choose() =>
        Choose(ActiveAddresses().Select(a => (a.Address, a.PrefixLength)).ToArray());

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

    public static bool IsAssigned(IPAddress address) => ActiveAddresses().Any(a => a.Address.Equals(address));
}
