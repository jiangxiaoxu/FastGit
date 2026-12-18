# Windows x64 验证记录

## 2026-12-17 至 18 日原生 Git 数据缓存

同版本 Git for Windows 2.56.1.windows.2 与集成版在新建临时仓中使用同一份索引和文件. 普通命令由 Git 解析并生成输出. 独立版配官方 Git 时, 普通命令转发给该 Git, 不启动服务. 本节之后保留旧实现的历史结果, 其中的命令输出缓存, 代执行次数和候选阈值不适用于当前版本.

### 大量仅含忽略文件的目录

NTFS 临时仓有 2048 个已跟踪文件, `Build/` 下分 256 组, 共 49,152 个叶目录, 各有一个被 `*.tmp` 忽略的文件. 两端都关闭 Git 自带的 fsmonitor, untrackedCache 和 fscache. 使用 `--no-optional-locks status --porcelain=v2 -z -unormal`, 在同一索引上逐字节对照输出, 错误流和退出码, 核实索引未变. 两端均开启 Trace2. 官方 Git 先遍历一次, 已预热系统文件缓存.

| 操作 | 集成版 | 官方 Git | 集成版访问目录 |
| --- | ---: | ---: | ---: |
| 初次构建工作树缓存 | 18.18 s | 16.33 s | 49443 |
| 不做改动重复读取两次 | 84 / 76 ms | 沿用首次对照 | 0 / 0 |
| 改用 `--porcelain=v1 --branch -z` | 78 ms | 17.85 s | 0 |
| 在两个源码目录中分别修改和新增 1 个文件 | 92 ms | 17.50 s | 4 |
| 在最后一个叶目录新增未被忽略的文件 | 166 ms | 16.98 s | 4 |

官方 Git 四次均访问 49,443 个目录. 新增可见文件后两端都报告 `Build/`. 集成版复用了 446 个目录检查结果, 下一次读访问 0 个目录. 整组服务峰值工作集 32.4 MiB. 这组测量只体现建表后的复用收益, 首次建表仍需完整遍历.

### 带路径范围的增量遍历

2026-12-18 在 NTFS 临时仓使用同一布局的较小版本, 2048 个已跟踪文件, 4096 个只含忽略文件的叶目录. 两端运行 `--no-optional-locks status --porcelain=v2 -z -unormal -- .`. 每次比较输出, 错误流, 退出码和未变的索引. 先前版本在两次编辑后都遍历了全部 4163 个目录, 分别耗时 2298 和 2230 ms, 同轮官方 Git 为 2303 和 2168 ms. 两轮系统负载不同, 下表给出改动后同轮对照.

| 操作 | 集成版 | 官方 Git | 集成版访问目录 | 复用子树 |
| --- | ---: | ---: | ---: | ---: |
| 首次查询 | 1549 ms | 1496 ms | 4163 | 0 |
| 改用 `--porcelain=v1 --branch -z` | 84 ms | 1395 ms | 0 | - |
| 修改 1 个源码文件并在另一源码目录新增 1 个文件 | 86 ms | 1439 ms | 4 | 31 |
| 在最后一个叶目录新增可见文件 | 114 ms | 1432 ms | 4 | 159 |

官方 Git 四次均遍历 4163 个目录. 两轮集成版均无监控缺口, 每次编辑后均只复查 1 个已跟踪文件, 服务峰值工作集分别为 30.5 和 29.8 MiB. `Listings.ps1` 另用 10 组查询覆盖根路径, 多个目录, literal 和 glob, 连续两次增量遍历, 以及索引增删导致的目录折叠变化.

### 分散修改与索引更新

NTFS 上的 65,536 个已跟踪文件均匀分布在 16,384 个目录, 每个目录另有 1 个未跟踪文件. 每个文件有独立文件 ID, 已跟踪文件共用内容相同的 blob. V2 索引开启 `index.skipHash`. 读操作使用 `--no-optional-locks`, 每次对比 stdout, stderr, 退出码, 索引字节及修改时间. `add` 另用官方 Git 和独立索引对照. 还核对了关闭 FSMonitor, untrackedCache 和 fscache 的 Git 结果.

