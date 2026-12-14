<p align="center"><img src="src/Verso.App/Assets/Verso.png" width="72" alt="Verso"></p>
<h1 align="center">Verso · 译书工作台</h1>
<p align="center">把一本 EPUB 从初译带到定稿。逐段对照，统一译名，保留原书结构。</p>
<p align="center"><a href="https://github.com/Smash64/Verso/releases/tag/v0.2.6-mac-preview.1">下载安装包</a> · <a href="#从导入到定稿">使用流程</a> · <a href="docs/Windows.md">Windows 详细手册</a> · <a href="https://github.com/Smash64/Verso/actions">自动化验证</a></p>

![Verso macOS 对照工作台，左侧章节，中间法语原文，右侧简体中文译文](docs/images/mac-workbench.png)

*macOS 客户端实拍。示例书中已有两段译文，第三段留空等待补译。鼠标移到段落上可以保留原文、重译、审校或查看历史。*

## 下载与安装

| 设备 | 下载 | 安装 |
| --- | --- | --- |
| Apple 芯片 Mac · macOS 14 起 | [ARM64 DMG](https://github.com/Smash64/Verso/releases/download/v0.2.6-mac-preview.1/Verso-0.2.6-macOS-arm64.dmg) | 打开磁盘映像，把 Verso 拖至 Applications |
| Intel Mac · macOS 14 起 | [x64 DMG](https://github.com/Smash64/Verso/releases/download/v0.2.6-mac-preview.1/Verso-0.2.6-macOS-x64.dmg) | 同上 |
| Windows x64 | [自带运行库的 ZIP](https://github.com/Smash64/Verso/releases/download/v0.2.6-mac-preview.1/Verso-0.2.6-win-x64-portable.zip) | 解压到独立文件夹，启动 `Verso.exe` |
| 已安装 .NET 10 Desktop Runtime 的 Windows x64 | [精简 ZIP](https://github.com/Smash64/Verso/releases/download/v0.2.6-mac-preview.1/Verso-0.2.6-win-x64.zip) | 解压后保留同目录文件 |

**Mac 版为预览版。** 在「关于本机」中看到 Apple M 系列芯片时选 ARM64。两个 DMG 均内置运行库，使用本地临时签名，尚无 Apple Developer ID 签名和公证。系统可能阻止首次打开。请核对[文件校验值](https://github.com/Smash64/Verso/releases/download/v0.2.6-mac-preview.1/SHA256SUMS.txt)，只安装来自本仓库并且确认可信的版本。

## 从导入到定稿

### 1　选书与翻译

在书库中导入一本或多本 EPUB。双语书会尝试自动拆分。先核对原文和译文的方向，再选目标语言。切换目标语言后，其他语言的译文仍保留在原来的版本中。

在「设置」中登录 ChatGPT、填写兼容 API，或指定已安装的 Antigravity CLI。获取模型列表后选择可用模型。建议先试译一章，检查人名和术语。整书任务会跳过已有译文，按段落保存结果，意外中断后可在「任务」继续。

![Windows 书库中的导入、搜索和翻译入口](docs/images/library.png)

### 2　逐段审校

两种语言按段落对齐。点击译文直接修改，用 ⌘S 或 Ctrl+S 保存。书名、题献等需要保留的段落可以选「保留原文」。遇到疑似异常时，先对照数字和专有名词，再从历史版本或重译候选中选择。

![Windows 版的章节导航与对照编辑](docs/images/workbench.png)

### 3　统一词汇与文风

AI 编写会从原文和已有译文中提取需要统一的名称、术语和短语。自动生成的词汇表会保存到本地。修改译名后，用「全部应用」处理已译章节。匹配会参考原文和已知旧译名，无法确定的对应关系仍需人工核对。

![Windows 词汇表，左侧为分类，中间为词条，右侧显示译名和书中语境](docs/images/glossary.png)

### 4　导出 EPUB

原文、译文、词汇对照表和文风可分别勾选。双语版可设原文或译文优先，主文可放大。词汇表和文风作为附录导出。在阅读器中检查目录、脚注和长段落后再分发。

## 平台与数据

- Windows 使用 WPF。macOS 使用 Avalonia，共用 `Verso.Core` 的 EPUB 解析、段落版本、翻译校验、词汇筛选和导出逻辑。
- Mac 版支持多书任务、整书和章节补译、书签、候选译文、文风与词条管理。任务依次启动，单个翻译任务可并行处理多个段落。
- Mac 工作区位于 `~/Library/Application Support/Verso/`。密钥通过系统钥匙串保护。跨设备建议导出双语 EPUB 后重新导入，重新配置 AI 账户。EPUB 不包含本地任务和全部修改历史。
- 人工编辑与导出可离线进行。使用 AI 时会向所选服务发送相关原文、参考译文、术语或文风。费用、可用模型与额度取决于所选服务。请仅处理有权使用的书籍。

| 功能 | Windows | macOS 预览版 |
| --- | --- | --- |
| 书库 | 拖放、文件选择、多书任务 | 文件选择、多书任务 |
| 阅读 | 全屏、分页、自动滚动 | 全屏、双语同步滚动 |
| 翻译范围 | 多选章节和段落、整书 | 整书、单章、单段、目录书签 |
| 词汇 | 细分类、候选管理、批量操作 | 名称、术语、短语、单条编辑、全部应用 |
| 偏好设置 | 主题、界面语言、数据位置、托盘 | 简体中文、固定主题和工作区 |

## 预览版实测

| 安装包 | 验证记录 | 界面 |
| --- | --- | --- |
| Apple 芯片 | [交叉构建与架构核验](https://github.com/Smash64/Verso/actions/runs/49335846742/job/151817317307) · [按 SHA-256 核对 DMG 并在 Apple 芯片启动](https://github.com/Smash64/Verso/actions/runs/49338331682/job/151838746161) | [工作台](docs/images/mac-arm64.png) |
| Intel Mac | [挂载 DMG 并启动客户端](https://github.com/Smash64/Verso/actions/runs/49332144041/job/151803957494) | [工作台](docs/images/mac-workbench.png) |
| Windows x64 | [核心验证与两种 ZIP 构建](https://github.com/Smash64/Verso/actions/runs/49332144041/job/151803958640) | [书库](docs/images/library.png) · [词汇表](docs/images/glossary.png) |

部分合并构建中，Apple 芯片任务因运行环境容量不足被取消。上表链接到各自完成的任务。两个 Mac 版本均从只读挂载的磁盘映像启动，导入测试书、保存译文、重新打开数据库、导出双语 EPUB 并重新导入。未使用个人账户发起付费翻译。

## 从源码构建

安装 .NET 10 SDK 后，在仓库根目录运行。macOS 打包脚本按当前 CPU 架构构建。

```sh
dotnet run --project tests/Verso.OfflineChecks -c Release
# macOS
dotnet run --project src/Verso.Mac -c Release
bash Publish-Mac.sh
```

```powershell
# Windows
dotnet run --project src/Verso.App -c Release
./Publish-Windows.ps1
```

生成文件在 `artifacts/`。离线检查使用合成书籍和模拟服务响应。Mac 构建还会测试钥匙串读写、校验 DMG、挂载并运行其中的客户端，验证导入、编辑、重开与双语导出。页面截图均来自测试书，不含用户书库。
