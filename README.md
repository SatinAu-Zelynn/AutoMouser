# AutoMouser

基于 **Windows App SDK (WinUI 3)** 与 **.NET 10** 原生架构重构的 Twitch Drops（掉宝）自动挂机领取工具，参考并还原自 [TwitchDropsMiner](https://github.com/DevilXD/TwitchDropsMiner)。

## 主要特性

- **极低资源占用**：每隔约 20 秒向目标直播流发送轻量级 `HEAD` 请求模拟观看，无需下载任何视频或音频流数据。
- **实时 WebSocket 追踪**：支持最多 8 条分片 WebSocket 连接（同时追踪最多 199 个频道），实时感知开播、下播、观众数变化与掉宝进度，并自动领取奖励。
- **灵活的挖掘策略**：
  - 仅观看优先列表中的游戏
  - 优先挖掘即将结束的掉宝活动
  - 优先挖掘频道数量较少的掉宝活动
  - 支持游戏优先列表排序与排除列表过滤
- **Windows 原生体验**：
  - 支持深色 / 浅色模式自动跟随 Windows 系统主题
  - 关闭窗口自动最小化到系统托盘后台运行，右键托盘菜单可快速切换主面板 / 库存 / 设置或退出
  - 记忆窗口大小、位置与库存筛选状态，支持开机自启及托盘通知

## 运行环境

- **操作系统**：Windows 10 (1809+) 或 Windows 11 (x64)
- **构建环境（仅源码编译需要）**：.NET 10 SDK、Windows App SDK 2.6

## 快速上手

1. 启动 AutoMouser 后，在弹出的内置登录窗口中登录您的 Twitch 账号。
2. 前往 Twitch 官网确保已将需要领取掉宝的游戏账号与 Twitch 账号完成关联。
3. 打开 **设置** 页面，按需选择“掉宝挖掘模式”，或将目标游戏加入“优先列表 / 排除列表”，点击右上角 **应用并刷新** 即可开始自动挂机。
4. 点击窗口关闭按钮会自动最小化到系统托盘持续挂机；如需完全退出，请右键点击托盘图标并选择 **退出 AutoMouser**。

## 从源码构建

```powershell
# 编译 Debug 版本
dotnet build .\AutoMouser\AutoMouser.csproj -c Debug -p:Platform=x64

# 打包 MSIX 安装包
powershell -ExecutionPolicy Bypass -File .\build-msix.ps1 -Arch x64
```

## 致谢

- 核心协议与挖掘逻辑参考自开源项目 [TwitchDropsMiner](https://github.com/DevilXD/TwitchDropsMiner)。

## 开源协议

本项目基于 [MIT License](LICENSE) 开源。
