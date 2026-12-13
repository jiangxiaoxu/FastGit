# Windows x64 验证记录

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
