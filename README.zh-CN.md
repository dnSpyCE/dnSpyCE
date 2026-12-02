<p align="center">
  <img src="images/logo.png" alt="dnSpyCE logo" width="160">
</p>

<h1 align="center">dnSpyCE</h1>

<p align="center">
  <a href="README.md">English</a> | 简体中文
</p>

<p align="center">
  <a href="https://github.com/dnSpyCE/dnSpyCE/releases"><img src="https://img.shields.io/github/v/release/dnSpyCE/dnSpyCE?label=release&amp;color=blue" alt="最新版本"></a>
  <a href="dnSpy/dnSpy/LicenseInfo/GPLv3.txt"><img src="https://img.shields.io/badge/license-GPLv3-blue.svg" alt="许可证：GPLv3"></a>
  <img src="https://img.shields.io/badge/platform-Windows-lightgrey.svg" alt="平台：Windows">
  <img src="https://img.shields.io/badge/.NET-Framework%20%7C%20.NET-512BD4.svg" alt=".NET Framework 与 .NET">
  <a href="https://github.com/dnSpyCE/dnSpyCE/actions"><img src="https://github.com/dnSpyCE/dnSpyCE/workflows/GitHub%20CI/badge.svg" alt="构建状态"></a>
  <a href="https://github.com/dnSpyCE/dnSpyCE/stargazers"><img src="https://img.shields.io/github/stars/dnSpyCE/dnSpyCE?style=social" alt="GitHub stars"></a>
</p>

