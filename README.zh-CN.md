<div align="center">
  <img src="assets/dryline-icon.png" width="104" alt="Dryline">
  <h1>Dryline</h1>
  <p>把几张截图挂在屏幕上沿。写到哪一步，就把要用的那张拖进文档。</p>
  <p><strong>Windows 10/11 x64 · 本地存储 · 离线 OCR · 无账号无遥测</strong></p>
  <p><a href="README.md">English</a> · 简体中文 · <a href="https://github.com/issacsmit/Dryline/releases">下载 v0.1.0</a></p>
</div>

https://github.com/user-attachments/assets/f7d9e7d6-1f20-4303-a39b-d9207e470e06

<p align="center"><sub>框选放大镜截图、顶边唤出晾衣绳、大图预览、置顶悬浮贴图与拉断绳子整批清理。</sub></p>

## 它解决什么问题

连续截下几张图时——报错弹窗、配置页面、参考界面——实际往文档里贴的顺序，往往和截图顺序相反。Dryline 把刚截好的图片挂在屏幕顶边一条可收放的晾衣绳上；写到哪一步，鼠标停到顶边中央拉下来，直接把需要的那张拖进编辑器，不用翻找文件夹，也不打断当前窗口的输入焦点。

基于 C#、.NET 10 与 WPF 为 Windows 原生打造。

## 特性

- **不抢焦点的顶边晾衣绳**：鼠标停在屏幕顶边中央（或按 `Ctrl+Alt+T`）即可拉下历史截图；点击卡片之间的空白区域会直接穿透操作下方窗口并收起绳子
- **内置快速框选截图（`Alt+A`）**：跨屏即时冻屏，拖动前按 `Space` 切换窗口吸附、拖动中按住 `Space` 移动选区，内置像素放大镜并支持按 `C` 复制 HEX 色值
- **兼容你现有的截图习惯**：截图文件夹监听与剪贴板图片收录为独立可选项（默认均关闭），随时可在系统托盘暂停或恢复
- **顺手的物理卡片交互**：单击即复制，双击无边框大图预览，长按悬浮为置顶贴图（滚轮缩放、`Ctrl+滚轮` 调透明度），支持固定防淘汰与拉断绳子整批清理（可撤销）
- **本地离线 OCR 搜索（`Ctrl+Alt+K`）**：后台调用 Windows OCR 识别图片文字（优先跟随系统语言顺序），搜索结果按 `Enter` 直接复制首条命中并收起
- **外观与语言自适应**：自动跟随 Windows 浅色 / 深色主题与简体中文 / 英文界面
- **收起零开销**：收起时 0 FPS 渲染；无账号、无云同步、无使用统计

## 下载（预览版）

