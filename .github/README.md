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

本分支基于开源项目 [Files](https://github.com/files-community/Files)，由 **果核剥壳** 维护，在保留原版现代化设计与完整能力的基础上，重点增加了 **多宫格（多窗格）** 及相关效率增强功能：

- **多宫格布局**（最多 4 窗格）：支持单窗格、左右双窗、上下双窗、三窗格（上 2 下 1）与 **2×2 四宫格**，标题栏一键切换，支持拖动分割线自由调整大小。
- **窗格独立标签页**：每个窗格顶部自带原版风格独立标签栏，各自维护独立标签与浏览历史；`Ctrl+T` / `Ctrl+W` / `Ctrl+Tab` / `Ctrl+1~9` 及文件夹中键打开均直接作用于当前激活窗格，并支持窗格内标签拖拽排序。
- **界面与交互优化**：精简顶部标题栏（隐藏原版全局标签栏）、选中或悬停文件时保留原始图标不被勾选框覆盖、移除返回上级目录时的黑色粗焦点框、修复地址栏下拉建议弹窗可能残留透明遮挡层的问题。
- **独立标识与绿色便携版**：使用独立应用标识（`Files Max` / `files-max`），可与官方版本共存不冲突；仓库内置一键编译打包脚本与绿色版启动/反注册脚本，完整内置 `Files.App.Launcher.exe` 支持设为默认文件管理器（`Win+E`）。

---

## 项目简介

Files 是一款现代化的 Windows 文件管理器，致力于帮助用户更高效地整理和管理文件与文件夹。它的目标是打造最好用的 Windows 文件管理器，并以开源协作的方式持续演进。来自用户的反馈推动着功能的不断完善，GitHub 上的问题反馈也让软件更加稳定可靠。软件提供强大的多任务处理体验、文件标签、深度系统集成以及直观优雅的界面设计。

## 从源码编译

### 一键编译绿色便携版（推荐）

确保本机已安装 Visual Studio 2022 / Build Tools（含 C++ x64 生成工具）及 Windows 10/11 SDK，然后在仓库根目录执行：

```powershell
.\build-portable.ps1
```

脚本会自动准备 `.NET 10 SDK`（如本机缺失）、还原 NuGet 依赖、编译 `Files.App.Launcher.exe` 与 `Files.App`（`Release x64` NativeAOT），并在 `Files-Max-Portable-x64\` 生成完整的绿色便携目录（运行目录内的 `启动FilesMax.bat` 即可原地注册并启动，不用时运行 `卸载绿色版.bat` 清理注册）。

更多上游项目源码编译细节可参考官方[开发文档](https://files.community/docs/contributing/building-from-source)。

## 参与贡献

欢迎参与本分支的改进与维护！如果你有功能建议、问题反馈或准备提交代码，欢迎在本仓库提交 [Issue](https://github.com/ghboke/Files-max/issues) 或发起 [Pull Request](https://github.com/ghboke/Files-max/pulls)。提交代码前，也建议查阅[贡献指南](./CONTRIBUTING.md)以了解代码规范。

## 界面预览

![Files](./assets/FilesScreenshot.png)
