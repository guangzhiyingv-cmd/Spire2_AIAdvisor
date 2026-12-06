# 在 Mac 上接手《杀戮尖塔 2》AI 决策学习

> 归档于 2.8.2。下文路径和命令对应该标签。当前目录结构见[开发指南](README.md)。

在 **Apple 芯片 Mac** 上可以修改模组、运行安装器测试，并生成 Windows x64 和 macOS arm64 两套安装器。只改安装器时，装好 Git 和 Go 即可开始。改游戏逻辑时，再准备 .NET 9 SDK 和对应游戏版本的程序集。

## 第一次打开项目

```sh
git clone --branch v2.8.2 https://github.com/zyf072/Spire2_AIAdvisor.git
cd Spire2_AIAdvisor
repo="$(pwd -P)"
work="$HOME/Spire2-build/2.8.2"
mkdir -p "$work/downloads" "$work/out"
```

在 Mac 的 Codex 中打开刚克隆的 **Spire2_AIAdvisor** 文件夹。可以直接把这句话发给它：

> 先读 README-Mac.md，检查当前分支和工作区。我要修改【填需求】。请根据改动选择安装器、正式版或 Beta 版的构建流程，并说明实际测试了哪些平台。

本文以 [2.8.2](https://github.com/zyf072/Spire2_AIAdvisor/releases/tag/v2.8.2) 为基线。需要复现发布版本时，在干净的工作区运行 `git switch --detach v2.8.2`。后面的命令沿用上面的 `repo` 和 `work` 变量。

## 按改动找入口

| 要改什么 | 源码入口 | 怎样验证 |
| --- | --- | --- |
| 安装、更新、卸载、目录授权 | `distribution/installer/main.go`、`main_test.go`、同目录的《安装与使用.md》 | 在 Mac 跑 Go 测试和实际安装，再交叉编译 Windows 安装器 |
| AI 面板、存档提醒、决策、接管 | `SaveMonitor.cs`、`Advisor.cs`、`Panel.cs`、`CombatPilot.cs`、`RunPilot.cs` | 编译目标游戏版本，在游戏中验证相应操作 |
| 模型启动、下载、推理 | `RuntimeFiles.cs`、`LegacyModels.cs`、`worker.py`、`spirenet/` | 查看游戏日志；改推理时在真实对局或 `probes/` 样本上跑一次 |
| 卡牌统计、编码、本地化 | `CardPick*.cs`、`cardstats/`、`Encoder/`、`SpireNetEncoding/`、`localization/` | 验证改动的界面或决策场景；设置文案由 `build_localization.gd` 打入 PCK |

## 改安装器：Mac 测试，双平台出包

从仓库根目录运行。Go 需要 1.23 或更高版本（源码使用 `filepath.Localize`）。

```sh
cd "$repo/distribution/installer"
go test -count=1 -v main.go main_test.go
go vet main.go main_test.go
CGO_ENABLED=0 GOOS=darwin  GOARCH=arm64 go build -trimpath -ldflags='-s -w' -o "$work/out/安装程序" main.go
CGO_ENABLED=0 GOOS=windows GOARCH=amd64 go build -trimpath -ldflags='-s -w' -o "$work/out/安装或卸载.exe" main.go
cd "$repo"
```

**只改安装器时**，可直接复用对应版本已发布的完整 ZIP。以下命令使用 GitHub CLI 下载基线，再用系统的 `zip` 更新副本。正式版和 Beta 版各有独立的游戏负载，分别保留。若本次还改了安装说明，将相应改动合入每份包的 `安装资源/安装与使用.md`，保留各版本自己的说明。

```sh
gh release download v2.8.2 --repo zyf072/Spire2_AIAdvisor --pattern '*.zip' --dir "$work/downloads" --skip-existing
(
  set -eu
  stage="$(mktemp -d)"
  mkdir -p "$stage/安装资源"
  install -m 755 "$work/out/安装程序" "$stage/安装资源/安装程序"
  install -m 755 "$work/out/安装或卸载.exe" "$stage/安装或卸载.exe"
  cd "$stage"
  for src in "$work"/downloads/AIAdvisor-*.zip; do
    out="$work/out/$(basename "$src")"
    case "$src" in
      *macOS-Apple-Silicon.zip) entry='安装资源/安装程序' ;;
      *Windows-x64.zip)         entry='安装或卸载.exe' ;;
      *) continue ;;
    esac
    cp "$src" "$out"
    zip -q "$out" "$entry"
    unzip -tq "$out"
    unzip -p "$out" "$entry" | cmp - "$entry"
  done
)
```

Mac ZIP 顶层的 `安装或卸载.command` 会启动 `安装资源/安装程序`。真机验收时解压新 ZIP，用平时玩游戏的账户运行：先取消一次授权，再重新安装并允许访问。启用 AI 后进一场战斗，确认面板能给出建议。默认模型缓存位于 `~/Library/Application Support/SlayTheSpire2/SpireCoach`，游戏日志在同级的 `logs/godot.log`。Windows 的真实 ACL 和系统弹窗可交给 Windows 测试机验证。

## 改 C#：先选游戏版本

| 游戏分支 | 对应源码 | 构建选项 | 发布包中应更新的文件 |
| --- | --- | --- | --- |
| Beta `v0.114.0` | 仓库根目录 | 默认 | `AlphaDefectAdvisor-0.114.0.bin` |
| 正式版 `v0.111.1` | [正式版 2.8.2 源码快照](../../distribution/sources/stable-adapter-2.8.2-v0.111.1.zip) | `-p:DefineConstants=STS2_STABLE` | `AlphaDefectAdvisor-0.111.1.bin` |

**准备引用。** 在 Steam 用「管理 → 浏览本地文件」找到对应版本的游戏。在终端把游戏目录拖到 `find` 命令后，查找 `sts2.dll`。将同时含有 `sts2.dll`、`GodotSharp.dll`、`0Harmony.dll` 的目录设为 `game_dir`。BaseLib v3.4.8 可以直接从对应的安装包取出。以下以正式版为例：

```sh
game_dir="/替换为对应版本的程序集目录"
base="$work/BaseLib-v3.4.8.dll"
unzip -p "$work/downloads/AIAdvisor-2.8.2-Stable-v0.111.1-macOS-Apple-Silicon.zip" '安装资源/BaseLib/BaseLib.dll' > "$base"
ls -l "$game_dir/sts2.dll" "$game_dir/GodotSharp.dll" "$game_dir/0Harmony.dll" "$base"
dotnet --list-sdks
```

若 Mac 游戏目录缺少托管 DLL，也可在 Mac 上用拥有游戏的 Steam 账户下载对应版本的 Windows depot 作为编译引用。打开 Steam 控制台（终端运行 `open 'steam://open/console'`），按分支输入下表命令。下载后从 Steam 输出的位置取 `data_sts2_windows_x86_64`。两条命令共用同一 depot，切版本之前先把所需引用保存到各自的目录。可用 `shasum -a 256 "$game_dir/sts2.dll"` 核对。

| 版本 | Steam 控制台命令 | Windows 引用 `sts2.dll` 的 SHA-256 |
| --- | --- | --- |
| 正式版 | `download_depot 2868840 2868841 5729339753299691508` | `3fb1fa1bf0249087b706a5d0f062a60579e2f5b08df4ee477ddd6f2607f654d5` |
| Beta | `download_depot 2868840 2868841 4050608647829094730` | `ddceb87905b6096deb7be975922e24a53992453675df26df545b1c46b1826c5d` |

**编译选定的分支。** 先设好该分支的 `game_dir`。正式版源码首次解压到仓库外，后续直接编辑解压目录。这样 Beta 工程的 C# 文件扫描不会把两套源码混在一起。

```sh
# Beta，使用 v0.114.0 引用
dotnet build "$repo/AlphaDefectAdvisor.csproj" -c Release \
  "-p:GameDir=$game_dir" "-p:BaseLibPath=$base"

# 正式版，切换 game_dir 到 v0.111.1 后执行
stable="$work/stable-src"
unzip -n "$repo/distribution/sources/stable-adapter-2.8.2-v0.111.1.zip" -d "$stable"
# 快照已包含发布时的共用代码。后续修改共用文件时，请同步到两个工程。
dotnet build "$stable/AlphaDefectAdvisor.csproj" -c Release \
  "-p:GameDir=$game_dir" "-p:BaseLibPath=$base" -p:DefineConstants=STS2_STABLE
```

产物在各自工程的 `bin/Release/net9.0/AlphaDefectAdvisor.dll`。本机试跑时先退出游戏，把产物按表中名称放进已安装的 `SlayTheSpire2.app/Contents/MacOS/mods/AlphaDefectAdvisor/`。同目录较小的 `AlphaDefectAdvisor.dll` 是根据游戏版本选择适配器的加载器。两个分支都要支持的改动，应分别合入、编译和测试。正式版工作目录在 Git 仓库外，提交时记得把改过的正式版源码归档回仓库，归档内容沿用原快照文件清单。

### 构建带复盘和 SpireNet v2.2 的开发版

构建 3.0.1 时请将上面的 BaseLib 引用换成 v3.4.9。正式版请将解压来源换成 [正式版适配器快照](../../distribution/sources/stable-adapter-3.0.1-v0.111.1.zip)，解压到新的工作目录。Beta 直接编译当前源码。两个版本都要同时更新适配器、设置 PCK、字体、`cardstats/card-picks-v1.json.gz`、`worker.py` 和整个新版推理目录。请按 `spirenet/models/SHA256SUMS` 准备 1207 六份权重，勿混用已发布的 2.8.2 权重。保留两份 .table 文件，跳过旧的 .pyd 和 catalog_features.npz。在已安装推理依赖的环境运行 `python distribution/test-win-estimate.py`，可核对六个角色的胜率及行动概率。

## 发布前核对

- **模型与运行环境**：六个 SpireNet 权重已随 Git 源码提供，可运行 `(cd "$repo/spirenet/models" && shasum -a 256 -c SHA256SUMS)`。平台运行环境、BaseLib 和已构建的 PCK 可从对应 Release ZIP 的 `安装资源/` 取回。
- **游戏负载有改动**：以同分支、同平台的 Release ZIP 为底包，替换 `安装资源/AlphaDefectAdvisor/` 下实际变更的文件。对每个变更条目重算 SHA-256，写入 `安装资源/清单.json` 的 `Files.AlphaDefectAdvisor`，键为模组内相对路径。安装器会逐文件核对这些值。仅更新安装器可执行文件时使用上面的 ZIP 更新命令即可。
- **旧打包脚本**：`distribution/build_installer.py` 依赖本机 `release/` 下的 2.5.0 旧包、PCK 和已编译 DLL。当前 2.8.2 安装包使用“加载器 DLL + 版本适配器 BIN”的布局。全新克隆优先用本页的 Release 底包流程。
- **交付给玩家**：代码提交与 Release 附件是两步。用户要求发布安装包时，上传实际生成的 ZIP，逐份核对 GitHub 附件的文件大小和 SHA-256，并打开 README 中对应的下载链接检查。

2.8.2 的两套适配器均已在 Windows 编译并验证 BaseLib 3.4.8 初始化。双人测试通过本地 FastMP 连接，未验证 Steam 公网或真人五人联机。Mac 安装授权和游戏运行仍需真机验证。