以下是同一进程外服务连续运行时的单次 CLI 耗时, 单位 ms, 含进程启动和 Trace2. 未清空系统文件缓存. 首次包含服务启动和建表. 检查项和目录数分别来自 `fastgit/tracked/checked` 和 `read_directory/directories-visited`, 不能换算为物理磁盘读写次数.

| 操作 | 集成版 | 官方 Git | 检查项 | 遍历目录 |
| --- | ---: | ---: | ---: | ---: |
| 首次 `status --porcelain=v2 -z -uall` | 4739 | 3773 | 65536 | 16385 |
| 再加 `--branch --ahead-behind` | 128 | 3871 | 0 | 0 |
| `ls-files -oz --exclude-standard` | 93 | 2862 | - | 0 |
| `status -uno` | 102 | 1120 | 0 | - |
| 修改 1 项并在另一目录新增文件后 `status -uall` | 138 | 3716 | 1 | 3 |
| 删除新增文件后 `status -uall` | 134 | 3854 | 1 | 2 |
| 在第三个目录暂存新文件后 `status -uall` | 138 | 3843 | 2 | 2 |
| 累计修改 512 项后 `status -uno` | 319 | 1233 | 512 | - |
| 累计修改 513 项后 `status -uno` | 336 | 1125 | 513 | - |
| 累计修改 4097 项后 `status -uno` | 1505 | 2258 | 4097 | - |

初版在 512 和 4097 项两次触发 `USN time limit`, 分别耗时 1059 和 3080 ms, 两次均重查 65,537 项. 改用已核实文件 ID 和同名修改通知核对普通写入后, 这轮 11 个样本只建一次基线, 无监控缺口, 最后一次仍复用 61,440 项. 服务峰值工作集从 135.7 MiB 降至 72.2 MiB. 另一个 8193 项, 4097 目录的 NTFS 临时仓也只检查了 512, 513 和 4097 个对应的变化项.

### ReFS 索引替换和延迟关闭

2026-12-18 在工作区的 ReFS 临时仓逐组测试, 不扫描实际资产仓. 4097 个已跟踪文件分布在 64 个目录, 每个目录另有 1 个未跟踪文件. 每次写入只执行一次, 对照两份独立索引, 使用与上节相同的读操作核验方式. 表中为同轮单次 CLI 耗时和 Trace2 计数.

| 操作 | 集成版 | 官方 Git | 检查项 | 复用项 | 遍历目录 |
| --- | ---: | ---: | ---: | ---: | ---: |
| 首次 `status -uall` | 182 ms | 81 ms | 4097 | 0 | 65 |
| 第一次重读 | 82 ms | 87 ms | 0 | 4097 | 31 |
| 加 `--branch --ahead-behind` | 77 ms | 96 ms | 0 | 4097 | 0 |
| 修改 1 项并在另一目录新增文件 | 76 ms | 77 ms | 1 | 4096 | 3 |
| 暂存第三个目录中的新文件后 | 79 ms | 79 ms | 2 | 4096 | 2 |
| 累计修改 512 项后 `status -uno` | 97 ms | 81 ms | 512 | 3586 | - |
| 累计修改 513 项后 `status -uno` | 101 ms | 79 ms | 513 | 3585 | - |
| 累计修改 4097 项后 `status -uno` | 183 ms | 145 ms | 4097 | 1 | - |

12 组结果均匹配, 一次建表, 无监控缺口, 服务峰值工作集 35.7 MiB. 此规模下大量修改时集成版耗时较高. 这组验证关注重查范围, 不能据此预测真实资产仓的耗时.

