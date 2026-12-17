# FastGit

For the native Git for Windows fork, see [PORTABLE.md](PORTABLE.md) and
[BUILD.md](BUILD.md). The commands below describe the standalone backend
and its original benchmarks. Use the fork root for distribution builds.

Windows x64 上的 Git 命令行加速器. 在常用的 Git 命令中把可执行文件名换成 `fastgit` 即可. FastGit 在工作树中按需启动当前用户的后台服务, 直接解析 Git index, 维护状态快照, 并对安全的 stat 变更自行写回. 其余命令或参数组合交给 PATH 中的 `git.exe`.

## 快速开始

使用已发布的 `fastgit.exe` 需要 Windows x64 和 Git for Windows. 使用 Git LFS 的仓库仍需本机的 Git LFS. 源码构建需要 .NET 10 SDK, PowerShell 7.2+ 和 just. NativeAOT 发布还需要 Visual Studio C++ 桌面开发工具和 Windows SDK.

```powershell
# 在本仓库根目录
just --list
just build
just test
just test-publish
just install
```

默认安装位置为 `%LOCALAPPDATA%\FastGit\bin\fastgit.exe`. 安装脚本把目录加入当前用户的 PATH. 打开新终端后即可调用. 也可直接运行 `artifacts\publish\fastgit.exe`, 不必安装. 安装不更改 Git 配置, 不替换 git.exe, 不注册开机服务.

```powershell
# 在目标工作树根目录
fastgit status
fastgit status -sb
fastgit --no-optional-locks status --porcelain=v2 -z -uall
fastgit ls-files --stage -z -- Script/
fastgit diff --cached --name-status
fastgit update-index --refresh
fastgit add -- "path with spaces.txt"
fastgit --help
fastgit self --help
```

从其他目录调用可加 `-C <工作树根目录>`. `-z` 是 NUL 分隔的原始字节输出, 使用程序的二进制标准输出流读取. 原生帮助使用 `fastgit status -h` 或 `fastgit help status`. `fastgit --version` 显示 Git 版本, `fastgit self version` 显示 FastGit 版本.

## 状态与索引

| 调用 | 行为 |
| --- | --- |
| `fastgit --no-optional-locks status` | 不写 Git index, 也不处理其它进程的锁. 同样支持 `GIT_OPTIONAL_LOCKS=0`. |
| `fastgit status` | 检查状态, 必要时允许刷新文件 stat. 默认遵循仓库的 `status.showUntrackedFiles`. |
| `fastgit status -uall` | 列出新目录里的文件. `-unormal` 可折叠目录, `-uno` 不查新增文件. |
| `fastgit --no-optional-locks status --porcelain=2 -zb --ahead-behind` | Git 计算分支头和精确的领先/落后数. `--no-ahead-behind` 使用 Git 的快速判断. 两者分别缓存. |
| `fastgit --no-optional-locks status --ignore-submodules=none` | 全仓查询保留显式的子模块策略. 也支持 `untracked`, `dirty` 和 `all`. 已初始化的子模块由前台 Git 实查. |
| `fastgit --no-optional-locks --literal-pathspecs status --porcelain=v2 --branch -z --ignored=no` | 无路径时可复用 Git 的完整输出, 包括分支头. 指定 literal 路径时透传. |
| `fastgit ls-files` | 从内存索引输出常用的路径, stage, 冲突和标志组合. `--no-replace-objects ls-files -sz` 也可用. 由 Git 匹配 `:(icase)` 等路径和处理只读索引字段的 `--format`. |
| `fastgit ls-files --others --exclude-standard -z -- <路径>...` | 支持普通相对路径, `:(glob)` 和 `:(top,glob)`. 由 Git 匹配原参数, 局部查询与全仓清单分开缓存. |
| `fastgit ls-files -dmz`, `fastgit ls-files --killed` | 由 Git 判断删除, 修改和文件/目录冲突, 保留顺序和重复项. 修改查询只在具备文件 ID 跟踪时复用结果. |
| `fastgit check-ignore -v -- <路径>...`, `fastgit check-attr --cached -a -- <路径>...` | 重复的命令行路径查询可复用 Git 的结果. `--stdin` 交给 Git 逐条处理. |
| `fastgit update-index --refresh` | 显式写入. 只刷新匹配的 stat, 保留暂存内容及 Git 的 needs update 语义. 支持单次 `--really-refresh` 和刷新前的 `-q`, `--ignore-missing`. `--no-optional-locks` 不会禁止此命令写入. |
| `fastgit diff --cached --name-only` | 可复用只读路径清单. 还支持部分 `diff-files`, `diff-index` 和 `--no-optional-locks diff` 组合. |
| `fastgit --no-optional-locks diff --name-only -z <完整提交 ID> -- <路径>...` | 比较单个 SHA-1 或 SHA-256 提交与工作树. 缓存键保留提交和每个路径参数. 首次查询仍由 Git 比较. |
| `fastgit add`, `commit`, `push`, `lfs` 等 | 由 Git 实际执行, 继承调用者的工作目录, 环境和标准流. |

