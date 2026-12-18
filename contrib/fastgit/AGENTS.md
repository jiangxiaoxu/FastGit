# FastGit

- 面向超大型仓库, 允许用空间换时间. 按仓库规模和实际开销宽松设置缓存, 队列和增量处理预算, 避免因过低的固定路径数上限丢弃整份快照. 调整时实测边界前后的耗时, 峰值内存和全扫次数, 保留监控缺口和写入核验的安全回退.
- Git 负责普通命令的解析, 执行, 输出和索引写入. FastGit 仅缓存已核实的数据和 Git 计算的结构化记录, 不缓存最终输出或退出码. 缺失时由当前 Git 继续处理. 独立版配官方 Git 时直接转发.
- 用同版本 Git for Windows 差分核对参数, stdin, stdout, stderr, 退出码和实际索引. 诊断走 Trace2 或管理命令. 写操作不得重放.
- 有副作用的测试只用新建的临时仓库. 已有大型仓库用 `--no-optional-locks status`, `ls-files` 和 `self verify` 做只读验收. `update-index --refresh` 是显式写操作.
- 优先复用已有验收记录和小型 NTFS 临时仓. 避免对 ReFS 大型资产仓反复冷扫或全量核对, 减少集中 I/O 对系统响应的影响.
- `just test` 验收开发构建, `just test-publish` 验收独立版 NativeAOT 入口, `just test-portable` 验收集成版. 测试代码和用法见 README.md.
- [发布 GitHub Release](BUILD.md#github-release) 时只上传支持热更新的标准安装包 `FastGit-<版本>-Git-<Git版本>-64-bit.exe`. 正文和列表项内的每个段落写在一行, 由页面自动折行.
