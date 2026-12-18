# FastGit

- 面向超大型仓库, 允许用空间换时间. 按仓库规模和实际开销宽松设置缓存, 队列和增量处理预算, 避免因过低的固定路径数上限丢弃整份快照. 调整时实测边界前后的耗时, 峰值内存和全扫次数, 保留监控缺口和写入核验的安全回退.
- Git 负责普通命令的解析, 执行, 输出和索引写入. FastGit 仅缓存已核实的数据和 Git 计算的结构化记录, 不缓存最终输出或退出码. 缺失时由当前 Git 继续处理. 独立版配官方 Git 时直接转发.
- 用同版本 Git for Windows 差分核对参数, stdin, stdout, stderr, 退出码和实际索引. 诊断走 Trace2 或管理命令. 写操作不得重放.
- 有副作用的测试只用新建的临时仓库. 已有大型仓库用 `--no-optional-locks status`, `ls-files` 和 `self verify` 做只读验收. `update-index --refresh` 是显式写操作.
- 优先复用已有验收记录和小型 NTFS 临时仓. 避免对 ReFS 大型资产仓反复冷扫或全量核对, 减少集中 I/O 对系统响应的影响.
- 日常只测受影响范围. 托管改动用 `just test <过滤器>`, 独立入口用 `just test-cli <用例>` 或 `just test-publish <用例>`. 集成包用 `just test-portable` 快验或指定组/脚本名, 用 `just test-portable list` 查看. 失败只重跑相关项.
- 已验证的功能不因改文档或仅升版而重测. 打包后核对版本和摘要, 热更新后核对安装版本. 按需验证升级路径, 多个旧版 ZIP 一次传给 `just test-hot-update`. 完整回归用显式 `all` 或手动 CI, 不作为每轮迭代或发布的默认步骤.
- [发布 GitHub Release](BUILD.md#github-release) 时只上传支持热更新的标准安装包 `FastGit-<版本>-Git-<Git版本>-64-bit.exe`. 正文和列表项内的每个段落写在一行, 由页面自动折行.
