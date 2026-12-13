# FastGit

- 修改命令路由时同时核对透传参数, stdin, stdout, stderr 和退出码. 加速命令不得向普通 Git 输出注入诊断.
- 索引读写以 Git for Windows 的同版本结果为对照. 带锁的候选写入只更新已核实的 stat, 不替换暂存对象. 已发出的写请求不能自动重放.
- 有副作用的测试只用新建的临时仓库. 已有大型仓库用 `--no-optional-locks status`, `ls-files` 和 `self verify` 做只读验收. `update-index --refresh` 是显式写操作.
- `just test` 验收开发构建, `just test-publish` 验收 Windows x64 NativeAOT 发布版. 测试代码和用法见 README.md.
