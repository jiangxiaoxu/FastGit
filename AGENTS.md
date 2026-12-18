# FastGit

- 所有操作都以尽快达成用户目标为先. 走耗时最短的可行路径, 复用已有结果和产物. 只保留影响结果或保护用户数据的步骤, 不为走流程重复扫描, 构建, 测试, 传包或安装.
- 面向超大型仓库, 允许用空间换时间. 按仓库规模和实际开销宽松设置缓存, 队列和增量处理预算, 避免因过低的固定路径数上限丢弃整份快照. 调整时实测边界前后的耗时, 峰值内存和全扫次数, 保留监控缺口和写入核验的安全回退.
- Git 负责普通命令的解析, 执行, 输出和索引写入. FastGit 仅缓存已核实的数据和 Git 计算的结构化记录, 不缓存最终输出或退出码. 缺失时由当前 Git 继续处理. 独立版配官方 Git 时直接转发.
- 按数据来源, 复用条件, 失效和发布边界验证缓存. 先用 `just audit-trace <文件>` 离线核对已有 Trace2 EVENT. 缺证时只跟踪原定操作, 不逐条重跑命令或轮询命中率. 快速命中通常不写活动日志.
- Trace2 只说明已观测到的执行路径. 语义变更或异常用最小代表场景与同版本 Git for Windows 差分核对参数, stdin, stdout, stderr, 退出码和实际索引. 不重放写操作.
- 有副作用的测试只用新建的临时仓库. 已有大型仓库用 `--no-optional-locks status`, `ls-files` 和 `self verify` 做只读验收. `update-index --refresh` 是显式写操作.
- 优先用小型 NTFS 临时仓, 避免对 ReFS 大型资产仓反复冷扫或全量核对.
- 只测受影响范围. 托管用 `just test <过滤器>`, 监控溢出用 `just test 'Category=Slow'`. 独立入口用 `just test-cli`, 涉及 NativeAOT 才用 `just test-publish`. 集成包用 `just test-portable` 快验或指定组/脚本名, 用 `just test-portable list` 查看. 失败只重跑相关项.
- 已验证的功能不因改文档或仅升版而重测. 打包后核对版本和摘要, 热更新后核对安装版本. 不做临时安装, 模拟升级或重复验证. 完整回归用显式 `all` 或手动 CI, 不作为每轮迭代或发布的默认步骤.
- 热更新成功后如需[清理旧文件](contrib/fastgit/PORTABLE.md#old-files), 直接按 `.old` 文件句柄查占用 PID. 注意常驻的 `git fsmonitor--daemon`. 获准后只处理对应进程和已确认的残留, 无需重传安装包.
- 按[构建指南](contrib/fastgit/BUILD.md)使用工作区 SDK. `just package` 只生成一个支持新装和热更新的安装包. [发布 GitHub Release](contrib/fastgit/BUILD.md#github-release) 时只上传该 EXE. 正文和列表项内的每个段落写在一行, 由页面自动折行.
- 提交保留 Git 的作者和提交者信息, 不追加签名, 合著者或 AI 署名尾注.