`fastgit self explain -- <Git 参数>` 只预览静态路由. 加速器对工作树根目录和常见选项做优化. 在子目录调用, 替代索引, 复杂全局参数, 特殊路径规则或不支持的 Git 布局下可直接透传. 透传保留原生副作用. 脚本只想刷新元数据时不要把文件名追加在 `update-index --refresh` 后面, Git 会把后续路径作为索引更新操作处理.

### 文件变化如何变为可见

- `self start` 只启动服务. 同一工作树既要全仓状态又要完整未跟踪清单时, 先查 `--no-optional-locks status --porcelain=v2 -z -uall`. 已核验的完整状态可直接回答无路径的 `ls-files --others --exclude-standard`. 反过来只得到文件名, 首次状态查询仍要检查已跟踪文件. 只需要状态时直接查即可.
- 每个用户的每个工作树独立运行一个后台服务, 包括 linked worktree. 首次加速查询自动启动服务, 透传命令如 `fastgit log` 不会启动它. 默认空闲 30 分钟后释放快照, 索引和目录监控, 保留服务进程. 索引超过 4096 项时为 2 小时. 下次查询按需重建缓存.
- 大型索引的常用机器状态由 FastGit 直接扫描. Git 确认 HEAD 与暂存区一致后, FastGit 枚举所有含已跟踪文件的目录, 匹配索引 stat, 复核内容和缺失项. 对未跟踪子树, 交给 Git 应用忽略规则并列出文件, 保留 normal 折叠语义. `-uno` 使用已跟踪文件属性扫描.
- 两种扫描和普通文件增量复核都允许最多 `max(512, ceil(索引条目数 / 100))` 个已跟踪候选. 例如 517244 项允许 5173 个. 缺失, 大小变化或仅时间戳变化都可能占用名额. 这个数不限制首次扫描访问的文件总量. ReFS 每个工作树的并行扫描最多使用 4 个线程. 超过 4096 项时, ReFS 上的 status 没有完整刷新计划就跳过可选写回, 避免为此再扫一遍.
- 对较小的索引, 暂存变化, 特殊标志, 目录歧义和超出增量预算的输入, 使用原生 Git 重新计算. 内部 Git 只读 `status` 继承 `core.fscache`, 同时关闭 `core.fsmonitor` 和 `core.untrackedCache`. 自研扫描不受此选项影响. 索引写回前的核验和 `verify` 的独立磁盘对照仍关闭三项缓存. 透传命令保留用户配置.
- 启用 `core.fscache` 后, 通过另一硬链接写入可能使目录中的文件信息过期, 导致漏报. 即使别名在工作树内, 已被忽略或已删除, 也有此风险. 可用 `git --no-optional-locks -c core.fscache=false status --porcelain=v2 -uall` 单次禁用, 或用 `git fastgit verify --full` 独立核对. 经常通过别名写入时, 建议在仓库中关闭 `core.fscache`.
- 常见 porcelain 和短格式复用同一模式的记录. 首次机器快照中的工作区删除还会核对文件直接打开结果和父目录清单. 无法确认时返回错误. 长格式和特殊选项缓存对应的 Git 输出. 热查询在可信状态下不再启动 Git.
- 已有完整的工作树检查结果时, 无 revision 和路径的 `--no-optional-locks diff --name-only` 或 `diff-files` 可只复查候选项, 包括仅 stat 变化的文件. Git 仍负责 diffcore 和重命名检测. 比较 HEAD, 暂存区或指定提交时保留完整比较范围.
- Windows `ReadDirectoryChangesW` watches the worktree and Git metadata.
  The daemon collects notifications, merges duplicate edits and checks
  ordinary file metadata while it waits. The next request checks file
  types, timestamps, new events and the USN journal when available.
  Lost events and ambiguous paths can require a fresh baseline.
