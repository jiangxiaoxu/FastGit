# FastGit

FastGit 在 Windows x64 上缓存已核实的工作树和索引数据. Git 按本次命令的参数检查文件, 生成输出并写入索引. 没有可复用的数据时, 当前 Git 继续执行.

[下载集成版](https://github.com/jiangxiaoxu/FastGit/releases/latest) · [安装与更新](PORTABLE.md) · [排查慢命令](#怎样确认缓存命中) · [开发指南](docs/Architecture.md) · [历史反例](docs/validation/README.md#从反例查起)

| 版本 | 日常命令 | 管理命令 | 使用场景 |
| --- | --- | --- | --- |
| 集成版 | `git status` | `git fastgit stats` | 日常使用. 随包的 Git 通过进程内客户端访问工作树服务. |
| [独立版](#独立版) | `fastgit status` | `fastgit self doctor` | 转发给 PATH 中的 Git, 也可做本地诊断. 搭配官方 Git 时没有 FastGit 缓存. |

## 快速开始

集成版包含 Git for Windows 和可选的 Git LFS, 无需另装 Git 或 .NET 运行时. 新装和升级用同一个安装包.

- 首次安装、从官方 Git 切换或更换 Git for Windows 基线时, 先结束正在运行的 Git 命令, 再用[完整安装](PORTABLE.md#full-setup).
- 同一基线的已注册集成版可在向导提供时选[热更新](PORTABLE.md#hot-update). 已有命令可继续执行, 新命令等更新成功后再启动.

安装后打开新的 PowerShell 窗口, 用 `git --version` 确认版本中有 `(FastGit <版本>)`. 如果没有, 用 `Get-Command git -All` 检查命令来源. 在安装目录中可直接运行 `.\cmd\git.exe --version`, 编辑器也可指定这个程序. 离线手册在安装目录的 `usr\share\fastgit\README.md`.

确认终端选中集成版后, 在目标工作树根目录运行以下命令. 从其他目录调用时, 在 `git` 后加 `-C D:\Repos\Example`.

```powershell
git --no-optional-locks status -sb -unormal
git fastgit stats --wait --full --json
```

首次查询或监控出现缺口时, Git 可在服务启动期间检查文件. 命令退出后, 后台 Git 可补查其余文件. `stats` 本身不启动服务, `--wait` 只等当前重建结束. 再次使用 Git 后, [对比同一服务的计数](#怎样确认缓存命中)即可. 日常查看工作树改动用 `git status`, `git fastgit status` 是 `git fastgit stats` 的别名.

ReFS 默认按当前账户权限读取卷日志. 如需核对延迟删除的旧索引文件名, 先阅读[只读 USN 助手的安装、个人授权与移除步骤](PORTABLE.md#optional-refs-usn-helper). 触发授权的 Git 命令无需等待 UAC.

## Git 能复用哪些数据

| 数据 | 常见命令 | 复用范围 |
| --- | --- | --- |
| 已跟踪文件 | `git status`, `git diff`, `git ls-files -md` | 跳过已核实普通文件的重复属性检查. 时间戳有歧义时继续核验. |
| 目录记录 | `git status -uall`, `git ls-files --others --exclude-standard` | 在路径范围和忽略规则允许时复用目录遍历结果. 独立的目录列表只提供名称和类型. |
| 索引条目 | `git ls-files --stage`, `git show :README.md` | 前者可预热索引, 后者可查找文件模式和对象 ID. 对象内容仍由 Git 读取. |

- 只看跟踪文件用 `status -uno`. 展示新目录用 `-unormal`, 展开其中的文件用 `-uall`. 脚本读取 `--porcelain=v1 -z` 输出时按 NUL 分隔原始字节.
- 一次指定多个确切路径时, 如 `git --literal-pathspecs diff-files --name-only -- Source/a.txt Source/b.txt`, 预加载和比较可以共用匹配结果. 使用通配符时不要加 `--literal-pathspecs`.
- 重建期间, 并发查询可以借用刚核实且尚未检查的条目. 后台扫描中止时已核实的结果仍有机会保留. 根目录身份变化或监控中断时需要重新核验. 详见[工作树缓存](PORTABLE.md#worktree-cache).
- 已跟踪文件的命中不代表目录也已就绪. 普通只读 `status` 可能需要并行预取目录, 也可能沿用 Git 预加载的目录或未跟踪缓存 (UNTR). [原生读取策略](docs/Native.md)说明了借用、失效和回退条件.

## ReFS 普通文件复制

同一 ReFS 卷上, Git 把至少 64 KiB 的普通文件复制到新文件时, 可以先共享数据块, 写入时再分配空间. 本地克隆仍优先使用硬链接. 如需独立文件可用 `git clone --no-hardlinks D:\Repos\Source D:\Repos\Copy`. 同卷副本仍依赖同一存储设备.

跨卷、源文件仍有写入者或系统不支持时, Git 正常复制. `FASTGIT_COW=0` 关闭[普通文件块克隆](PORTABLE.md#ordinary-file-copies-on-refs). [Git LFS](PORTABLE.md#git-lfs-on-refs) 单独使用 `FASTGIT_LFS_COW`.

## 怎样确认缓存命中

在工作树根目录按问题选择命令. 快速命中通常不写日志, 缺失的字段不能按零计算. 比较耗时时保持版本、命令、显示模式和路径范围一致.

| 想确认什么 | 如何查看 |
| --- | --- |
| 多次查询是否复用 | 在原定操作前后比较 [`git fastgit stats --full --json`](PORTABLE.md#read-the-counters). 确认两次 `running` 均为真且 `pid` 和 `startedAt` 一致. `trackedHits` 和 `directoryHits` 统计命中请求数, 一次命令可以发起多个请求. |
| 编辑器和终端是否共用服务 | 在两边的工作树根目录查看 [`git fastgit stats --full --json`](PORTABLE.md#manage-the-service). `clientSessionId` 是调用进程的 Windows 会话, `sessionId` 是服务会话, 两者可以不同. 比较服务的 `pid` 和 `startedAt`. |
| 单条命令慢在哪里 | 用 `git fastgit report --json` 比较前台预加载、目录预取和遍历耗时. 在 `git fastgit logs --jsonl` 的前台记录中, `trackedHits` 和 `trackedChecked` 分别是复用和实查的条目数. `trackedLateHits` 已计入前者. |
| 为什么重复重建 | 用工作树、服务 PID 和 [`rebuildId`](PORTABLE.md#follow-a-rebuild) 关联缺口、回填和重建结果. 在 `stats --full --json` 中看 `lastGap`、`lastGapDetail`、`lastBoundaryDetail` 及 `lastInvalidation`. 仅有入队记录不能证明服务崩溃. |
| 哪些目录需要重读 | 在 [`foregroundDirectories`](docs/Diagnostics.md#inspect-directory-queries) 中检查回退原因和 `listingsReused`. 同一目录可能反复打开, 访问次数不能直接折算为磁盘读取量. |
| 某个文件为何没显示 | 新文件先用 `git check-ignore -v -- <路径>` 查忽略规则. 已跟踪文件用 [`git fastgit check -- <路径>`](PORTABLE.md#check-a-worktree) 对比索引、文件属性和不同缓存设置下的状态. |

VS Code 打开工作区时, 多次 `rev-parse --show-toplevel` 通常在查找仓库. 如果工作区只需识别根仓库, 可将工作区的 `git.repositoryScanMaxDepth` 设为 `0`, 跳过子目录扫描. 这不会缩小 `status -z -uall` 的查询范围. [对照日志时](docs/Diagnostics.md#editor-queries)要把仓库发现和并行执行的状态查询分开计时.

有现成日志时, 从 **FastGit 源码根目录**[离线核对](docs/Diagnostics.md#inspecting-cache-reuse). `just audit-activity <活动日志路径>` 汇总单个文件中的样本, 用 `git fastgit logs --path` 在目标工作树定位当前分段. `just audit-trace <Trace2路径>` 检查 Git 的 Trace2 EVENT 记录.

缺少 Trace2 时, 只跟踪下一次原定操作. 下面以只读查询为例, 将 `$repo` 换成目标工作树, 确保临时文件放在工作树外. 不重放写命令. 原始日志可能含路径和参数, 请勿公开.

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

`just audit-trace` 退出码 0 表示已观测的记录通过检查, 1 表示发现矛盾, 2 表示证据不足或格式有误. Git 的退出码单独统计. 核对实际结果请看[差分验证](docs/Testing.md#choosing-cache-regression-cases).

## 写入与锁

- 只读检查工作树时使用 `git --no-optional-locks status`. 普通 `git status` 会尝试获取可选锁以刷新索引, 锁忙时可跳过写回. `git diff` 也可能按 `diff.autoRefreshIndex` 刷新索引.
- `git update-index --refresh` 是显式写操作, `--no-optional-locks` 也不会禁止它写入. 只想刷新元数据时不要在后面追加文件名, Git 会把后续路径作为索引更新操作处理.
- 普通 `git add`、`git mv` 等命令在首次尝试独占创建同一默认索引锁时排队. 设置 `FASTGIT_LOCK_TIMEOUT_MS` 为正整数可限制等待毫秒数, 超时返回 75. 设为 0 时普通命令使用 Git 原有锁行为. 写命令不会重放.
- `git fastgit lock status` 只探测锁. `git fastgit lock wait` 可等待或在确认锁已遗留后将其保留为 `index.fastgit-stale-*.bak`. 备份是尚未发布的候选文件, 不能直接用作索引. 适用范围和恢复条件见[索引锁](PORTABLE.md#index-locks).

## 服务与诊断

`git fastgit --help` 列出所有管理命令. 与工作树相关的管理命令请在工作树根目录执行, 或使用 `git -C <根目录> fastgit ...`.

| `git fastgit` 后的参数 | 用途 |
| --- | --- |
| `start`, `restart`, `stop` | 启动, 重启或停止服务. `start` 不扫描工作树, `stop` 不会启动服务. |
| `doctor --json` | 核查工作树和索引路径, 查看服务状态. 此命令可能启动服务. |
| `logs --path`, `logs --jsonl`, `logs --json` | 查看[活动日志](PORTABLE.md#activity-logs)路径, 逐行读取最近 20 条事件或以 JSON 数组读取. |
| `report --json` | 汇总最近 1000 条事件. `report` 和 `logs` 读取时均可用 `--limit N` 选择 1 到 1000 条, 服务停止后仍可用. |
| `cache invalidate`, `cache rebuild` | 均可启动服务, 取消当前重建并清空缓存. `rebuild` 还会按仓库设置排队重建. 成功入队后用 `stats --wait --full` 查看结果. |
| `snapshot` | 当场执行只读 `git status --porcelain=v2 -z` 并输出原始字节. |
| `index inspect --json`, `index plan` | 查看索引格式和扩展, 或用 `git diff-files` 列出可能变化的条目. 两者均不写索引. |
| `index verify` | 将索引条目与 `git ls-files --stage -z` 逐项核对. |
| `verify --full` | 核对索引和状态, 包括所有未跟踪文件. 大仓库中可能耗时较长. 若只有按原配置运行的 Git 与磁盘检查不一致, 会警告但仍退出 0. |
| `check -- "path/to/file.txt"` | [核对单个文件](PORTABLE.md#check-a-worktree), 有分歧时退出 1. |

服务通常会保留缓存和监控. [临时小仓](PORTABLE.md#manage-the-service)满足条件后可在空闲 5 分钟时退出. 查看统计不会启动或重启服务. 若后台进程仍占用即将移动的工作树, 可运行 `git fastgit stop` 后重试.

显式设置 `FASTGIT_IDLE_TIMEOUT_MS` 会禁用临时小仓的自动退出. 设为正数时, 空闲达到指定毫秒数只释放缓存和监控, 服务继续运行. 统计中的 `eviction disabled` 只表示定时释放已禁用.

支持混合架构的 CPU 可用 `FASTGIT_AFFINITY=efficiency` 选择能效核. 调整环境变量后, 用 `git fastgit restart` 重启已有服务. 详见[调度设置](PORTABLE.md#cpu-scheduling).

## 独立版

`fastgit.exe` 需要 Windows x64 和 PATH 中的 Git for Windows. 使用 Git LFS 的仓库还需 Git LFS. 除 `self` 管理命令和 `help self` 外, 独立版将原参数交给 PATH 中找到的第一个 `git.exe`, 继承工作目录、环境和标准流, 返回 Git 的退出码. 将下面的 `$repo` 换成目标工作树根目录.

```powershell
$repo = 'D:\Repos\Example'
fastgit --version       # 实际执行命令的 Git
fastgit self version    # 独立版
fastgit -C $repo --no-optional-locks status -sb
fastgit -C $repo self doctor
fastgit -C $repo self index inspect --json
```

搭配官方 Git 时, `self stats` 显示服务已停止, `self start` 无法启用缓存. 当 PATH 中选中的是集成版 Git 时, 可用 `fastgit self stats` 等命令管理该版本的服务.

`just install` 会先执行 NativeAOT 发布, 需要[完整的构建工具](BUILD.md#build). 从 Git 源码根目录进入 `contrib/fastgit` 后使用该目录的 [justfile](justfile).

```powershell
Set-Location contrib/fastgit
just install
```

`just install` 将独立版安装到 `%LOCALAPPDATA%\FastGit\bin\fastgit.exe` 并将目录加入用户 PATH. 新终端中生效, 不更改 Git 配置, 不替换 git.exe, 不注册开机服务. 也可运行 `just publish` 后直接使用 `artifacts\publish\fastgit.exe`. `just uninstall` 仅移除脚本管理的程序及它加入的用户 PATH 项.

## 集成版构建与验收

从 Git 源码根目录运行 `just package`, 在 `artifacts/dist/<版本>/` 生成一个安装包并输出 SHA-256. 日常开发按修改范围选择增量构建和测试.

| 任务 | 入口 |
| --- | --- |
| 构建、打包和发布 | [工作区 SDK](BUILD.md#workspace-git-sdk) · [热更新包](BUILD.md#hot-update-packaging) · [发布流程](BUILD.md#github-release) |
| 定位代码 | [职责和调用入口](docs/Architecture.md#integration-points) · [缓存与重建](docs/Cache.md) · [原生 Git](docs/Native.md) · [文件系统监控](docs/Monitoring.md) · [LFS 与块克隆](docs/LFS.md) |
| 选回归用例 | [测试指南](docs/Testing.md) · [缓存反例](docs/Testing.md#choosing-cache-regression-cases) · [基准测试](docs/Testing.md#benchmarks) |
| 维护文档 | [离线检查链接](BUILD.md#checking-documentation) · [验证记录和撤回方案](docs/validation/README.md) |