先前 `add` 后会重查全部 4098 项. 用 12 个真实文件加 4085 个虚拟索引项复现后, 定位到工作树外的对照索引副本. ReFS 复制 327887 字节的索引时, 在创建和关闭间短暂设置了 `SparseFile`. 校验该完整序列后, 真实索引迟关, 副本迟关, 两份副本与真实索引依次替换三组均保持复用. `DeferredDeletes.ps1` 的 19 组测试也通过, 包括额外链接, 未核实元数据和超过 512 个文件时的保护.

同一卷另有高强度写入时, 另两次小仓试验分别遇到 32 MiB USN 历史被覆盖和预热期间无法核实删除历史, 都未完成复用断言. 上表取自卷活动降低后的一次完整运行. 无法证明监控连续时, Git 仍需重新核实工作树.

### 写入与错误报告

- 在 2048 项的独立仓中, 先用只返回固定 token 的 FSMonitor hook 建立干净索引. 通过 `add -u -v` 检查写入, 将暂存的路径, stage, 模式和对象 ID 与关闭缓存的官方 Git 比对. 513 个短路径, 124 个含 NUL 后各占 134 字节的路径, 以及 512 个 assume-valid 条目加 1 个修改, 此前三组均需整批检查 2048 项. 新版最大单轮 preload 分别为 513, 124 和 1. 512 个短路径及 122 个长路径也通过对照.
- 在 1600 项的临时仓中, 仅触摸一个内容不变的文件. 针对该路径的 `diff` 第二轮 preload 从 1600 项降为 1 项, `update-index --refresh` 的 preload 也从 1600 项降为 1 项. 两个命令均由 Git 更新索引.
- `WarmStatus.ps1` 在 `index.skipHash=true` 下暂停前台 clean filter, 期间由另一进程暂存文件. 可写 `status` 未覆盖并发提交到索引的对象. `Monitor.ps1` 用固定 token 的 hook 复现漏报, 验证 `:(attr:probe)` 条件下的 `diff --quiet`, 文件名和补丁都与磁盘对照一致.
- NTFS 上开启 `core.untrackedCache`, 新增或删除未跟踪文件后先做无锁读取, 再执行可写 `status`. 两组最终索引与同一工作树中使用索引副本的官方 Git 逐字节一致. `Refresh.ps1` 还覆盖了可选锁被占用时跳过写入, 随后正常刷新 UNTR.
- 分别切换 `status.showUntrackedFiles` 的 normal/all, 切换 `core.untrackedCache` 的 keep 或 false, 以及暂设 `GIT_FORCE_UNTRACKED_CACHE=0`. 每组均对比首次, 热读, 切换, 恢复和再读的输出及实际索引. 20 次完整索引与 UNTR 均匹配, 恢复后的再次读取均能直接复用目录记录.
- 在另一进程持有 `index.lock` 时, `apply --check --index`, 冲突中的 `rebase --show-current-patch` 和 `am --show-current-patch`, 以及 `update-index --show-index-version` 和其缩写均与官方 Git 的输出, 错误流和退出码一致. 原有索引和锁内容均未改变. `PortableWriterModes.ps1` 核对实际补丁写入等待和超时, `PortableWriter.ps1` 核对按路径设置 FSMonitor 标志不会改变未选择的条目.

### USN 短读与完整复查

单个 `:path` 查询和索引写入提示的等待时间有限. 原先这类请求在读取 USN 超时后会清空工作树缓存. 现在仅在短读耗尽时间且没有其他监控错误时, Git 自行处理当次请求, 服务保留原游标和未消费的通知. `git fastgit stats --full --json` 的 `deferredProbes` 记录这类请求, `lastGapPhase` 标明最近一次实际监控缺口发生在哪个阶段.

`ObservationTests` 在 130 个不同的父目录各改写 1 个文件, 用可控时钟让短读超时. 重复短读没有再访问日志, 下一次完整读取向并发建表请求交付全部 130 个文件的 ID 和路径. 另两组分别模拟完整读取也超时和外部索引目录被替换, 均报告监控缺口. `JournalFenceTests` 另查坏页不会被归为可延期的超时.