- 普通文件内容变化按路径检查. 文件属性由 Git 解释, CRLF 和标准 LFS 等转换交给 Git 分批核对. 每批最多 512 项和 64 MiB 工作树数据, 单个更大的文件单独处理. 自定义 clean filter 可能读取私有参数, 涉及这类转换的索引刷新由调用方的 Git 执行. 纯未跟踪子树由 Git 重新列举. 规则改变, 涉及已跟踪目录的移动或复杂重命名会重新扫描.
- Notifications can arrive late. A query retries once if its inputs
  change during the scan. Continuing activity falls back to Git.
  Watch-only snapshots expire after 30 seconds. On ReFS a reader can
  hold a deleted file open without any removal notification. Without
  USN, FastGit reuses only index listings there. With continuous USN
  coverage the first query after five minutes can renew a snapshot
  across ordinary edits and verified stat writes by this daemon after
  checking index identity, rule contents and HEAD. Pack and ref updates
  still invalidate cached output.
  Use `fastgit self verify --full` for an independent disk comparison.
  The [counter guide](PORTABLE.md#worktree-cache) covers shared reads,
  background work and separate scan counters.

### 写入与锁

索引支持 V2/V3/V4, SHA-1/SHA-256 和跳过尾部校验的格式. 自主刷新只在已确认的普通条目上修改 stat. 取得独占的 `index.lock` 后复核原始索引, 时间和工作树变化, 写入候选, 刷盘并用同一文件句柄原子发布或回滚. 保留对象 ID, mode, stage 和路径. 保留 TREE, REUC, IEOT, 按需重算 EOIE 和校验和. 对 racy 条目, 特殊 hook, split/sparse index 和未支持的扩展等使用原生 Git.

当 `status.showUntrackedFiles=all` 且未启用 FSMonitor 时, 自主刷新可为后续原生 Git 保留完整的 UNTR 目录缓存. FastGit 校验缓存结构, 要求有效目录和全局忽略规则的缓存 mtime 严格早于旧 index 所在秒. 时间有风险或缓存模式不支持时清空目录树, 保留缓存设置. 写回仍移除 FSMN, 不复用附带 FSMN 的目录树.

Ordinary status, explicit refreshes and supported writers wait for a
busy index. Read-only clients can still query the published index.
Cancel with Ctrl+C or set `FASTGIT_LOCK_TIMEOUT_MS` to a positive number
of milliseconds. A timeout returns 75. Set it to 0 for Git's original
behavior.

- Windows 文件共享检查能识别仍被持有的写句柄. Git 也允许关闭句柄后等待编辑器或 hook, 因此一次探测没有写者不足以证明锁已遗留.
- Recovery requires a confirmed local index on a fixed drive and at least
  one second of stable lock identity, length, timestamps, index and PID
  data. A live or uncertain PID blocks recovery. The fork marks active
  index directories through the lifetime of the transaction. A later
  Git process cannot own the same observed candidate. A pre-existing Git
  process without these markers may still delay recovery.
- 确认无人占用后用独占句柄再次核实同一个文件, 在 Git 目录中将原锁保存为 `index.fastgit-stale-*.bak`, 原 PID 文件附加 `.pid`. 备份是未发布的候选, 不能直接当成有效索引. 不删除其它进程持有的锁.
- The Windows package queues ordinary `add`, `stage`, `rm` and `mv` at
  their first exclusive create. See [index locks](PORTABLE.md#index-locks)
  for scope and timeouts. Unrecognized commands, alternate indexes and
  incompatible environments stay native. No writer is replayed. Recovery
  assumes other writers observe Git's lock protocol.

## 服务与诊断

`self stats` and `self status` show the same summary without starting
or restarting the service. `clientVersion` identifies the caller and
`daemonVersion` identifies the running service, or is null when stopped.
Both commands accept `--full` for all available counters and `--json`
for indented JSON in either view.

`self stop` never starts a service. Explicit `self start` does not build
a snapshot. Set `FASTGIT_IDLE_TIMEOUT_MS` before starting the daemon to
change the idle interval in milliseconds. Zero keeps the cache resident.
Passive statistics queries do not postpone eviction. See the
[worktree cache guide](PORTABLE.md#worktree-cache) for details.
Every two seconds while idle, it checks for a moved, deleted or replaced
worktree and exits if the original directory is gone. Use `self stop` to
free the memory earlier.

Set `FASTGIT_AFFINITY=efficiency` to restrict the standalone frontend
and its children to available efficiency cores on supported CPUs.
Run `fastgit self restart` to apply the setting to an existing service.
See [CPU scheduling](PORTABLE.md#cpu-scheduling) for priority options,
inheritance and fallback behavior.

`fastgit self logs` reads the local [activity log](PORTABLE.md#activity-logs)
even with the service stopped. `fastgit self report` summarizes directory
scans and verified ReFS delete records in the most recent 1000 events.
The Windows package accepts `git fastgit logs` and `git fastgit report`.

```powershell
fastgit self status
fastgit self start
fastgit self stats --json
fastgit self stats --full --json
fastgit self logs --json --limit 50
fastgit self report --json
fastgit self doctor
fastgit self capabilities --json
fastgit self explain -- --no-optional-locks status -uall
fastgit self index inspect --json
fastgit self index plan
fastgit self index verify
fastgit self verify --full
fastgit self check -- "path/to/file.txt"
fastgit self lock status
fastgit self lock wait
fastgit self cache invalidate
fastgit self cache rebuild
fastgit self snapshot
fastgit self restart
fastgit self stop
```

- `stats --full --json` 中 `candidateLimit` 是已加载索引的候选上限. `fullScans` 包含 FastGit 独立建立状态的次数 `nativeScans`. `failedDiscoveries` 统计独立扫描未能建立状态的次数, `scanFallback` 记录原因. `incrementalScans` 表示按路径更新, `indexWrites` 仅统计 FastGit 自主写入.
- `index plan` 只读预览当前索引的自主刷新条件. 大型索引通过 Windows 文件属性扫描筛选待核对项, 不信任 Git 的 FSMonitor 有效位. `index verify` 与 Git 的 `ls-files --stage -z` 做字节比较.
- `verify` 另查默认状态. 与禁用缓存的 Git 不一致时清除快照并返回非零码. `verify --full` 强制 all 模式, 同时与当前配置的 Git 比较. 仅当前配置的 Git 与磁盘基线不同时, 打印警告和两边各自独有的前 10 行, 验收仍以磁盘基线为准.
- `check -- <文件>` 只读比对指定文件的索引对象, Windows 文件打开, 父目录枚举以及两种 Git 状态. 输出当前工作树的完整路径, 便于辨别同名仓库. 有分歧时退出 1. 它不自动还原文件, 不改变索引或配置.
- `snapshot` 直接读取最近的默认模式机器快照, 输出 porcelain v2 -z, **可能已过期**. 需要最新状态时用 `status`.

需要单独复查 Git 结果时, 可在同一工作树根目录使用下列两条命令.

```powershell
git --no-optional-locks status --porcelain=v2 -uall
git --no-optional-locks -c core.fsmonitor=false -c core.untrackedCache=false -c core.fscache=false status --porcelain=v2 -uall
```

升级或卸载前, 在各活动工作树执行 `fastgit self stop`. 切换执行环境, 配置来源或版本时, 可用 `self restart` 重建服务. `just uninstall` 只移除安装脚本管理的程序及它加入的用户 PATH 项.

## 验收与性能

```powershell
just test
just test-publish
just benchmark D:\Repos\LargeWorktree 30
just benchmark-edit 30 2000
just benchmark-refresh 30 20000
pwsh -NoProfile -File benchmarks/Measure.ps1 -Repository D:\Repos\LargeWorktree -Exe artifacts/publish/fastgit.exe -Iterations 30 -IdleSeconds 60 -Trace -DiskReference
```

功能和写入测试在临时仓库中执行. 基准脚本对指定工作树仅做只读 Git 查询, 比较 stdout, stderr, 退出码和索引前后摘要. `-DiskReference` 在计时前后另跑禁用缓存的 Git, 按两次独立结果验收, 默认 Git 与 FastGit 的差异仍计入 `mismatchedPairs`. 结果不同时不计算加速比. 首次, 预热和正式样本分开, 结果在 `artifacts/`. 计时轮用 Windows Job Object 统计 CLI 进程树, 既有 daemon 的计数另列. `Edit.ps1` 在合成仓库中测量变更后紧接着查询的时间. `Refresh.ps1` 在临时仓库用同一份原始索引的两份副本比较 `update-index --refresh`, 包括真实刷新写入. [本机验证结果](docs/Validation.md).

实现依据包括 [Git index 格式](https://git-scm.com/docs/gitformat-index), [status 刷新语义](https://git-scm.com/docs/git-status#_background_refresh), [racy Git](https://git-scm.com/docs/racy-git), [Git 锁协议](https://github.com/git/git/blob/v2.56.1/lockfile.h) 和 [Windows 目录通知](https://learn.microsoft.com/windows/win32/api/winbase/nf-winbase-readdirectorychangesw).
