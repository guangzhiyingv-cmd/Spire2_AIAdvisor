# SpireNet v2.2 抓牌表

游戏 v0.114.0，标准单人进阶 10，每角色 1,000 个种子。使用模组 `spirenet/models/SHA256SUMS` 指定的 1207 EMA 权重。重新汇总已有样本不消耗局数，无需 GPU。

## 从已有记录重建

在仓库根目录使用 Python 3.11 或更高版本和 NumPy。将原始记录解压得到 `results/角色ID/0000.started` 和对应的 `0000.json.gz` 等文件。

```sh
python distribution/sampling/test_sampling.py
python distribution/sampling/aggregate.py results output
python distribution/sampling/verify.py results output
```

核对成功后将 `output/card-picks-v1.json.gz` 放到 `cardstats/`。文件名的 v1 指数据格式。模型版本、哈希、局数和胜场都在表内。CSV 是全局、各幕及各楼层汇总，空百分比表示一次也没出现。panel.json 记录各局种子和压缩记录的 SHA-256，audit.json 记录终局原因和排除项。汇总命令加 `--audit-only` 可检查进行中的样本，不写表。

每份已打开并完成选择的普通战后卡牌奖励算一组。同组按卡牌 ID 去重，升级版归入原牌，重抽前后出现过的牌均计入。同组多选按实际拿取的不同 ID 计数。跳过时出现次数仍然增加。统计限角色单人奖励池，排除事件、商店、未打开及未完成的选择。各范围均计算拿取次数除以出现次数。区间按整局聚类，全局和分幕另做 1,000 次整局重采样。重采样只读取现有记录。

## 采样环境留档

本批已固定配额。重建表时无需调用 sample_gpu.py。

- Linux、.NET 9、支持 CUDA 的 PyTorch。模拟器取自 [SpireNet](https://github.com/YuuLuo/spirenet/tree/192d5c650e8156481db515c67fc5fa182e6c7a13) 的 host。使用本地游戏运行文件及其公开成员引用程序集构建。游戏 DLL 指纹见 tickets.py。
- 将 [SpireAdvisor](https://github.com/YuuLuo/spire-advisor/tree/5ee19efb6a881a64a13aa5c5f99d633559843925/mod/HostSrc) 的 SpireHost.Obs 下 Encoding、Schema 两目录的 C# 源码同步至模拟器。Protocol/ProtocolServer.cs 的可用标志中，在 Calc4Truth 后增加 Calc5Truth、Calc6Truth。编译 host/SpireHost 的 Release 版本。
- 本次工作目录为 /workspace/study/v22。放入 sample_gpu.py、tickets.py、offers.py 及模组 spirenet 下的 policy.py、spire、models、两份 .table 和 vocab.json。host 子目录放编译好的模拟器，host/vocab 内放 vocab.json 和改名为 catalog.json 的 catalog.table。game 指向游戏运行文件目录，含 fair-localization-eng.json。设置 SPIREHOST_GAME_DIR 指向同一目录。
- 全部进程共用同一 results 目录。每个角色只允许 0 到 999 的编号。先以排他方式创建并同步 .started 文件，再发送一次 RESET。即使进程中断也不回收编号。缺失时汇总会拒绝生成正式表。
- 入口以角色 ID 为参数，--start 包含起点，--end 不包含终点。每个角色两个进程，每进程 48 个模拟器槽位。铁甲战士最先完成的 8 局计入该角色的 1,000 局。并发进程竞争同一编号时只有一个能启动。
- 每局独立维护循环限制及移除规则，按合法行动中最高分执行，无读档。推理为 FP32，矩阵乘允许 TF32。批次组成、硬件或运行库差异可能影响极接近的分数。原始逐局记录是复查本批结果的依据。