Windows x64 上的 Release 构建无警告或错误, 778 项单元测试全部通过. Git 使用工作区 UCRT64 SDK 和 `DEVELOPER=1` 编译, 同时检查了关闭 `WITH_FASTGIT` 时改动过的公共 C 代码. NativeAOT 客户端和服务构建成功. Git LFS 3.8.1 的 git, commands, lfs 和 tools 四组离线测试通过. `Stress.ps1` 在 60 步混合操作中完成 220 次差分比对, 无监控缺口.

## 早期实现的历史记录

本次使用 Git for Windows 2.56.1.windows.2, Git LFS 3.8.1, .NET SDK 10.0.405 和 PowerShell 7.6. 主机为 AMD Ryzen 9 7950X3D. CLI 发布目标为 Windows x64 NativeAOT. 记录日期为 2026-12-13.

## 正确性先于计时

一个 ReFS linked worktree 有 515,915 条记录, 索引为 108,039,832 字节的 V2, 启用 skipHash, 含 IEOT, TREE, UNTR, FSMN 和 EOIE. 同一索引和工作树上, 默认 Git 两次都返回空状态. 只关闭 FSMonitor 后, Git 报告 1 个已跟踪文件的工作树删除. 只关闭 untrackedCache 或 fscache 都没有改变结果.

Windows 普通路径和长路径打开该文件均返回文件不存在, 父目录枚举也缺少此项. 主工作树中同一路径的内容与两个索引内的对象 ID 相符. 这能证明 linked worktree 的一次漏报. 不能由此确定最初是谁删除了文件, FSMonitor 为何漏报, 或其它 ReFS 异常是否同因.

FastGit 的常规加速路径按磁盘状态验收. 使用 `self check -- <文件>` 可核对单个文件. `self verify --full` 对比完整索引清单及关闭缓存的状态, 并提示默认 Git 有无差异. 所有真实工作树查询均为只读. 未重置监视器, 未恢复或暂存文件.

## 复验步骤

```powershell
just test
just test-publish
pwsh -NoProfile -File benchmarks/Measure.ps1 -Repository D:\Repos\LargeWorktree -Exe artifacts/publish/fastgit.exe -DiskReference -Mode all,no,ls-files -Iterations 30 -Warmups 3
just benchmark-edit 30 10000
just benchmark-refresh 30 20000
```

- 常规查询从工作树根执行. 首轮和预热不计入热查询分位数. 计时包括 CLI 启动和管道输出, 不含结果校验. 每组单独比较退出码, stdout 和 stderr 的原始字节摘要. 进程树 CPU 由 Windows Job Object 采集, 常驻服务的 CPU 另计.
- 真实工作树的默认 Git 结果与磁盘对照不一致时, 保留 `mismatchedPairs`, 使用计时前后的两份独立磁盘对照核验 FastGit, 不对不同结果报告加速倍数.
- 合成编辑在临时仓库中修改后立即查询 FastGit, 再用原生 Git 复核, 不轮询等待正确结果. 刷新测试在同一工作树对两份初始相同的索引分别操作, 在首尾轮通过 Git 比对 stage 及 debug 信息. 报告在本地 `artifacts/`, 不提交用户机器和工作树路径.

## 真实工作树

安装件 0.1.0. 各模式独立预热 3 轮后计时 30 轮, 同一服务依次执行 all, no, ls-files. 表中时间均为 ms. 状态查询带 `--no-optional-locks`, `--porcelain=v2 -z`. 原始数据在 `artifacts/ue-native.json`.

| 查询 | FastGit 首次 | FastGit p50 | FastGit p95 | 配置中的 Git p50 | 验收结果 |
| --- | ---: | ---: | ---: | ---: | --- |
| status -uall | 5337.42 | 18.44 | 20.30 | 1712.22 | 与磁盘对照一致. 默认 Git 漏报 1 个删除 |
| status -uno | 21.52 | 18.41 | 19.97 | 177.48 | 复用 all 快照. 默认 Git 漏报同一项 |
| ls-files --stage -z | 104.95 | 36.12 | 37.65 | 406.11 | 79,814,749 字节相同 |

