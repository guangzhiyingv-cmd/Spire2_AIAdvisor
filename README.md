# AI决策学习 · 杀戮尖塔 2

在 Steam 版《杀戮尖塔 2》中查看 AI 的战斗和选路建议，也可以在主菜单或暂停菜单查询卡牌选取率。单人模式支持 AI 接管，联机时每位玩家自行操作。

## 下载 2.8.2

先在游戏主菜单查看版本号，再按电脑系统下载表中对应的 ZIP。安装包已包含默认模型和 CPU 推理环境。

| 游戏版本 | Windows x64（Intel / AMD） | macOS 12 及以上（Apple 芯片） |
| --- | --- | --- |
| 正式版 `v0.111.1` | [下载 Windows 正式版][stable-win] | [下载 Mac 正式版][stable-mac] |
| Beta 版 `v0.114.0` | [下载 Windows Beta 版][beta-win] | [下载 Mac Beta 版][beta-mac] |

也可以在 [GitHub Releases](https://github.com/zyf072/Spire2_AIAdvisor/releases/latest) 的 **Assets** 中找到上述中文安装包。

## 安装

1. 退出游戏，把下载的 ZIP **完整解压**到普通文件夹。启动文件和「安装资源」文件夹应位于同一层。
2. Windows 双击 `安装或卸载.exe`，Mac 双击 `安装或卸载.command`。在安装器主菜单输入 **1** 并回车，核对游戏目录。若安装器找不到游戏，可在 Steam 库右键《杀戮尖塔 2》，选择「管理 → 浏览本地文件」，将打开的目录粘贴给安装器。
3. 如果提示缺少 **BaseLib**，在依赖选择菜单输入 **2** 可安装随包提供的 v3.4.8 和兼容性组件。也可以选择创意工坊订阅，等 Steam 下载完成后再运行安装器。
4. 看到「安装完成」后启动游戏。在模组列表中启用 BaseLib、兼容性组件和「AI决策学习」，按游戏提示重启。

## 更新和故障排查

2.8.2 已修复正式版 v0.111.1 搭配 BaseLib 3.4.8 时的初始化错误。更新后请到模组列表核对实际加载的版本。若同时安装了独立包和[创意工坊版](https://steamcommunity.com/sharedfiles/filedetails/?id=3846750678&l=schinese)，旧副本可能仍在生效。

模型加载或推理失败时，可在 AI 面板查看排查建议并复制报错信息。反馈时请附上游戏版本、模组版本、角色和模型。联机问题请注明人数、房主或客机及游戏模式。

Windows 用户可在报错后按 Win + R，输入 `%APPDATA%\SlayTheSpire2\logs`，打开 `godot.log`。若异常内容不同，请提供游戏和模组版本，以及 `Exception thrown when calling mod initializer` 附近的错误信息，尤其是以 `--->` 开头的行。分享前可遮去个人路径。

## 第一次使用

在模组设置中启用 **AI 分析**，进入对局即可查看建议。首次加载默认模型需要一些时间。单人对局中，**F7** 开关全程接管，**F8** 开关战斗接管，再按一次即可取回控制。两个快捷键都可以在模组设置中修改。

**更新或卸载**时先退出游戏。用新版安装包运行安装器，主菜单选 **1** 更新。选 **2** 并按提示确认即可卸载。更多操作说明见 ZIP 内的 `安装资源/安装与使用.md`。

奖励页有金币时，面板优先提示领取，跳过模型打分。单人全程接管会自动领完金币，再分析其他奖励。仅查看建议、仅接管战斗或联机时，金币仍由玩家点击领取。

## 多人联机兼容

使用人数上限扩展模组时，SpireNet 可在超过四人的房间中为本地玩家提供建议。模型最多读取四人的详细信息，按原座次保留前三人和第四人。如果你坐在第五位或之后，第四个模型席位会留给你。其余队友仍可作为战斗目标，但建议可能不够准确。此功能仍在测试，联机不支持自动接管。

## 存档提醒

启用 AI 分析后，单人玩家和联机房主进入新节点时，模组会只读核对当前本地存档。连续两个节点未能确认进度时，AI 面板会显示提醒，折叠后仍可见。确认保存恢复后，提醒会自动消失。联机客机不检查房主的存档。

看到提醒时请暂停推进，先不要读档或退出。若开启了全程接管，请先用接管快捷键停止。可检查存档所在磁盘的剩余空间，并保留游戏日志中包含 `Save check` 或 `Failed to save run` 的内容。提醒不会自动暂停游戏、改写存档或验证 Steam 云同步。

开发者在 Mac 上接手项目时，可按交接指南获取源码、构建两个游戏分支并制作安装包。[Mac 开发交接 README](README-Mac.md)

## 许可与来源

本项目的原创代码采用 [MIT 许可证](LICENSE)。模型、字体、依赖及其他第三方内容遵循各自的许可，详见[来源说明](licenses/SOURCES.txt)、[SpireNet 声明](spirenet/NOTICE.txt)和 [AlphaDefect 声明](NOTICE-AlphaDefect.md)。

[stable-win]: https://github.com/zyf072/Spire2_AIAdvisor/releases/download/v2.8.2/AIAdvisor-2.8.2-Stable-v0.111.1-Windows-x64.zip
[stable-mac]: https://github.com/zyf072/Spire2_AIAdvisor/releases/download/v2.8.2/AIAdvisor-2.8.2-Stable-v0.111.1-macOS-Apple-Silicon.zip
[beta-win]: https://github.com/zyf072/Spire2_AIAdvisor/releases/download/v2.8.2/AIAdvisor-2.8.2-Beta-v0.114.0-Windows-x64.zip
[beta-mac]: https://github.com/zyf072/Spire2_AIAdvisor/releases/download/v2.8.2/AIAdvisor-2.8.2-Beta-v0.114.0-macOS-Apple-Silicon.zip
