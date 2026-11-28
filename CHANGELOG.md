# 更新日志

## 7.0.1

- 优化以及修复自动重构代码
- 修复更新问题

## 7.0.0

本版本基于 dnSpyEx，除 MCP 外还包含反调试对抗、反编译增强、标识符修正与版本/关于页等改动。

### MCP：从只读扩展为全功能（104 个工具）

- **写入 / 修改（默认关闭）**：`set_write_mode` 显式开启后才可修改程序集；支持重命名类型与成员、增删类型/方法/字段/属性/事件、设置字段常量与方法特性、添加自定义特性、替换方法体、按字节打补丁、新增/替换/删除资源、保存程序集/模块。`save_assembly` 拒绝覆盖已加载的源文件，`undo_last_write` 可撤销上一次修改。
- **与 GUI 互通**：MCP 与 dnSpy 主程序共享同一文档会话，可列出已打开文档、读取当前选中节点、切换活动标签、按类型/方法/字段跳转、打开文件、刷新文档。
- **调试器控制**：启动调试（自动识别 .NET Framework / .NET (Core)）、暂停、继续、停止；设置/列出/删除断点；查看线程、调用栈、局部变量；表达式求值；进程内存读写。`debug_attach` 因公开契约限制返回 `UNSUPPORTED`。
- **分析增强**：`combined_search`（类型/方法/字段/字符串/IL 联合搜索）、`load_assembly_references`、`generate_project`（按类型导出可编译 C# 工程）、BAML 资源列举与反编译、`scan_anti_debug`（反调试/加壳/时序/混淆特征扫描）。
- **协议与工程层**：MCP `2025-06-18`，stdio 与 HTTP（`http://127.0.0.1:<port>/mcp`）双通道；`Mcp-Session-Id` 会话管理、`DELETE` 关闭会话；提供 `resources`（`dnspy://session`、`dnspy://assembly/...`）与 `prompts`；统一的 `structuredContent.code` 错误码（`WRITE_DISABLED`、`NOT_FOUND`、`UNSUPPORTED`、`NOT_DEBUGGING` 等）。
- **设置页**：启用服务、随 dnSpy 启动、端口、允许写入模式；开启允许写入后仍需调用 `set_write_mode(true)` 才能落盘。

### 反调试对抗（新增）

- 新增可开关的反反调试项：`AntiIsDebuggerPresent`、`AntiCheckRemoteDebuggerPresent`、`AntiNtQueryInformationProcess`、`AntiNtSetInformationThread`、`AntiDebugActiveProcess`、`AntiOutputDebugString`、`AntiBlockInput`、`AntiParentProcessCheck`、`AntiPebFlags`、`AntiNtRaiseHardError`、`AntiCloseHandle`。
- 新增钩子与补丁：`NtQueryInformationProcessHook`、`NtSetInformationThreadHook`、`DebugActiveProcessHook`、`OutputDebugStringHook`、`BlockInputHook`、`PreventPebDetection`、`QCallManager`、`CoreClrManagedDebuggerPatcher`。
- `ManagedDebuggerPatcherX86` 现在区分运行时：`coreclr.dll` 走 QCall 补丁，.NET Framework 走 ECall 补丁。

### 反编译增强

- 新增实验开关 `AutoRefactorCode`：对生成的 C# AST 执行保守重构。
- 新增/更新 AST 变换：`AddNullArgumentCasts`、`AutoRefactorTransform`、`RemoveDeadNullStores`、`RepairBrokenAwaits`，并调整 `AstBuilder`、`TextTokenWriter`、`IntroduceUsingDeclarations`、`TransformationPipeline`。
- 反编译子模块改指向 `dnSpyCE/ILSpyCE`（`dnSpyCE` 分支）。

### 编辑器：非法标识符修正

- 新增 `IdentifierEscaper.ToValidIdentifier`：把 `<>c__DisplayClass0_0`、`CS$<>8__locals1` 等编译器生成名替换为合法 C# 标识符，避免 Edit Class / Edit Method 生成的代码无法编译。

### 更新检测

- 更新源改为 `dnSpyCE/dnSpyCE` 的 GitHub Releases（含预发布，跳过草稿），不再查询上游 `dnSpyEx/dnSpy`。
- 版本标签兼容 `v7.0.1`、`7.0.1`、`v7.0.1-beta1` 等写法。

### 版本与关于页

- 版本号 `6.6.0` → `7.0.0`，程序集绑定重定向同步更新，版权行加入 dnSpyEx 与 dnSpyCE。
- 新增“关于”设置页与 LOGO（`AboutAppSettingsPage`、`images/logo.png`、`about-logo.png`）。
- 新增中文 README（`README.zh-CN.md`），并同步更新各项目本地化资源。

### 调整

- 移除 `list_write_audit`（撤销所需的历史仅在内部保留）。
- 移除 `run_de4dot`（dnSpyCE 不自带 de4dot，避免依赖外部可执行文件）。