首次 all 包含启动 daemon 和独立扫描 295,015 个目录, 产生 168 个待核对的未跟踪路径或目录. 未回退至 Git 全量扫描. 同一模式计时前后关闭 Git 缓存的参考查询耗时 15,845 和 16,648 ms, 均报告该删除. 两个 status 模式各有 34 次与默认配置不一致, 与磁盘对照均无差异. 索引前后字节摘要及修改时间不变.

90 次正式计时请求全部命中, 没有启动 Git 或写 index. all 组的 FastGit CLI 进程树累计 CPU 约 0.55 秒, daemon CPU 增量低于该计时器分辨率. 首次独立扫描的 daemon CPU 约 15 秒, 不含 Git 子进程. all 组后服务工作集约 276 MiB, 缓存整份索引清单后约 355 MiB.

这些数据只描述本次工作树及机器. 假如工作树持续变化, 通知失效或需要处理全局暂存关系, 延迟可能接近完整 Git 磁盘扫描. 早期试验中快照到期后的 normal 查询曾耗时约 12.5 秒, 本版没有给出最坏延迟保证.

## 隔离仓库

下表为端到端时间, 单位 ms. 两组各 30 轮, 文件操作后立即调用, 不隐藏首次属性检查成本.

| 操作 | 文件数 | FastGit p50 | FastGit p95 | Git p50 | Git p95 |
| --- | ---: | ---: | ---: | ---: | ---: |
| 同长改写单个跟踪文件 | 10,000 | 59.50 | 61.85 | 56.53 | 58.72 |
| 还原单个文件 | 10,000 | 18.50 | 19.38 | 56.65 | 58.97 |
| 同长改写 100 个文件 | 10,000 | 63.04 | 65.59 | 78.15 | 92.85 |
| 新增 uasset 和 umap | 10,000 | 61.01 | 64.71 | 93.96 | 97.47 |
| 迁入整个新目录 | 10,000 | 61.56 | 65.12 | 95.31 | 103.31 |
| update-index --refresh, 无变化 | 20,000 | 18.80 | 19.77 | 67.45 | 69.73 |
| update-index --refresh, 内容相同且 mtime 改变 | 20,000 | 26.56 | 29.51 | 71.25 | 73.74 |

编辑测试共 241 次对照, 原始输出全部一致, 初始查询 FastGit 267 ms, Git 56 ms. 从未检查过属性的文件可能需要启动 Git 判断转换规则, 因此分散地每次只改一个文件时这里略慢. 整目录迁入的最慢一次为 247 ms, 该组有一次通知失效后的全量核验. 刷新测试的 30 次实际写入都由 FastGit 完成, 30 次无变化刷新没有写 index, 没有启动 Git 子进程.

原始报告位于 `artifacts/edit-native.json` 和 `artifacts/refresh-native.json`. 测试仓库关闭 FSMonitor 和 untrackedCache, 不代表真实仓库中扩展重建的代价.

## 覆盖范围

- 142 项单元测试通过. Windows x64 发布件通过 Integration, Formats, Monitor, Discovery, Refresh, Lock 和 Stress. NTFS 上的独立扫描测试有一次未达到热命中断言, 字节差分无误, 随后两次重新建立临时仓库均通过. 未捕获到当次失效的完整原因.
- 解析与序列化覆盖索引 v2-v4, SHA-1, SHA-256, skipHash, 冲突和扩展. CLI 用例覆盖长路径, 中文, 空格, 仅大小写变化, CRLF, 自定义 clean filter, LFS 指针, split index 回退及 linked worktree.
- 大型目录扫描用 4,614 个跟踪文件构造同长改写, 删除, 忽略规则与否定, 新资产, 空目录和外部暂存重命名, 对照 all, normal 和 no 模式. 另用故意不报告变化的 FSMonitor hook 复现原生 Git 错误报告干净, 确认改写, 删除和新增文件均被发现.
- 锁测试覆盖在写句柄占用时等待, 只读调用继续服务, 同名锁替换, 活跃 PID, 真实 commit -a 等待 pre-commit, 自动备份空锁和二进制锁. 压力测试包含快速反复改写, 目录迁入, 原子替换, 监听溢出, 8 个并发客户端及 daemon 重启.
- 不保证所有 Git 版本或第三方过滤器的行为相同. 未在真实大型仓库中执行索引写入或回收锁. 自动恢复只面向可确认的本地固定盘. 透传命令启动后的锁竞争仍由原生 Git 处理.

