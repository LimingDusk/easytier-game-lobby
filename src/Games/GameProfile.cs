using System.Net;

namespace GameLobby.Games;

internal sealed record GuideStep(int Number, string Title, string Detail);

internal sealed record GameProfile(string Id, string Name, bool RelayBroadcast, string Cover, string Subtitle)
{
    public override string ToString() => Name;
    public static readonly GameProfile[] All =
    [
        new("CIV6", "文明 VI", true, "Civ", "多人游戏 → 本地网络"),
        new("MCLAN", "我的世界 Java 版", false, "Minecraft", "对局域网开放 · 直接连接"),
        new("CUSTOM", "自定义联机", true, "Custom", "局域网搜房 · IP 直连")
    ];

    public bool CanSelectMethod => Id == "CUSTOM";
    public bool RequiresPort => Id == "MCLAN";
    public bool UsesAddress(bool direct) => RequiresPort || CanSelectMethod && direct;
    public string ActionLabel(bool hosting) => (Id, hosting) switch
    {
        ("CIV6", true) => "建局指南",
        ("CIV6", false) => "加入指南",
        (_, true) => "分享地址",
        _ => "连接指南"
    };

    // Never mistake an empty Java LAN port for a usable game endpoint.
    public string? Endpoint(IPAddress? address, string port) =>
        address == null || RequiresPort && string.IsNullOrWhiteSpace(port) ? null : Room.ShareAddress(address, port);

    public string JoinMessage => Id == "CIV6"
        ? "打开《文明 VI》→ 多人游戏 → 本地网络，在列表中选择我的对局。"
        : "在游戏中打开局域网列表，刷新后选择我的房间。";

    public GuideStep[] Steps(bool hosting, bool direct)
    {
        if (UsesAddress(direct))
        {
            if (hosting) return [];
            return [
                new(1, "找到房主的消息", "在房间聊天中找到房主分享的游戏地址。"),
                new(2, RequiresPort ? "多人游戏 → 直接连接" : "在游戏中选择直接连接",
                    RequiresPort ? "粘贴完整地址，格式为房主虚拟 IP:端口。" : "填入房主虚拟 IP。如果游戏要求端口，请向房主确认。"),
                new(3, RequiresPort ? "核对本次开放的端口" : "检查游戏版本",
                    RequiresPort ? "每次重新开放世界后，端口都可能改变。请使用兼容的 Java 版和模组。" : "请确认双方版本和模组兼容。")
            ];
        }
        var first = new GuideStep(1, "确认已在同一房间", hosting ? "邀请好友加入，在成员列表中找到对方。" : "在房间成员中找到房主。");
        if (Id == "CIV6")
            return [
                first, new(2, "多人游戏 → 本地网络", "从《文明 VI》主菜单进入，确认版本和模组兼容。"),
                hosting ? new(3, "创建游戏", "选好地图和规则，保持大厅开启，等待队友加入。")
                        : new(3, "选择房主创建的对局", "刷新本地网络列表，找到房主的游戏并加入。")
            ];
        return [
            first,
            hosting ? new(2, "在游戏内创建局域网对局", "让队友打开局域网列表，刷新后选择你的房间。")
                    : new(2, "进入游戏的局域网列表", "等房主建好游戏，刷新列表并加入。"),
            new(3, "搜不到房间？", "如果游戏支持直接连接，可以切换到「IP 直连」。")
        ];
    }
}
