# AI决策学习 · 杀戮尖塔 2

在 Steam 版《杀戮尖塔 2》中查看 AI 的战斗和选路建议，也可以在主菜单或暂停菜单查询卡牌选取率。单人模式支持 AI 接管，联机时每位玩家自行操作。

## 下载 2.8.1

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

## 第一次使用

在模组设置中启用 **AI 分析**，进入对局即可查看建议。首次加载默认模型需要一些时间。单人对局中，**F7** 开关全程接管，**F8** 开关战斗接管，再按一次即可取回控制。两个快捷键都可以在模组设置中修改。

**更新或卸载**时先退出游戏。用新版安装包运行安装器，主菜单选 **1** 更新。选 **2** 并按提示确认即可卸载。更多操作说明见 ZIP 内的 `安装资源/安装与使用.md`。

开发者在 Mac 上接手项目时，可按交接指南获取源码、构建两个游戏分支并制作安装包。[Mac 开发交接 README](README-Mac.md)

## 许可与来源

本项目的原创代码采用 [MIT 许可证](LICENSE)。模型、字体、依赖及其他第三方内容遵循各自的许可，详见[来源说明](licenses/SOURCES.txt)、[SpireNet 声明](spirenet/NOTICE.txt)和 [AlphaDefect 声明](NOTICE-AlphaDefect.md)。

[stable-win]: https://github.com/zyf072/Spire2_AIAdvisor/releases/download/v2.8.1/AIAdvisor-2.8.1-Stable-v0.111.1-Windows-x64.zip
[stable-mac]: https://github.com/zyf072/Spire2_AIAdvisor/releases/download/v2.8.1/AIAdvisor-2.8.1-Stable-v0.111.1-macOS-Apple-Silicon.zip
[beta-win]: https://github.com/zyf072/Spire2_AIAdvisor/releases/download/v2.8.1/AIAdvisor-2.8.1-Beta-v0.114.0-Windows-x64.zip
[beta-mac]: https://github.com/zyf072/Spire2_AIAdvisor/releases/download/v2.8.1/AIAdvisor-2.8.1-Beta-v0.114.0-macOS-Apple-Silicon.zip
