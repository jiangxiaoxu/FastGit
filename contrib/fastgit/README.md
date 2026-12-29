# FastGit

FastGit 在 Windows x64 上为 Git for Windows 提供工作树和索引数据缓存. 日常使用选集成版, 直接运行 `git`. Git 自己解析参数, 检查文件, 生成输出并写入索引. 后台服务可启动随包 Git 的只读进程重建缓存, 不重放用户命令, 不保存命令的 stdout, stderr 或退出码.

| 版本 | 日常命令 | 管理命令 | 用途 |
| --- | --- | --- | --- |
| 集成版 | `git status` | `git fastgit stats` | 使用随包的 Git, 进程内客户端和缓存服务. |
| 独立版 | `fastgit status` | `fastgit self doctor` | 向 PATH 中的 `git.exe` 转发普通命令, 也可做本地诊断. 搭配官方 Git 时没有 FastGit 缓存. |

## 快速开始

集成版包含 Git for Windows, 无需另装 Git 或 .NET 运行时. 新装和升级使用同一个[安装包](https://github.com/jiangxiaoxu/FastGit/releases/latest). 如果安装向导提供 [Hot update](PORTABLE.md#hot-update), 可保留设置并让正在运行的 Git 命令继续执行. 安装完成后打开新终端. 安装选项和 [Git LFS 的 ReFS 优化](PORTABLE.md#git-lfs-on-refs)见[发行版手册](PORTABLE.md).

热更新成功后, 安装程序只请求当前安装目录对应的旧版 FastGit 服务正常退出. 各工作树按需启动新服务, 无需手动重启.

默认按当前账户的权限读取 ReFS 变更日志, 不为此申请提权. 如需核对延迟删除的旧索引文件名, 管理员可在已为所有用户安装 FastGit 的电脑上用同一安装包运行 `/HOTUPDATE /FASTGITUSN`. 各用户还需在自己的登录会话中启用[只读 USN 助手](PORTABLE.md#optional-refs-usn-helper). 触发授权的 Git 命令继续自行检查, 不等 UAC. 卸载前先停用个人选项, 再由管理员单独运行安装包的 `/REMOVEFASTGITUSN`.

在目标工作树根目录运行以下命令. 如果有多个 Git, 先确认 `git --version` 显示 FastGit 标记. 从其他目录调用时, 在 `git` 后加 `-C D:\Repos\Example`.

```powershell
git --version
git fastgit version
git --no-optional-locks status -sb
git fastgit stats --wait --full --json
```

首次查询已跟踪文件或发现监控缺口时, 服务可能启动重建. 每个工作树同一时间最多有一个重建任务. Git 在服务启动时就能检查文件. 触发命令退出后, 后台 Git 读取当前索引, 补查其余文件.

重建期间, 并发的全树查询即使开始时没有命中, 也可在并行预加载中借用后来核实的条目. 服务分别记录每条查询的监控起点, 只接收此后独立核实的单链接文件, 并排除期间受变化影响的条目. 借用跟踪项需要工作树和索引同卷、索引版本和文件检查规则一致、USN 日志连续. Git 只对尚未检查的文件借用结果, 其余自行检查, 无需等其他进程完成.

逐名检查时, 后加入的查询可从每段的另一端开始, 与触发命令分批交换结果. 使用 FSCache 时, Git 保留原有线程数. 后加入且初始未命中的全树查询也可从另一端检查, 遇到目录拼写可能冲突的区段则沿用原顺序. 这类查询只借用结果, 不额外逐名核验. 触发命令可让空闲线程核实其他线程已查过的文件, 供并发查询使用.

如果检查期间索引被替换, 服务会核对新索引. 在同卷且监控连续时, 仍有效的回填可按原索引核验, 只有持久字段一致的跟踪项可以迁移. 如果路径位置没变, 后台进程还可继续核实未变的条目. 后台扫描失败或被取消时, 服务会撤销未完成的提交, 复查工作树根目录、监控记录和索引. 根目录身份变化或监控中断时仍要重新建立缓存.

首次只读索引的 `git ls-files --stage` 也可把预热交给后台. 服务自行读取并核实索引, 不启动工作树扫描. 需要调用者路径参数或忽略规则的目录记录, 由实际查询时的 Git 按需提供.

示例中的 `--wait` 用于等当前重建结束后查看统计. 日常使用可省略. `git status` 显示工作树变化, `git fastgit status` 是 `git fastgit stats` 的别名.

## Git 能复用哪些数据

| 数据 | 示例 | 复用条件 |
| --- | --- | --- |
| 已跟踪文件 | `git status`, `git diff`, `git ls-files -md` | Git 可跳过已核实普通文件的重复 stat 检查. 需要复查时, 在支持的 Windows 系统上可按相对路径一次取得文件属性和文件 ID. 时间戳存在歧义的条目仍需核验. |
| 目录记录 | `git status -uall`, `git ls-files --others --exclude-standard` | Git 按路径范围和忽略规则等条件复用自己遍历得到的结构化记录. 局部变化时可复用未受影响的子树. |
| 索引条目 | `git ls-files --stage`, `git show :README.md` | Git 可用前者建立索引缓存. 后者可从已有缓存查找单个路径的 mode 和对象 ID, 对象内容由 Git 读取. |

`-uno` 跳过未跟踪文件, `-unormal` 可折叠新目录, `-uall` 列出其中的文件. `git status --porcelain=v1 -z --untracked-files=all --no-renames` 可以分别复用已跟踪文件和目录记录. Git 每次都按当前参数决定是否检测重命名并生成输出. `-z` 输出以 NUL 分隔, 脚本应按二进制读取.

一次检查许多确切路径时, 可用 `git --literal-pathspecs diff-files --name-only -- Source/a.txt Source/b.txt`. 在同一份完整索引上, 预加载和差异比较可以共用本次匹配的索引位置, 即使没有可借用的文件检查结果也适用. 路径匹配只决定检查范围, 不能证明文件未变. 需要通配符时仍按原方式传参.

查询整棵工作树、显示未跟踪文件且不列出忽略项的 `status` 还能让后台进程准备目录记录. 启用 `core.fscache` 和并行预加载并关闭 `core.fsmonitor` 时, 后台进程可在遍历目录时沿用自己的 FSCache, 也可复用索引中有效的未跟踪缓存 (UNTR). 服务重新核对索引和监控记录后, 后续命令才能复用相符的数据.

在 ReFS 上, 若自动重建 `status -uall` 的目录记录时大量命中 UNTR, 后台 Git 还可保留预加载时实际读过的完整目录列表. 后续查询换用其他路径或显示模式时, 可复查后借用这些列表. 对已与本次索引逐名核实的普通文件, 遍历时可省去重复查表. 服务不会从 UNTR 推断未读到的文件名.

无锁 `status` 还可借用可写查询留下的完整有效记录, 切换到 `-uall` 时按需展开折叠目录. 重复查询同一组路径时, 即使使用 `:(icase)` 或 `:(exclude)`, `status` 和 `ls-files --others --exclude-standard` 也可跳过上次已遍历且未受影响的子树.

`status --ignored=matching` 查询整棵工作树或重复使用同一组通配符时, Git 可以分别复用未跟踪项和忽略项. 首次查询或重建中没有可用目录视图时, 宽范围查询可并行预取目录. 在大仓中, 如果顶层目录 `Content` 的磁盘拼写与索引一致且覆盖过半索引项, `git --no-optional-locks status --ignored=matching -- Content` 也可预取或借用目录列表. Git 可复查监控后用已借用的完整列表确认磁盘上没有 `.gitignore`, 仍会查找索引中带 `skip-worktree` 标记的忽略规则.

显示模式或路径条件改变时, 宽范围查询仍可共享同一工作树中已核实的目录列表. 即使前一次 `status -uno` 只检查了跟踪文件, 并行检查时读过的列表也可能可用. 重建期间, 未使用 UNTR 的只读宽范围查询还可分批提交和借用预取的完整列表. 列表只含名称和类型, Git 按本次参数和忽略规则重新筛选. 它不能证明文件内容未变, 也不能替代索引写入核验.

普通的 `git --no-optional-locks status` 在重建中或拿不到目录视图时, 如果未使用 UNTR, 且 Git 预加载也没有读过这些目录, 可并行预取全树查询所需的目录列表. 预取和共享列表都可按预计读取的目录数细分监控范围. 同一顶层目录下, 持续写入一个子树时, Git 仍可使用监控确认未变的相邻子树的列表. 初次预取结束前失效的大批列表还可并行补取一次. 失去监控保护的目录由 Git 重新读取.

在 ReFS 上, 文件或目录的名称可能在最后一个读句柄关闭前就已消失, 此时目录通知仍可能没有到达. FastGit 只借用普通文件名均与当前索引精确相符的目录列表. 列表中还可有一个包含已跟踪文件的子目录, 借用前须按名确认它仍是同卷目录并复查监控. 无法确认卷类型时仅借用符合条件的普通文件列表. 其他目录由 Git 重新枚举. `prefetchRechecked` 和 `listingsRechecked` 分别记录因此拒用本地预取和共享列表的次数, 与监控失效分开统计.

每个工作树有独立的服务. 即使 linked worktree 和主仓位于不同卷, FastGit 也能用工作树所在卷的 USN 日志和文件 ID 复用已跟踪文件的 stat 信息. 服务单独监控外置索引目录, 按 Git 实际打开的索引核对版本.

在 ReFS 上, 一个仓库替换索引时, 旧文件可能等到最后一个读者退出才产生删除记录. 同卷服务可以交换索引文件和父目录的 ID, 各自打开文件核实, 并用连续的 USN 记录跟踪它. 即使创建记录已轮换, 核验通过的工作树仍可保留无关缓存.

服务还可在收到索引或锁文件通知后打开实际索引, 记录文件身份和取样前后的日志位置. 启用只读 USN 助手后, 若完整历史中仅有一个旧文件仍缺名称证据, 可在原有时限内读取一小段带文件名的日志复核. 两种方法都要核对新旧索引、父目录和期间的工作树变化. 通知本身不能证明删除的是索引. 仓内外硬链接同时变化时, 仍要核对所有相关名称、父目录和仍在写入的文件.

仓外文件经过多次改写, 甚至父目录先被删除时, 服务可沿文件和目录 ID 追溯到仍能核实的仓外祖先. 对同一批延迟终删的文件, 服务可沿用自己核实过的历史, 也可向前追查更早的卷日志. 在 ReFS 上, 新写入的文件移入临时目录后随即删除, 或移回原处并重置为 `Normal` 属性再删除时, 服务会核对两端父目录、文件和临时目录的完整历史及后续卷日志. 能确定变化都在仓外时可保留无关缓存, 都在仓内时可只撤销受影响的文件与子树. 无法确认别名、路径归属或日志连续性时仍会回退.

同一批记录中有多个目录改名、替换或删除时, 服务按文件 ID 追踪每次移动的两端和中间经过的父目录. 若其中一个父目录刚刚创建, 服务会确认它在首次使用前已完成创建和关闭, 再核对后续使用及删除记录. 能核实上一级目录始终未变时, 可按这个范围一起撤销现有缓存和在途填充. 顶层目录改名还要依次核对原名和新名的通知, 确认原名消失并重新打开目标目录.

目录删除与另一处硬链接变化同时发生时, 服务会核对链接文件的创建、写入、关闭和删除记录及仍存在的别名. 两组变化能独立核清时, 一起撤销受影响的子树和链接所在的父目录. 祖先移出后原名移回、额外链接来历不明或记录不全时仍可能完整重查.

普通 `ls-files` 查询反复用不到预取结果, 且当前命令的排除规则依然覆盖所有预测的顶层目录时, Git 可以轮换预取一部分目录, 其余按需读取. 排除规则不再覆盖这些目录时, 当次就会恢复全量预取.

同卷已有两个前台扫描并行时, 后来参与重建的逐名检查和已减量的预取可以少用一些线程. 其他前台文件核验和全量预取保留正常并行度. 后台重建单独分配线程, 也会给前台查询让行, 这可能延长后台恢复时间.

已有部分跟踪项命中时, 并行预加载可以根据剩余文件的分布和近期耗时选择逐名核验或 Git 的 FSCache 目录枚举. 枚举缺少链接数, 未独立核实的项只能供本次 Git 使用. 连续枚举后仍有大量待核实项时, 后续查询会尝试一次逐名核验.

重建结束后, 若已启用 FSCache 和 `core.ignoreCase`, 且全树查询仍需检查至少 16,384 项, Git 也可在并行预加载中向服务请求更新. 每轮预加载最多尝试刷新 8 次. 管道忙时跳过本次请求, Git 继续检查. 每次刷新都使用最新核验结果, 不累加历次命中. Trace2 的 `tracked/late_hits` 统计中途实际省掉的检查, 已计入 `tracked/hits`.

通过硬链接别名写入后, Git 的 FSCache 首次枚举可能仍看到旧属性. 若查询时发现监控缺口, 且同一批 USN 记录导致已核实的文件 ID 失效, 服务可提示触发重建的命令按原名补查同卷、同版索引中的对应文件. 补查提示只增加检查, 不计命中. 冷启动或直接跳过服务的查询没有这份提示.

缺少 USN 时, NTFS 目录记录最多复用 30 秒, ReFS 只复用索引数据. 监控有缺口, 使用替代索引, 数据不匹配或服务不可用时, Git 在本次调用中自行检查所需数据. 详见[工作树缓存](PORTABLE.md#worktree-cache).

## ReFS 普通文件复制

在同一 ReFS 卷上, Git 复制至少 64 KiB 的普通文件到新文件时, FastGit 可让两份独立文件先共享数据块. 改写其中一份时, ReFS 为修改的内容分配新的存储空间.

- 本地 `git clone` 仍优先使用硬链接. 需要独立文件时可用 `git clone --no-hardlinks D:\Repos\Source D:\Repos\Copy`. 要用块克隆, 两个路径须位于同一 ReFS 卷. 这种副本仍依赖同一存储设备.
- 读取本地 bundle 的临时副本、目录比较中的普通文件副本, 以及 `git stash apply --index` 或 `git stash pop --index` 重放暂存改动前的私有索引, 也可使用相同的复制路径. 普通索引改写、对象解压和工作树内容转换仍由 Git 处理.
- 跨卷、源文件仍有写入者或系统不支持时, Git 继续正常复制. `FASTGIT_COW=0` 可单独关闭普通文件块克隆. Git LFS 仍用 `FASTGIT_LFS_COW` 控制. 详见[使用指南](PORTABLE.md#ordinary-file-copies-on-refs).

## 怎样确认缓存命中

在工作树根目录运行 `git fastgit report`, 可直接查看最近 1000 条[活动日志](PORTABLE.md#activity-logs). 排查卡顿时, 在 `git fastgit report --json` 中选同一版本和命令的样本.

1. 在 `foreground` 中按触发原因比较重建前后的样本数、中位耗时和 P95. `rebuild in progress` 期间看 `trackedHits` 和 `trackedChecked`, 分别是复用和实查的条目数. `rebuild during command` 表示拿到票据后才遇到重建. 前台 `elapsedMs` 从原生 Git 入口计到退出回调, 包含 `cacheBegin` 和 `cachePublish`, 不含启动器、进入 Git 前的系统加载和末尾清理. 对至少 10 秒的样本, 用 `longDirectory` 查目录阶段占用过半的次数, 用 `longPreload` 查预加载调用量至少达到索引项数一半的次数. 两者交集为 `longBoth`. 用 `preload` 的实际计时核对开销.
2. 在 [`foregroundDirectories`](PORTABLE.md#inspect-directory-queries) 中比较相同显示模式和路径条件的查询. `directoryRestore` 和 `directoryFallback` 说明复用情况和回退原因. 局部刷新看 `directoriesVisited` 和 `directoriesReused`. 只访问少量目录却仍很慢时, 看 `directoryPrepare` 和 `directoryEncode`, 其中已包含 UNTR 核验和编码. 跨查询复用看 `listingsAvailable` 和 `listingsReused`. `listingsDetail` 说明是否继续使用独立监控的列表或再次预取. `prefetchStage` 区分预取期间首次失效是在读取、接收还是借用时. 对比 `prefetchInvalidated` 和 `prefetchScopes` 看多少监控范围有变化或失去保护. ReFS 有完整路径通知时仍可借用同组内无关的目录页, 用 `prefetchExpired` 和 `listingsExpired` 看实际拒借次数. 同一目录可能打开多次, 访问目录数不等于磁盘读取次数.
3. 在 `rebuilds.outcomes` 中看触发计划、退出码和重建结果. `handoffEntries` 统计触发命令最终交接时新增的条目. `foregroundVerified` 汇总触发命令提前提交和其他前台查询贡献的新增条目. `workerVerified` 统计后台新增条目. `firstVerified` 从入队计到首批已核实条目可借用. 条目可能再次失效, `completed` 只表示通过最终核验. 后台 `cache` 行的 `trackedSkipped` 统计省掉的直接查询, `trackedVerifySkipped` 只统计 FSCache 省掉的额外核验, Git 的 `lstat` 仍计入 `trackedChecked`. 后台耗时与前台可重叠. 用 `git fastgit logs --jsonl --limit 1000` 按同一工作树、版本、服务 PID 和 [`rebuildId`](PORTABLE.md#follow-a-rebuild) 关联监控缺口、回填和前台命令.
4. 重建频繁时, 在 [`monitoring`](PORTABLE.md#inspect-cache-events) 查看目录边界核验失败的步骤 `boundaryDetail` 和删除历史核验阶段 `deleteStage`. 遇到 `journal overrun`, 用同一条 `gap` 日志的 `usnFirst` 减去 `usnStart` 查看游标落后于现存日志的字节数. `usnCursorAgeMs` 是距初始化或上次完整核验成功的毫秒数. 汇总中的各项最大值可能来自不同事件.
5. 反复冷启动时, 查看 `rebuilds.queuedOnly` 和 `service` 中的 `earlierStartsWithoutStop`. 按 `serviceId` 配对启停. `serviceDetail=temporary idle` 表示临时小仓服务正常退出. 其他情况结合系统运行时间和 Windows 作业信息排查, 不能仅凭缺少停止记录判断进程崩溃. 检查 `sampleDrops`、`queueDrops` 和 `rebuilds.missingEnd`. 异步日志可能延迟或缺失, 也会省略普通快速命中、路径和命令参数, 不能据此推算整体命中率.

排查单条慢命令时, 用 `git fastgit logs --jsonl` 查看[前台样本](PORTABLE.md#follow-a-rebuild). `mainThreadCpuMs` 只计主线程 CPU 时间. `directoryOpenWarnings` 和 `directoryWarningMs` 分别记录打开目录失败时的警告次数和发出警告的耗时. `trackedLateHits` 是预加载中途新增的命中, 已计入 `trackedHits`. 字段缺失表示未测得, 不能当作 0. 命令尚未退出时可能还没有样本.

在 FastGit 源码根目录, 可按目的选用两种离线检查. 都不需要构建或重放 Git 命令.

- `just audit-activity <活动日志路径>` 按版本统计前台样本、后台重建、监控缺口和后续慢回填. 用 `git fastgit logs --path` 定位当前日志. [统计口径](BUILD.md#inspecting-cache-reuse)中的相邻事件只能用于定位, 不能直接推算全扫次数.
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

审计退出码 `0` 表示完整记录中未发现违反[审计规则](BUILD.md#inspecting-cache-reuse)的情况, `1` 表示发现明确矛盾, `2` 表示证据不足或日志格式有误. Git 命令自身的非零退出码单独统计. `RebuildBypasses`、`RebuildTransitions` 和 `RebuildPartials` 分别统计首次请求就回退、拿到票据后才回退和参与重建期间跟踪项借用的命令数. 判断实际复用量要看 `TrackedHits`、`ListingsReused`、`DirectoryHits` 和 `DirectoryReused`. 审计通过不能证明输出正确.

`TrackedRefreshAttempts` 统计尝试刷新跟踪项的次数. FSCache 查询尚未加入重建时, 再次尝试可能只查看进展信号, 不打开管道. `TrackedRefreshes` 统计成功取得位图的次数, `TrackedLateHits` 统计因此省掉的检查. `CheckpointListings` 统计服务确认接收的目录列表数, `ListingsReused` 统计借用列表打开目录的次数. 同一目录可以打开多次.

`Covered` 只统计有足够证据的命令. 对多条字面路径, `LiteralDiffFiles` 统计同一 `diff-files` 命令中完成匹配并在比较时使用结果的次数, `LiteralPreloads` 统计其中原生预加载也使用结果的次数. 两者均不表示文件命中.

`git fastgit stats --full --json` 显示当前服务的累计计数. 比较同一工作树的计数时先确认 `pid` 未变. `clientVersion` 和 `daemonVersion` 分别是客户端和服务版本. 服务未运行时 `running` 为 `false`, `daemonVersion` 为 `null`. 查看统计不会启动或重启服务, 也不会延长缓存驻留时间.

- `trackedHits`, `directoryHits`, `indexHits` 分别统计三类数据的命中请求. 一次命令可能请求多类数据. `directoryRefreshes` 统计命中目录记录时仍有路径待复查的次数.
- `rebuilding` 表示重建已排队或正在执行. `rebuildPid` 是后台进程号. `rebuildsCompleted` 统计通过核验的重建, 其中可能只有索引可用. `rebuildBypasses` 统计服务处理的重建回退, 包括启动时接收的首次请求. 其他客户端直接跳过请求时, 前台 Trace2 也会记录 `rebuild_bypass=1`.
- `cleanEntries` 和 `directoryViews` 表示当前保留的已核实条目数和目录视图数. 重建中两者都显示 0, 此时看 Trace2 的 `tracked/hits` 和 `directory/listings_reused` 核对实际借用量. `trackedPublishes` 和 `directoryPublishes` 统计服务接受的正式更新次数, `rejectedPublishes` 统计拒绝次数.
- `watching` 和 `journal` 显示目录监控和 USN 是否生效. `matchedWriteParents` 统计批量修改时通过通知和文件 ID 核对而省去的父目录查询. 命中减少时可检查 `overflows`、`lastGap`、`lastGapPhase` 和 `lastInvalidation`. 最近一次缺口的具体原因和目录边界核验步骤见 `lastGapDetail` 和 `lastBoundaryDetail`.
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
| `cache invalidate`, `cache rebuild` | 取消当前重建并清空缓存. `rebuild` 直接排队重建, 使用仓库的文件检查设置和 `status.showUntrackedFiles`. 返回成功表示已排队, 可用 `stats --wait --full` 查看结果. |
| `snapshot` | 当场执行只读 `git status --porcelain=v2 -z` 并输出原始字节. |
| `index inspect --json`, `index plan` | 查看索引格式和扩展, 或用 `git diff-files` 列出可能变化的条目. 两者均不写索引. |
| `index verify` | 将索引条目与 `git ls-files --stage -z` 逐项核对. |
| `verify --full` | 核对索引和状态, 包括所有未跟踪文件. 大型仓库中可能耗时较长. |
| `check -- "path/to/file.txt"` | 比较单个文件的索引条目, Windows 直接打开和目录枚举结果, 以及不同缓存设置下的 Git 状态. 有分歧时退出 1. |

`verify` 按默认未跟踪模式对照磁盘, `verify --full` 使用 `-uall`. 磁盘对照绕过 FastGit, 同时关闭 `core.fsmonitor`, `core.untrackedCache` 和 `core.fscache`. 状态与磁盘对照不符时返回非零码. 集成版的 `--full` 还会单独运行保留当前 Git 配置且绕过 FastGit 的对照. 仅这份对照不一致时打印警告. 通过硬链接别名写入后怀疑 `core.fscache` 信息过期时, 可先用 `check` 核对单个文件.

普通工作树默认在空闲时保留缓存和监控. 再次读取时仍会核对索引和文件变化. 可用 `git fastgit cache invalidate` 主动释放缓存和监控, 工作树被移动、删除或替换时服务会自行退出.

若工作树位于 `TMP`、`TEMP` 或 `TMPDIR` 指向的[临时目录](PORTABLE.md#manage-the-service)之下, 按需启动的服务空闲 5 分钟后可在核实索引不超过 64 项时退出. 重建或传输期间会推迟检查. 服务加载过更大的索引, 或手动执行过 `start`、`restart`、`cache rebuild` 时, 本次服务不会因空闲退出. `stats` 和文件通知均不重置空闲计时.

在启动服务前显式设置 `FASTGIT_IDLE_TIMEOUT_MS` 可禁用临时小仓的空闲退出. 设为正整数毫秒数时, 超时仅释放缓存和监控, 服务继续运行并保留计数. 未设置、设为 0 或值无效时, `git fastgit stats --full` 显示的 `eviction disabled` 仅指禁用定时释放缓存.

后台进程的 Windows 当前目录位于工作树外. 收到根目录即将改名或删除的通知时, 服务会尝试中止扫描. 若工作树仍被占用, 可用 `git fastgit stop` 停止服务后重试.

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