**dnSpyCE（dnSpy Community Edition）** 是由社区驱动的项目，延续了广为人知的 [dnSpy](https://github.com/dnSpy/dnSpy) 项目——一个调试器与 .NET 程序集编辑器。即使你手头没有任何源码，也可以用它编辑并调试程序集。

本项目 fork 自 [dnSpyEx](https://github.com/dnSpyEx/dnSpy)，继续传承 dnSpy 与 dnSpyEx 的遗产与精神。

*爱来自 dnSpy 与 dnSpyEx。* ❤️

* QQ 交流群 544494889 [链接](https://qm.qq.com/q/z7c6DWzQME) 

> dnSpyCE Community Edition 的版本号不一定与
> [dnSpy](https://github.com/dnSpy/dnSpy) 或
> [dnSpyEx](https://github.com/dnSpyEx/dnSpy) 的版本号对应。
>
> 请不要把与 dnSpyCE 相关的问题报告到
> [dnSpy](https://github.com/dnSpy/dnSpy) 或
> [dnSpyEx](https://github.com/dnSpyEx/dnSpy) 仓库。所有与 dnSpyCE
> 相关的问题都应该提交到本仓库。

主要特性：

- 调试 .NET 与 Unity 程序集
- 编辑 .NET 与 Unity 程序集
- 浅色与深色主题

更多特性见下文。

![debug-animated](images/debug-animated.gif)

![edit-code-animated](images/edit-code-animated.gif)

## 二进制文件

最新稳定版：https://github.com/dnSpyCE/dnSpyCE/releases

如果你喜欢尝鲜，可以使用以下地址的最新「beta」构建：

[![GitHub CI](https://github.com/dnSpyCE/dnSpyCE/workflows/GitHub%20CI/badge.svg)](https://github.com/dnSpyCE/dnSpyCE/actions)

## 构建

```PS
git clone --recursive https://github.com/dnSpyCE/dnSpyCE.git
cd dnSpyCE
# 或者使用 dotnet build
./build.ps1 -NoMsbuild
```

调试 Unity 游戏还需要这个仓库：https://github.com/dnSpyEx/dnSpy-Unity-mono

# 调试器

- 调试 .NET Framework、.NET 与 Unity 游戏程序集，无需源码
- 设置断点并单步进入任意程序集
- 局部变量、监视、自动窗口
- 变量窗口支持把变量（例如解密后的字节数组）保存到磁盘，或在十六进制编辑器（内存窗口）中查看
- 对象 ID
- 可同时调试多个进程
- 模块加载时中断
- 跟踪点与条件断点
- 导出/导入断点与跟踪点
- 可选的「仅我的代码（JMC）」单步过滤，用于跳过系统库
- 调用堆栈、线程、模块、进程窗口
- 抛出异常时中断（第一次机会）
- 变量窗口支持求值 C# / Visual Basic 表达式
- 可调试动态模块（但受 CLR 限制，无法调试动态方法）
- 输出窗口记录各类调试事件，并默认显示时间戳 :)
- 可调试在运行时自我解密的程序集，dnSpyCE 会使用内存镜像；你也可以强制 dnSpyCE 始终使用内存镜像而非磁盘文件
- 绕过常见的反调试检测技术
- 提供公共 API，可编写扩展，或在 C# Interactive 窗口中控制调试器

# 程序集编辑器

- 所有元数据均可编辑
- 使用 C# 或 Visual Basic 编辑方法与类，带 IntelliSense，无需源码
- 使用 C# 或 Visual Basic 新增方法、类或成员
- IL 编辑器，用于低层次方法体编辑
- 可编辑低层次元数据表，内部使用十六进制编辑器实现

# 十六进制编辑器

- 点击反编译代码中的地址，可在十六进制编辑器中跳转到对应的 IL 代码
- 反向操作：在十六进制编辑器的 IL 方法体中按 F12，可跳转到反编译代码或其他高层表示。这对查明某个补丁修改了哪条语句非常有用
- 高亮 .NET 元数据结构和 PE 结构
- 工具提示显示所选 .NET 元数据 / PE 字段的更多信息
- 跳转到位置、文件、RVA
- 跳转到 .NET 元数据 token、方法体、#Blob / #Strings / #US 堆偏移或 #GUID 堆索引
- 跟踪引用（Ctrl+F12）

# 其他

- BAML 反编译与反汇编
- 蓝色、浅色与深色主题（以及深色高对比度主题）
- 书签
- C# Interactive 窗口可用于编写脚本控制 dnSpyCE
- 在程序集中搜索类、方法、字符串等
- 分析类与方法的引用情况、查找调用方等
- 多标签页与标签组
- 引用高亮显示，使用 Tab / Shift+Tab 跳转到下一个引用
- 跳转到入口点与模块初始化器的命令
- 跳转到元数据 token 或元数据行的命令
- 代码工具提示（C# 与 Visual Basic）
- 导出为项目

# dnSpyCE 使用的其他开源库

- [ILSpy decompiler engine](https://github.com/icsharpcode/ILSpy)（C# 与 Visual Basic 反编译器）
- [Roslyn](https://github.com/dotnet/roslyn)（C# 与 Visual Basic 编译器）
- [dnlib](https://github.com/0xd4d/dnlib)（.NET 元数据读写库，也可读取被混淆的程序集）
- [VS MEF](https://github.com/microsoft/vs-mef)（更快的 MEF 意味着更快的启动速度）
- [ClrMD](https://github.com/microsoft/clrmd)（访问 CorDebug API 未提供的更底层调试信息）
- [Iced](https://github.com/icedland/iced)（x86/x64 反汇编器）
- [Newtonsoft.Json](https://github.com/JamesNK/Newtonsoft.Json)（JSON 序列化与反序列化）
- [NuGet.Configuration](https://github.com/NuGet/NuGet.Client)（NuGet 配置文件读取）

# 翻译 dnSpyCE

dnSpyCE 程序界面目前暂无翻译计划。

# Wiki

构建说明与其他文档见 [Wiki](https://github.com/dnSpyCE/dnSpyCE/wiki)。

# 许可证

基于 [dnSpy](https://github.com/dnSpy/dnSpy) 与 [dnSpyEx](https://github.com/dnSpyEx/dnSpy)。

**dnSpy**
Copyright (C) 2014-2020 [de4dot@gmail.com](mailto:de4dot@gmail.com)

**dnSpyEx modifications**
Copyright (C) [elektrokilldev@protonmail.com](mailto:elektrokilldev@protonmail.com)

**dnSpyCE modifications**
Copyright (C) 2026 [Anym0r2@iCloud.com](mailto:Anym0r2@iCloud.com)

基于 [GPLv3](https://www.gnu.org/licenses/gpl-3.0.html) 许可发布。

# [dnSpyCredits](dnSpy/dnSpy/LicenseInfo/CREDITS.txt)
