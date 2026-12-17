# FastGit

- 面向超大型仓库, 允许用空间换时间. 按仓库规模和实际开销宽松设置缓存, 队列和增量处理预算, 避免因过低的固定路径数上限丢弃整份快照. 调整时实测边界前后的耗时, 峰值内存和全扫次数, 保留监控缺口和写入核验的安全回退.
- 逐步扩大 FastGit 直接处理的命令和选项范围. 优先接管高频且可与同版本 Git 差分验证的路径, 未覆盖的语义继续透传.
- 修改命令路由时同时核对透传参数, stdin, stdout, stderr 和退出码. 加速命令不得向普通 Git 输出注入诊断.
- 索引读写以 Git for Windows 的同版本结果为对照. 带锁的候选写入只更新已核实的 stat, 不替换暂存对象. 已发出的写请求不能自动重放.
- 有副作用的测试只用新建的临时仓库. 已有大型仓库用 `--no-optional-locks status`, `ls-files` 和 `self verify` 做只读验收. `update-index --refresh` 是显式写操作.
- 优先复用已有验收记录和小型 NTFS 临时仓. 避免对 ReFS 大型资产仓反复冷扫或全量核对, 减少集中 I/O 对系统响应的影响.
- `just test` 验收开发构建, `just test-publish` 验收 Windows x64 NativeAOT 发布版. 测试代码和用法见 README.md.
- [发布 GitHub Release](BUILD.md#github-release) 时只上传支持热更新的标准安装包 `FastGit-<版本>-Git-<Git版本>-64-bit.exe`. 正文和列表项内的每个段落写在一行, 由页面自动折行.