- **最新版本**：[GitHub Releases（`v0.1.0`）](https://github.com/issacsmit/Dryline/releases)
- **支持系统**：Windows 10（19041+）与 Windows 11 **x64**。本预览版暂不提供或验证 ARM64 构建。
- **开箱即用**：`Dryline-0.1.0-win-x64.zip` 与 `Dryline-0.1.0-win-x64.exe` 已内置 .NET 10 桌面运行时，无需另装运行库。

> [!NOTE]
> **预览版说明**
> - GitHub Releases 提供的预览版 EXE 目前**尚未进行代码签名**，首次运行可能会触发 Windows SmartScreen 提示；请对照发布页的 `SHA256SUMS.txt` 校验文件完整性。
> - 本地文字搜索调用 `Windows.Media.Ocr`，需要系统已安装对应的 Windows OCR 语言包。微软官方将该 API 的支持目标限定为打包应用，非打包 EXE 在部分系统配置下不保证 OCR 可用（不影响截图、拖放与贴图功能）。

## 快速上手与常用手势

1. 启动 Dryline 后，点击 **截一张**（或按 **Alt+A**）框选区域，图片会自动挂到顶部的晾衣绳上。按 **Esc** 或右键取消。
2. 再截一张。将鼠标移到屏幕顶边中央稍停（或按 **Ctrl+Alt+T**）拉下绳子，取回刚才第一张截图。
3. **单击**卡片直接复制，**双击**预览大图，**长按**悬浮置顶对照，或直接**拖拽**到文档、浏览器、聊天窗口与资源管理器中。

| 想做的事 | 入口 / 手势 |
| --- | --- |
| 选区截图 | `Alt+A`（拖动前按 `Space` 切换窗口吸附；拖动中按住 `Space` 移动选区；未框选时按 `C` 复制像素 HEX 色值） |
| 展开 / 收起晾衣绳 | 鼠标停在屏幕顶边中央、按 `Ctrl+Alt+T` 或单击系统托盘图标 |
| 搜索图片里的文字（本地 OCR） | `Ctrl+Alt+K`（搜索结果按 `Enter` 直接复制第一张命中图并收起） |
| 复制图片 | 单击卡片 |
| 预览大图 | 双击卡片，或悬停卡片按 `Space`（按 `Esc` / `Space` / 点背景关闭） |
| 置顶悬浮贴图（Hold） | 长按卡片或右键 → **置顶贴图**（滚轮缩放，`Ctrl+滚轮` 调透明度） |
| 固定到左侧（防自动淘汰） | 右键卡片 → **固定到左侧** |
| 多选批量操作 | `Ctrl+单击` / `Shift+单击`，支持批量拖出或移除 |
| 移除单张 / 批量清空未固定图 | 中键卡片移除单张；拉住卡片之间的绳段向下拉断，松手清掉全部未固定图 |
| 撤销上次移除或取消固定 | 右键托盘图标 → **撤销上次操作**（或晾衣绳有焦点时按 `Ctrl+Z`） |
| 导出独立 PNG 副本 | 右键卡片 → **另存为…** |
| 偏好设置 / 暂停外部收录 / 退出 | 右键系统托盘图标 |

*提示*：晾衣绳展开时按 `Alt+A` 会把绳子和卡片一起截进去；只想截下方内容时先按 `Ctrl+Alt+T` 收起。

## 隐私与本地数据

Dryline **完全在本地运行**，没有账号、没有云同步、没有使用统计或遥测。

- **外部来源默认关闭**：截图文件夹监听和剪贴板图片收录初始均为关闭状态，可在首次设置或偏好设置中分别开启，并随时通过托盘菜单暂停/恢复。开启剪贴板监听时会尊重 Windows 隐私排除标记。
- **本地保留策略**：默认跨重启保留最近 **24 张未固定图片**（可在设置调整至 `48` 或 `不限`）以及全部已固定图片。超出容量或主动移除时，Dryline 只把自身管理的图片副本送入 **Windows 回收站**。需要长期留存请使用 **另存为…**。
- **存储位置**：非打包版本将托管图片、本地 OCR 索引（`index.json`）、设置（`settings.json`）与轮转日志（`logs\`，保留 7 天）保存在 `%LOCALAPPDATA%\Dryline`。
- **清空历史与完整卸载**：
  - 在 **托盘右键 → 偏好设置 → 本地数据与卸载 → 清空本地历史…** 中，可一键永久清除 Dryline 管理的全部截图副本（含已固定图）、OCR 索引与备份，并关闭所有贴图窗口（绝不触碰系统回收站、你的原截图目录或已另存的副本）。
  - 在 **托盘右键 → 偏好设置 → 卸载 Dryline…** 中，可自动关闭开机自启、彻底删除 `%LOCALAPPDATA%\Dryline` 目录并定位到 `Dryline.exe`，删除该单文件即可完成完整卸载。

## 从源码构建

需要 Windows 10（19041+）或 Windows 11（x64）以及 [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)。

```powershell
.\scripts\build.ps1 -Configuration Release
.\scripts\test.ps1 -Configuration Release -NoBuild
.\scripts\run.ps1 -Configuration Release
```

生成无需另装运行时的自包含单文件（输出至 `publish\Dryline-win-x64\Dryline.exe`）：

```powershell
.\scripts\publish.ps1 -Runtime win-x64 -SelfContained
```

贡献指南与项目结构见 [CONTRIBUTING.md](CONTRIBUTING.md)，隐私边界与安全漏洞私密报告入口见 [SECURITY.md](SECURITY.md)。

## 许可证与致谢

Dryline 采用 [MIT 许可证](LICENSE) 开源。

顶边晾衣绳交互灵感源自 macOS 应用 [Tendedero](https://github.com/alejandrobujan/tendedero)。相关版权与边界说明见 [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)。
