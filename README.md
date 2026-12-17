# 游戏联机大厅

基于 EasyTier 的 Windows 10/11 x64 联机工具，内置 EasyTier v2.6.4。 [下载 Windows x64](https://github.com/LimingDusk/easytier-game-lobby/releases)

## 快速开始

1. 下载 `GameLobby-win-x64.exe` 并双击运行，按提示授予管理员权限。
2. 双方选择同一个游戏模块。房主点「创建房间」并分享邀请码，好友粘贴后点「加入房间」。
3. 在「房间成员」查看虚拟 IP，联机期间保持大厅运行。
4. 点「离开房间」左侧的「房间聊天」展开或收起聊天。有未读消息时，入口会亮红点。

- **《文明 VI》** 在「多人游戏 → 本地网络」中建房或加入。
- **我的世界 Java 版** 房主在单人世界选「对局域网开放」，好友在「直接连接」输入 `房主虚拟IP:端口`。端口以游戏聊天栏本次显示为准。
- **自定义联机** 房主在游戏内建房，好友搜房或用房主的虚拟 IP 和游戏端口直连。

自己的消息会立即显示，气泡下方会逐步显示已确认送达的人数。每条消息从发送起最多等待约 6 秒。只有自己在房间时，消息仅自己可见。成员查询失败时会暂停发送并保留草稿，查询恢复后可继续发送。拖选正文后按 `Ctrl+C` 复制选中内容，或点时间旁的复制图标复制整条。

## 更新

大厅启动时自动检查更新。离开房间后点「安装更新」，校验通过后大厅会重启。

v0.4.1 及以上版本支持增量更新。新版带增量清单时，大厅优先复用本机已有的数据，只下载缺少的部分。更早的版本首次更新会下载整包。

下载中断会自动重试，暂停后可继续下载。v0.4.3 起，增量下载中断时优先重试缺失的区间。安装成功后，大厅会清理超过 7 天未写入的旧程序和废弃下载，保留当前版本、上一次安装的版本和仍在使用的文件。反复更新失败时，可以手动下载并运行最新版。

## 排查与构建

「网络诊断」可查看节点连接、设置引导地址和导出日志。建房时默认随机选引导节点，本机监听端口由系统分配。大厅确认 Windows 已分配虚拟 IP 后才显示「房间已连接」。成员列表通常每 4 秒刷新，最小化后每 12 秒刷新，恢复窗口时立即刷新。引导连接和广播统计仅在查看诊断页时轮询。

Windows 上安装 .NET 8 SDK 后，在仓库根目录执行以下命令构建开发版并安装内核。

```powershell
dotnet build src/GameLobby.csproj
.\scripts\Install-Engine.cmd
```

脚本默认安装到 `src\bin\Debug\net8.0-windows\engine`。其他输出目录可用 `.\scripts\Install-Engine.cmd -Destination ".\src\bin\Release\net8.0-windows\engine"` 指定 EXE 同级的 `engine` 目录。发行版已内置内核。

[构建与测试流程](.github/workflows/windows.yml) · [EasyTier 发行包](https://github.com/EasyTier/EasyTier/releases/tag/v2.6.4) · [EasyTier 源码和许可证](https://github.com/EasyTier/EasyTier/tree/v2.6.4)
