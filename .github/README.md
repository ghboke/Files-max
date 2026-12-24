<p align="center">
  <img alt="Files Max 封面图" src="./assets/ReadmeHero.png" />
</p>

<p align="center">
  <a style="text-decoration:none" href="https://github.com/ghboke/Files-max">
    <img src="https://img.shields.io/badge/Files%20Max-%E6%9E%9C%E6%A0%B8%E5%89%A5%E5%A3%B3%E7%BB%B4%E6%8A%A4-2563EB" alt="Files Max" /></a>
  <a style="text-decoration:none" href="https://github.com/files-community/Files">
    <img src="https://img.shields.io/badge/%E4%B8%8A%E6%B8%B8%E9%A1%B9%E7%9B%AE-files--community%2FFiles-F9B81F" alt="上游项目" /></a>
</p>

## 关于 Files Max

**Files Max** 基于开源项目 [Files](https://github.com/files-community/Files) 深度优化，由 **果核剥壳** 维护。保留原版现代化界面与丰富功能的同时，新增多宫格独立标签，并重点优化了目录打开速度、交互流畅度与独立版兼容性，支持 64 位 Windows 10 / Windows 11，提供中文安装版与免安装绿色便携版。

## 核心特性与优化

- **多宫格独立标签**：支持 1~4 宫格自由切换，每个窗格均可独立新建和切换标签，重启自动记住上次的窗格布局与标签。
- **全面提速，切目录更跟手**：大幅优化本地与网络磁盘（SMB/NAS）的目录读取速度，前进/后退秒开不卡顿，告别白屏和图标延迟。
- **返回上级记住位置**：进出长列表文件夹时精准保持原滚动位置，不再乱跳。
- **全新 Win11 风格图标与缓存**：内置 Win11 彩色通用图标并支持图标缓存，常用文件和网络盘图标瞬间显示。
- **按需开关 Git 检测**：默认关闭后台 Git 仓库状态扫描，打开目录更轻快，可在开发者选项中随时开启。
- **完整支持管理员模式拖拽**：彻底修复管理员权限下无法拖出、拖入和跨窗格拖拽文件的问题。
- **完善的独立版体验**：支持多开窗口、拖出标签到新窗口、设为系统默认文件管理器（支持 `Win+E` 与定位文件）、开机自启和设置重启，无需微软商店环境。
- **界面与稳定性打磨**：消除切换窗格/新建标签时的界面抖动，选中文件保留原图标、移除黑框焦点线，修复右键菜单偶发消失、透明层遮挡点击及退出崩溃等问题。
- **精简纯净无打扰**：剔除冗余组件与多余语言包，移除商店评分和赞助弹窗，内置版本检查更新与更新日志。

## 项目简介

Files 是一款现代化的 Windows 文件管理器，致力于帮助用户更高效地整理和管理文件与文件夹。软件提供强大的多任务处理体验、文件标签、深度系统集成以及直观优雅的界面设计。

## 从源码编译

确保本机已安装 Visual Studio 2022 / Build Tools（含 C++ x64 生成工具）及 Windows 10/11 SDK。

### 1. 编译独立运行版（绿色免注册）

在仓库根目录执行：

```powershell
.\build-standalone.ps1
```

脚本会自动准备 `.NET 10 SDK`（如本机缺失）、编译 `Files.App.Launcher.exe` 与 `Files.App`（Release x64 NativeAOT，自包含 Windows App SDK），并在 `Files-Max-Standalone-x64\` 生成可直接运行的 `Files.exe`。

### 2. 打包中文安装包与 7z 绿色便携包

需本机已安装 NSIS（`makensis`）与 7-Zip（`7z`）：

```powershell
.\build-installer.ps1 -Version 1.0.0 -Platform x64 -NoSign
```

打包完成后会在 `release\` 目录输出中文安装程序 `Files-Max-1.0.0-x64-Setup.exe` 与便携压缩包 `Files-Max-1.0.0-x64-Portable.7z`（若本机配置了代码签名证书，去掉 `-NoSign` 即可自动完成 SHA256 代码签名）。

更多上游项目源码编译细节可参考官方 [开发文档](https://files.community/docs/contributing/building-from-source)。

## 参与贡献

欢迎参与本分支的改进与维护！如果你有功能建议、问题反馈或准备提交代码，欢迎在本仓库提交 [Issue](https://github.com/ghboke/Files-max/issues) 或发起 [Pull Request](https://github.com/ghboke/Files-max/pulls)。提交代码前，也建议查阅 [贡献指南](./CONTRIBUTING.md) 以了解代码规范。

## 界面预览

![Files](./assets/FilesScreenshot.png)