## 2026-12-17 原生入口回归

在工作区 SDK 中用 `FASTGIT=1` 和 `DEVELOPER=1` 编译 Git. 最后一次 Release 构建通过 1056 项单元测试. 独立 NativeAOT CLI 和随包 client, daemon 分别在临时仓做针对性回归. 本轮未重新验收安装和升级流程.

以下是开发过程中的只读对照, 早于最后的 ReFS 并发调整. 测试包和 Git for Windows 2.56.1.windows.2 在同一 ReFS 工作树各取原始输出. FastGit 按表中顺序各执行 6 次, 同一组后 5 次取中位数. 所有查询使用 `--no-optional-locks`. 仅第一行含冷启动和建表开销.

| 查询 | 首次 (ms) | 重复 p50 (ms) |
| --- | ---: | ---: |
| `status --porcelain=v2 -z -uall` | 19124.46 | 47.29 |
| `ls-files -oz --exclude-standard` | 47.17 | 47.19 |
| `status --porcelain=2 --branch --ahead-behind -z -uall` | 84.85 | 47.94 |
| 同上, 改用 `--no-ahead-behind` | 79.00 | 47.94 |
| 启动器的 status | 338.79 | 46.96 |
| 编辑器的 status | 349.36 | 48.71 |
| `--no-replace-objects ls-files -sz` | 252.56 | 143.60 |
| `ls-files -z -- ':(icase)*.md'` | 270.82 | 44.41 |

48 次比较的 stdout, stderr 和退出码均一致. 同一 PID 的 `stats --full --json` 记录 41 次命中, 1 次全扫, 0 次透传和 0 次索引写入. `verify --full` 独立核对 517244 个条目和完整状态. 108272718 字节的 index 摘要, mtime 及 32 个引用相关文件的快照均未改变.

单独从 `-uno` 开始时, 已发布版和带文件 ID 采集的开发版首查分别为 22.68 s 和 23.37 s. 只采集了一对, 不能据此判断性能变化. 为降低系统 I/O 压力, 后续用 NTFS 临时仓验证功能, 未在大型资产仓复测新的并发上限.

### 单个索引对象

NTFS 临时仓使用 50 万个指向同一 blob 的 v4 索引条目, 不创建对应工作树文件. 先用 `ls-files` 建立索引快照, 再交替启用和禁用同一测试版的加速入口. 每条命令各运行 16 对, 去掉首对, 以下为含进程启动的中位数. 三组的 stdout, stderr 和退出码均与同版官方 Git 一致, 每组增加 16 次命中, 未增加 Git 子进程, 全扫或索引写入.

| 查询 | 原生 ms | 热读 ms |
| --- | ---: | ---: |
| `rev-parse --verify :path` | 42.15 | 20.12 |
| `cat-file -p :path` | 44.01 | 21.26 |
| `show :path` | 44.93 | 22.37 |

### 候选上限

在 NTFS 临时仓比较独立 CLI 的两个 Release 开发构建. 索引含 4097 个 4 字节文本文件. 逐批增加大小变化, 每组重启 daemon, 各执行一次冷读和热读 `--no-optional-locks status --porcelain=v2 -z`. 表内均为旧版 / 新版, 单次耗时包括进程启动, 未清空系统文件缓存. 峰值只计 daemon 工作集.

