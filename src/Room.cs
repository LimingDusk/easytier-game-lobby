using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using GameLobby.Games;

namespace GameLobby;

internal sealed record Room
{
    private const string LegacyBootstrap = "tcp://150.158.142.253:11010";
    internal static IReadOnlyList<string> SharedBootstraps { get; } = Array.AsReadOnly<string>(
        [LegacyBootstrap, "tcp://225284.xyz:11010"]);

    private Room(GameProfile game, string token, string bootstrap)
    {
        Game = game;
        Secret = token;
        Bootstrap = NormalizeBootstrap(bootstrap);
    }

    public GameProfile Game { get; }
    public string Secret { get; }
    public string Bootstrap { get; }
    public string Invite => $"GL2-{Game.Id}-{Secret}|{Bootstrap}";
    // Network identity stays compatible with GL1 and independent of the bootstrap address.
    public string Network => "gl-" + Convert.ToHexString(SHA256.HashData(
        Encoding.ASCII.GetBytes($"GL1-{Game.Id}-{Secret}")))[..24];

    public static Room Create(GameProfile game, string bootstrap = "")
    {
        if (string.IsNullOrWhiteSpace(bootstrap))
            bootstrap = SharedBootstraps[RandomNumberGenerator.GetInt32(SharedBootstraps.Count)];
        return new(game, Convert.ToHexString(RandomNumberGenerator.GetBytes(16)), bootstrap);
    }

    public static Room Parse(GameProfile game, string input, string legacyBootstrap = "")
    {
        var room = ParseInvite(input, legacyBootstrap);
        if (room.Game != game) throw new FormatException($"请切换到「{room.Game.Name}」再加入。");
        return room;
    }

    public static Room ParseInvite(string input, string legacyBootstrap = "")
    {
        var fields = input.Trim().Split('|', 2);
        var parts = fields[0].ToUpperInvariant().Split('-');
        if (parts.Length != 3 ||
            !Regex.IsMatch(parts[2], @"\A[0-9A-F]{32}\z"))
            throw new FormatException("邀请码无效，请复制完整邀请码。");
        var game = GameProfile.All.FirstOrDefault(candidate => candidate.Id == parts[1])
            ?? throw new FormatException("当前版本不支持此邀请码的游戏模块。");
        return (parts[0], fields.Length) switch
        {
            ("GL2", 2) when !string.IsNullOrWhiteSpace(fields[1]) => new(game, parts[2], fields[1]),
            ("GL1", 1) => new(game, parts[2],
                string.IsNullOrWhiteSpace(legacyBootstrap) ? LegacyBootstrap : legacyBootstrap),
            _ => throw new FormatException("邀请码格式不完整或版本不受支持，请重新复制。")
        };
    }

    internal static string? ShareAddress(System.Net.IPAddress address, string input)
    {
        if (string.IsNullOrWhiteSpace(input)) return address.ToString();
        return ushort.TryParse(input.Trim(), System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out var port) && port > 0
            ? $"{address}:{port}" : null;
    }

    private static string NormalizeBootstrap(string input)
    {
        string address = input.Trim();
        if (address.Length <= 320 && Regex.IsMatch(address, @"\A(?:tcp|udp)://(?:[a-z0-9.-]+|\[[0-9a-f:.]+\]):[0-9]{1,5}/?\z", RegexOptions.IgnoreCase) &&
            Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Port > 0)
            return uri.GetLeftPart(UriPartial.Authority);
        throw new FormatException("引导地址格式应为 tcp://主机:端口 或 udp://主机:端口。");
    }

    public override string ToString() => Network;
}
