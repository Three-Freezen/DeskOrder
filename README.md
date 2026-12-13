**简体中文** | [English](README.en.md)

<div align="center">
  <img src="docs/images/icon-256.png" width="128" alt="DeskOrder" />

  <h1>DeskOrder 秩序桌面</h1>

  <p><strong>桌面分类管理和磁贴美化，一个软件全实现</strong></p>

  <p>
    <a href="https://github.com/Three-Freezen/DeskOrder/releases/latest"><img src="https://img.shields.io/github/v/release/Three-Freezen/DeskOrder" alt="Release" /></a>
    <a href="https://github.com/Three-Freezen/DeskOrder/releases"><img src="https://img.shields.io/github/downloads/Three-Freezen/DeskOrder/total" alt="下载量" /></a>
    <a href="LICENSE"><img src="https://img.shields.io/github/license/Three-Freezen/DeskOrder" alt="License: Apache-2.0" /></a>
    <img src="https://img.shields.io/badge/Windows-10%201809%2B%20x64-0078D4" alt="平台" />
    <img src="https://img.shields.io/badge/.NET-10.0%20%E8%87%AA%E5%8C%85%E5%90%AB-512BD4" alt=".NET" />
    <a href="https://three-freezen.github.io/DeskOrder/"><img src="https://img.shields.io/badge/官网-three--freezen.github.io-1E88E5" alt="官网" /></a>
  </p>
</div>

![桌面实拍：日历、指针钟、唱片机和便签挂在桌面上](website/assets/hero.webp)

---

## 简介

桌面图标乱，想收一收；桌面又太素，想弄好看点。这两件事通常要装两个工具，DeskOrder 把它们做在了一起：分区负责收纳，磁贴、液态玻璃、挂件和快捷栏负责好看。

- 分区和美化二合一，装一个软件就够
- 样式调好存成预设卡，别的分区、面板、挂件一键套用
- 图标只记录文件路径：文件不搬家，删图标也不动文件

## 效果预览

<table>
  <tr>
    <td width="50%"><img src="website/assets/zones.webp" alt="分区特写：常用工具收在一个分区里" /></td>
    <td width="50%"><img src="website/assets/widgets.webp" alt="日历、指针钟、唱片机和便签" /></td>
  </tr>
  <tr>
    <td colspan="2"><img src="website/assets/glass.webp" alt="八种液态玻璃材质样张" /></td>
  </tr>
  <tr>
    <td width="50%"><img src="website/assets/panel.webp" alt="快捷面板" /></td>
    <td width="50%"><img src="website/assets/japanese.webp" alt="日语界面：设置页全部翻译为日本語" /></td>
  </tr>
  <tr>
    <td colspan="2"><img src="website/assets/market.webp" alt="插件市场：指针面盘与日语语言包" /></td>
  </tr>
</table>

## 核心功能

### 分区与磁贴

透明分区浮在桌面上，文件拖进去就归类。网格排列、自由摆放、吸附对齐都行，多块屏幕也照顾得到。想更清爽就把分区切成磁贴：标题栏收掉，只留图标，双击直达。

图标只是原文件路径的引用：不复制、不移动、不改名，删掉图标文件还在原处。

### 液态玻璃

八种材质预设，一键换一种桌面质感。模糊、着色、光度都能调，调好的配方存进预设卡。背板有两种渲染方式：DWM 方案交给系统实时模糊，动态壁纸也跟着动；壁纸采样按真实像素半径自己算，模糊手感和材质细节更完整。

### 桌面挂件

指针钟、日历、便签、唱片机四种挂件，钉在桌面层，不挡应用窗口。便签可以绑全局热键，日历的待办到点弹托盘提醒，时钟的指针样式还能换成外观包里的面盘。

### 播放器

桌面上的「正在播放」有两种形态：一排跟着音乐跳动的律动条，或者转着专辑封面的黑胶唱片机。曲名、封面、主色自动读取；没接入系统媒体会话的播放器也能认出来。

### 快捷栏与快捷面板

快捷栏是桌面层上的一条胶囊 Dock：常用应用排成一行，悬停放大、图标倒影、开始按钮、三态开关都有。快捷面板一个热键呼出，分区卡片、文件搜索、新建文档和文件夹都收在一处。

### 插件市场

语言包、外观包、桌面组件都能在市场里安装、更新和卸载。官方已上架 3 个插件，包括「指针面盘 · 经典四式」和「日语（全量翻译）」——日语包覆盖宿主 1143 条词条，100% 译出，装上切一下就换语言。

插件范围和写法见社区仓库 [DeskOrder-Plugins](https://github.com/Three-Freezen/DeskOrder-Plugins)。

> ⚠ 插件全部由社区制作，官方只维护索引、不做代码审核。安装即代表你把当前用户权限交给它，请自行判断风险。

## 下载与安装

系统要求：Windows 10 1809（build 17763）及以上，64 位。软件自带运行时，不需要另外安装 .NET。

- **安装版** DeskOrder-win-Setup.exe：向导安装，之后可以在设置里一键升级
- **便携版** DeskOrder-win-Portable.zip：解压即用

命令行下载（PowerShell，直接拉取最新版）：

```powershell
# 安装版
irm https://github.com/Three-Freezen/DeskOrder/releases/latest/download/DeskOrder-win-Setup.exe -OutFile DeskOrder-win-Setup.exe

# 或便携版
irm https://github.com/Three-Freezen/DeskOrder/releases/latest/download/DeskOrder-win-Portable.zip -OutFile DeskOrder-win-Portable.zip
```

也可以到 [Releases 页面](https://github.com/Three-Freezen/DeskOrder/releases)手动下载。升级时打开「设置 → 检查更新」，下载完自动重启安装，配置不会丢。

默认用户数据在 `%APPDATA%\DesktopZones`；便携版的数据留在安装目录的 `Data\` 里，升级和卸载都不会删。

## 技术概要

- Windows 原生桌面应用：C# / WPF / .NET 10，自包含发布，系统里有没有 .NET 都能跑。
- 分区与挂件驻留桌面层：壁纸之上、普通窗口之下，不挡应用。
- 玻璃背板支持 DWM 与壁纸采样两种渲染方案，设置里随时切换。
- 配置是 JSON，默认存在 `%APPDATA%\DesktopZones`，全部留在本地，不上传。
- Apache-2.0 开源，官网：[three-freezen.github.io/DeskOrder](https://three-freezen.github.io/DeskOrder/)。
- 从源码构建：`dotnet build` 构建，`dotnet run` 运行，`dotnet publish DesktopZones.csproj -c Release -r win-x64 --self-contained` 发布单目录；打包安装器用 `tools/pack.ps1`。开发期速查（构建、运行、自测开关、发版）见 [docs/dev/build-and-test.md](docs/dev/build-and-test.md)。

## 未来展望

- 播放器更多主题，以及「只跟音乐软件」的按应用采集
- 性能继续优化

更新记录见 [Releases](https://github.com/Three-Freezen/DeskOrder/releases)。

## 许可证

[Apache License 2.0](LICENSE) · Three-Freeze

自 v1.0.19 起采用 Apache-2.0；更早版本为 MIT。

---

> **图片版权说明**：本项目展示图片（桌面与界面截图）中出现的图标、壁纸、字体等素材，版权均归原作者所有；如有侵权，请在 [Issues](https://github.com/Three-Freezen/DeskOrder/issues) 页面提出。
