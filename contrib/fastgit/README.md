# FastGit

FastGit 在 Windows x64 上为 Git for Windows 提供工作树和索引数据缓存. 日常使用选集成版, 直接运行 `git`. Git 自己解析参数, 检查文件, 生成输出并写入索引. 后台服务只提供数据, 不执行 Git 命令, 不保存命令的 stdout, stderr 或退出码.

| 版本 | 日常命令 | 管理命令 | 用途 |
| --- | --- | --- | --- |
| 集成版 | `git status` | `git fastgit stats` | 使用随包的 Git, 进程内客户端和缓存服务. |
| 独立版 | `fastgit status` | `fastgit self doctor` | 向 PATH 中的 `git.exe` 转发普通命令, 也可做本地诊断. 搭配官方 Git 时没有 FastGit 缓存. |

## 快速开始

集成版包含 Git for Windows, 无需另装 Git 或 .NET 运行时. 新装和升级使用同一个[安装包](https://github.com/jiangxiaoxu/FastGit/releases/latest). 如果安装向导提供 [Hot update](PORTABLE.md#hot-update), 可保留设置并让正在运行的 Git 命令继续执行. 安装完成后打开新终端. 安装选项和 [Git LFS 的 ReFS 优化](PORTABLE.md#git-lfs-on-refs)见[发行版手册](PORTABLE.md).

热更新成功后, 安装程序只请求当前安装目录对应的旧版 FastGit 服务正常退出. 各工作树按需启动新服务, 无需手动重启.

在目标工作树根目录运行以下命令. 如果有多个 Git, 先确认 `git --version` 显示 FastGit 标记. 从其他目录调用时, 在 `git` 后加 `-C D:\Repos\Example`.

```powershell
git --version
git fastgit version
git --no-optional-locks status -sb
git fastgit stats --full --json
```

首次可缓存的查询会按需启动服务并填充数据. 再次查询时, Git 复用仍然有效的记录. 无需执行 `start` 或预先生成快照. `git status` 显示工作树变化, `git fastgit status` 是 `git fastgit stats` 的别名.

## Git 能复用哪些数据

| 数据 | 示例 | 复用条件 |
| --- | --- | --- |
| 已跟踪文件 | `git status`, `git diff`, `git ls-files -md` | Git 可跳过已核实普通文件的重复 stat 检查. 需要复查时, 在支持的 Windows 系统上可按相对路径一次取得文件属性和文件 ID. 时间戳存在歧义的条目仍需核验. |
| 目录记录 | `git status -uall`, `git ls-files --others --exclude-standard` | Git 按路径范围和忽略规则等条件复用自己遍历得到的结构化记录. 局部变化时可复用未受影响的子树. |
| 索引条目 | `git ls-files --stage`, `git show :README.md` | Git 可用前者建立索引缓存. 后者可从已有缓存查找单个路径的 mode 和对象 ID, 对象内容由 Git 读取. |

`-uno` 跳过未跟踪文件, `-unormal` 可折叠新目录, `-uall` 列出其中的文件. 即使切换长短格式或使用 `--porcelain=v2 -z`, Git 每次都按当前参数生成结果. `-z` 输出以 NUL 分隔, 脚本应按二进制读取.

启用 `core.fscache` 并关闭 `core.fsmonitor` 时, FastGit 可直接用 Git 的并行索引预加载填充服务缓存. 这适用于查询整棵工作树, 显示未跟踪文件且不列出忽略项的 `status`. Git 遍历目录时沿用预加载的 FSCache, 启用 `core.untrackedCache` 时还可复用索引中有效的未跟踪缓存 (UNTR). 监控中断时, 服务拒收失效的记录, Git 不为填充缓存重复扫描.

无锁 `status` 还可借用可写查询留下的完整有效记录, 切换到 `-uall` 时按需展开折叠目录.

每个工作树有独立的服务. 即使 linked worktree 和主仓位于不同卷, FastGit 也能用工作树所在卷的 USN 日志和文件 ID 复用已跟踪文件的 stat 信息. 服务单独监控外置索引目录, 按 Git 实际打开的索引核对版本.

缺少 USN 时, NTFS 目录记录最多复用 30 秒, ReFS 只复用索引数据. 监控有缺口, 使用替代索引, 数据不匹配或服务不可用时, Git 在本次调用中自行检查所需数据. 详见[工作树缓存](PORTABLE.md#worktree-cache).

## 怎样确认缓存命中

排查缓存失效时, 先在工作树根目录用 `git fastgit report --json` 查看原因分布, 再用 `git fastgit logs --jsonl --limit 50` 查看最近的失效批次 (`invalidate`), 回填拒绝 (`reject`) 和回退 (`bypass`). 默认的[活动日志](PORTABLE.md#activity-logs)按工作树保存为 JSONL, 省略路径和命令行. 服务在后台写入, 队列满时丢弃日志. 普通快速命中不会记录, 日志为空也可能命中.

在 FastGit 源码根目录, 可按目的选用两种离线检查. 都不需要构建或重放 Git 命令.

- `just audit-activity <活动日志路径>` 按版本统计监控缺口, 撤销的缓存项和下一代的慢回填. 用 `git fastgit logs --path` 可找到当前工作树的日志. [统计口径](BUILD.md#inspecting-cache-reuse)中的相邻事件只能用于定位, 不能直接推算全扫次数.
- `just audit-trace <Trace2路径>` 审计同一构建已有的 Git Trace2 EVENT JSONL, 确认单次命令的复用情况.

没有现成记录时, 只跟踪原本要做的操作. 下面以集成版 Git 查询目标工作树为例. 确保临时目录在工作树外, 每次用新文件. 不要全局开启跟踪, 也不要重放写操作. 原始日志可能含路径和命令参数, 请勿公开.

```powershell
$repo = 'D:\Repos\Example'
$trace = Join-Path $env:TEMP "fastgit-$([guid]::NewGuid()).jsonl"
$eventPath = $env:GIT_TRACE2_EVENT
$nesting = $env:GIT_TRACE2_EVENT_NESTING
try {
    $env:GIT_TRACE2_EVENT = $trace
    $env:GIT_TRACE2_EVENT_NESTING = '8'
    git -C $repo --no-optional-locks status -sb
} finally {
    $env:GIT_TRACE2_EVENT = $eventPath
    $env:GIT_TRACE2_EVENT_NESTING = $nesting
}
just audit-trace $trace
```

审计退出码 `0` 表示完整记录中未发现违反[审计规则](BUILD.md#inspecting-cache-reuse)的情况, `1` 表示发现明确矛盾, `2` 表示证据不足或日志格式有误. Git 命令自身的非零退出码单独统计. 判断复用情况要看 `TrackedHits`, `DirectoryHits` 和 `DirectoryReused`. 审计通过不能证明输出正确.

`git fastgit stats --full --json` 显示当前服务的累计计数. 比较同一工作树的计数时先确认 `pid` 未变. `clientVersion` 和 `daemonVersion` 分别是客户端和服务版本. 服务未运行时 `running` 为 `false`, `daemonVersion` 为 `null`. 查看统计不会启动或重启服务, 也不会延长缓存驻留时间.

- `trackedHits`, `directoryHits`, `indexHits` 分别统计三类数据的命中请求. 一次命令可能请求多类数据. `directoryRefreshes` 统计命中目录记录时仍有路径待复查的次数.
- `cleanEntries` 和 `directoryViews` 表示当前保留的已核实条目数和目录视图数. `trackedPublishes` 和 `directoryPublishes` 统计服务接受的更新次数, `rejectedPublishes` 统计拒绝次数.
- `watching` 和 `journal` 显示目录监控和 USN 是否生效. `matchedWriteParents` 统计批量修改时通过通知和文件 ID 核对而省去的父目录查询. 命中减少时可检查 `overflows`, `lastGap`, `lastGapPhase` 和 `lastInvalidation`.
- `deferredProbes` 统计因短时 USN 检查超时而暂缓的单对象查询或写入提示请求. Git 立即自行核对, 服务保留原游标, 等下次完整读取时核验全部变化. 监控确实中断时仍会丢弃缓存.

在 Trace2 的同一 `sid` 下, `tracked/hits` 和 `tracked/checked` 分别统计直接复用和需检查的已跟踪条目. `tracked/workers` 表示预加载线程数, 上限为物理核心数. `tracked/fscache` 统计 Git 原生预加载的 `lstat` 次数. `directory/preload_fscache=1` 表示目录查询获准沿用预加载结果, `directory/preload_local=1` 表示仅供本次 Git 使用. `directory/untracked_nodes` 统计直接复用的 UNTR 节点. 其他字段见 [Trace2 说明](PORTABLE.md#trace-a-git-command).

## 写入与锁

- 只读检查工作树时使用 `git --no-optional-locks status`. 普通 `git status` 会尝试获取可选锁以刷新索引, 锁忙时可跳过写回. `git diff` 也可能按 `diff.autoRefreshIndex` 刷新索引.
- `git update-index --refresh` 是显式写操作, `--no-optional-locks` 也不会禁止它写入. 只想刷新元数据时不要在后面追加文件名, Git 会把后续路径作为索引更新操作处理.
- 集成版会为部分索引写操作协调锁等待. 普通 `add`, `stage`, `rm` 和 `mv` 在首次尝试独占创建锁时排队. 设置 `FASTGIT_LOCK_TIMEOUT_MS` 为正整数可限制等待毫秒数, 超时返回 75. 设为 0 使用 Git 原有锁行为. 写命令不会重放.
- `git fastgit lock status` 只探测锁. `git fastgit lock wait` 可等待或在确认锁已遗留后将其保留为 `index.fastgit-stale-*.bak`. 备份是尚未发布的候选文件, 不能直接用作索引. 适用范围和恢复条件见[索引锁](PORTABLE.md#index-locks).

## 服务与诊断

`git fastgit --help` 列出所有管理命令. 与工作树相关的管理命令请在工作树根目录执行, 或使用 `git -C <根目录> fastgit ...`.

| `git fastgit` 后的参数 | 用途 |
| --- | --- |
| `start`, `restart`, `stop` | 启动, 重启或停止服务. `start` 不扫描工作树, `stop` 不会启动服务. |
| `doctor --json` | 核查工作树和索引路径, 查看服务状态. 此命令可能启动服务. |
| `logs --path`, `logs --jsonl`, `logs --json` | 查看[活动日志](PORTABLE.md#activity-logs)路径, 逐行读取最近 20 条事件或以 JSON 数组读取. |
| `report --json` | 汇总最近 1000 条事件. `report` 和 `logs` 读取时均可用 `--limit N` 选择 1 到 1000 条, 服务停止后仍可用. |
| `cache invalidate`, `cache rebuild` | 清空内存缓存. `rebuild` 还会运行一次只读 Git 状态查询. |
| `snapshot` | 当场执行只读 `git status --porcelain=v2 -z` 并输出原始字节. |
| `index inspect --json`, `index plan` | 查看索引格式和扩展, 或用 `git diff-files` 列出可能变化的条目. 两者均不写索引. |
| `index verify` | 将索引条目与 `git ls-files --stage -z` 逐项核对. |
| `verify --full` | 核对索引和状态, 包括所有未跟踪文件. 大型仓库中可能耗时较长. |
| `check -- "path/to/file.txt"` | 比较单个文件的索引条目, Windows 直接打开和目录枚举结果, 以及不同缓存设置下的 Git 状态. 有分歧时退出 1. |

`verify` 按默认未跟踪模式对照磁盘, `verify --full` 使用 `-uall`. 磁盘对照绕过 FastGit, 同时关闭 `core.fsmonitor`, `core.untrackedCache` 和 `core.fscache`. 状态与磁盘对照不符时返回非零码. 集成版的 `--full` 还会单独运行保留当前 Git 配置且绕过 FastGit 的对照. 仅这份对照不一致时打印警告. 通过硬链接别名写入后怀疑 `core.fscache` 信息过期时, 可先用 `check` 核对单个文件.

默认空闲 30 分钟后释放缓存和监控, 保留服务进程. 索引超过 4096 项时默认保留 2 小时. 服务启动前可用 `FASTGIT_IDLE_TIMEOUT_MS` 指定毫秒数, 0 表示禁用空闲释放. 工作树被移动, 删除或替换时服务会自行退出.

支持混合架构的 CPU 可设置 `FASTGIT_AFFINITY=efficiency` 让 Git 和新服务使用能效核. 独立版也可将该限制传给子进程. 修改后用 `git fastgit restart` 重启已有服务. 优先级, 继承和回退行为见[CPU 调度](PORTABLE.md#cpu-scheduling).

## 独立版

`fastgit.exe` 需要 Windows x64 和 PATH 中的 Git for Windows. 使用 Git LFS 的仓库还需 Git LFS. 除 `self` 管理命令和 `help self` 外, 独立版将原参数交给 Git, 继承工作目录, 环境和标准流, 返回 Git 的退出码. `fastgit --version` 显示 Git 版本, `fastgit self version` 显示独立版版本.

```powershell
fastgit --no-optional-locks status -sb
fastgit self --help
fastgit self doctor
fastgit self index inspect --json
```

搭配官方 Git 时, `self stats` 显示服务已停止, `self start` 无法启用缓存. 当 PATH 中选中的是集成版 Git 时, 可用 `fastgit self stats` 等命令管理该版本的服务.

从源码构建独立版需要 .NET 10 SDK, PowerShell 7.2+ 和 just. NativeAOT 发布另需 Visual Studio C++ 桌面开发工具和 Windows SDK. 从 Git 源码根目录进入 `contrib/fastgit` 后使用该目录的 justfile.

```powershell
Set-Location contrib/fastgit
just install
```

`just install` 将独立版安装到 `%LOCALAPPDATA%\FastGit\bin\fastgit.exe` 并将目录加入用户 PATH. 新终端中生效, 不更改 Git 配置, 不替换 git.exe, 不注册开机服务. 也可运行 `just publish` 后直接使用 `artifacts\publish\fastgit.exe`. `just uninstall` 仅移除脚本管理的程序及它加入的用户 PATH 项.

## 集成版构建与验收

在 Git 源码根目录按改动范围选用[验收命令](BUILD.md#validation). 同一构建已通过的项目无需重复. 只改文档或版本号时跳过测试. 重新打包后核对来源提交, 版本和 SHA-256. 实际升级后用安装目录的 `cmd\git.exe --version` 核对版本.

- 缓存改动先[审计已有日志](#怎样确认缓存命中), 按数据类型核对复用, 失效和发布. 行为边界用小型临时仓与同版本官方 Git 做差分.
- `just test` 运行托管单测, 默认仅排除 `Category=Slow`. 指定 .NET 筛选条件会替换默认条件. `just test 'Category=Slow'` 单独检查批量重命名引发的监控溢出. `just test unit` 运行全部托管单测.
- 日常用 `just test-cli` 检查独立版. `just test-publish` 还需发布 NativeAOT 可执行文件. 两者默认跑 `smoke`, 抽查命令转发和 `self` 管理命令. 需要更广的对照时指定 `Integration`. 一次选多组只构建一次, 最多用两个独立的 `pwsh` 进程并行执行, 如 `just test-cli Formats,Listings`.
- `just package` 在 `artifacts/dist/<版本>/` 生成一个安装包并输出 SHA-256. `just test-portable` 默认对同次构建的本地运行目录做冒烟测试. 用 `just test-portable list` 查看分组和脚本, 如 `just test-portable status,watch` 或 `just test-portable WarmStatus`.

需要完整回归时显式传 `all`. `just test all` 包括全部托管单测和开发版 CLI 全套对照. 手动触发的 CI 保留完整覆盖.

性能测试也从根目录按需执行.

```powershell
just benchmark-edit 30 2000
just benchmark-refresh 30 20000
just benchmark D:\Repos\Example 30
```

`benchmark-edit` 和 `benchmark-refresh` 在临时仓库测量编辑后查询和显式索引刷新. `benchmark` 对指定工作树执行只读查询, 比较集成版与同版本官方 Git 的 stdout, stderr, 退出码和索引前后摘要, 并在计时前后以关闭缓存的 Git 核对状态. 结果不一致时不计算加速比. 报告保存在 `contrib/fastgit/artifacts/`. 详见[本机验证记录](docs/Validation.md).