| 模式 | 候选 | 冷读 ms | 热读 ms | 峰值 MiB | nativeScans | gitCalls |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| `-uno` | 256 | 677 / 681 | 117 / 117 | 61.5 / 61.6 | 1 / 1 | 3 / 3 |
| `-uno` | 257 | 804 / 658 | 116 / 111 | 61.7 / 61.6 | 0 / 1 | 4 / 3 |
| `-uno` | 512 | 808 / 693 | 112 / 105 | 64.5 / 64.3 | 0 / 1 | 4 / 3 |
| `-uall` | 512 | 801 / 826 | 114 / 113 | 63.0 / 62.9 | 0 / 1 | 4 / 3 |
| `-uno` | 513 | 821 / 907 | 110 / 112 | 62.1 / 62.6 | 0 / 0 | 4 / 4 |
| `-uall` | 513 | 785 / 812 | 109 / 113 | 64.6 / 63.6 | 0 / 0 | 4 / 4 |

每组 `fullScans` 均为 1, 包含 FastGit 自建及由 Git 提供的基线. 新版在 513 项时 `failedDiscoveries` 增加 1. 所有热读均命中, 未再调用 Git. 新版另测 `text eol=lf` 的 256 个等长改写和 256 个仅时间戳变化, 只报告 256 个修改. 冷读 968 ms, 热读 109 ms, 峰值 67.2 MiB, 共 5 次 Git 调用, 比 512 个大小变化多一次属性读取和一次内容核对.

26 次查询的 stdout, stderr 和退出码均与 Git for Windows 2.56.1.windows.2 一致, 索引内容和 mtime 未变. 这些样本用于确认切换条件和工作量, 不足以推断稳定的加速比.

随包 NativeAOT 版另用一份 v4 索引验证比例分支, 不创建对应工作树文件. 同一 daemon 在 51200 和 51201 项时分别报告 `candidateLimit` 为 512 和 513, `fullScans` 和 `statScans` 均为 0. 内存单测还覆盖 517244 项对应 5173 个候选.

在一份独立的 513 项文本索引上, 先做只读查询, 再允许 status 刷新 stat. 257 个同长修改全部保留, 包括第二批中的最后一项. 256 个仅时间戳变化的条目和 Git 私有对照索引的 stat 一致. daemon 增加 3 次 Git 调用, 1 次写入, 无新增全扫或透传, 暂存对象不变.

### 工作树比较

`WorktreeDiff.ps1 -WideOnly` 用 140 个小文本文件验证超出 128 项和 16000 字符的工作树路径清单. 130 个同长修改和 1 个仅 stat 变化的文件由同一份计划交给 `diff` 和 `diff-files`, 两次查询的重复读取均命中. 再用私有接口倒序传入 130 项, 故意省略一个已修改的文件. 两条命令的 Trace2 `preload/sum_lstat` 均为 130, 比较输出与官方 Git 显式指定相同路径时逐字节一致.

### 原生参数和过滤器

- `StatusOptions.ps1` 从同版 Git 取得 27 个公开长选项, 每个单独做非终端只读对照. 26 个经过 daemon, 单独的 `--verbose` 由 Git 生成补丁. 另测参数覆盖顺序, 上游和 stash 改动, 对象被替换或移走, 错误退出码及一次可选写回.
- 自定义 clean filter 可根据 `GIT_LITERAL_PATHSPECS` 或 `GIT_CONFIG_PARAMETERS` 返回不同内容. 修复前, 一次错误的 stat 刷新让随后运行的官方 Git 漏报等长改写. `IndexChanges.ps1` 现检查刷新返回 1, 只更新内容相同的文件, 保留修改项及全部暂存对象.
- `Monitor.ps1` 使用故意漏报的 FSMonitor hook. 将它与自定义 clean filter 混为一类时, 只读状态仅列出新增文件. 区分二者后, NativeAOT 版重新报告修改, 删除和新增三项, 独立核对也通过.
