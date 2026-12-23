# QuickVoice

[English](README.md) | **简体中文**

极简 Windows 长按语音输入小工具，接入阿里云百炼（DashScope）ASR。零 NuGet 依赖，不注册 Windows IME/TSF 输入法，与微软拼音、搜狗、小狼毫零冲突。

## 核心特性

- **纯粹长按即说**：在任意输入框**长按右 `Ctrl`** 开始录音，**松开**停止并自动粘贴上屏；其他任何按键都不会打断或取消录音。
- **不吞首字**：常驻 16kHz PCM16 内存环形缓冲（默认 `250ms` 预录音，**完全不写硬盘**）。
- **动态自定义模型列表**：托盘右键菜单直接读取 `config.json -> models`，支持自定义显示名称、悬停价格/特点说明，以及为单个模型单独覆盖 `ws_url` 和 `api_key`。
- **自适应深浅色主题**：悬浮状态条与托盘右键菜单实时跟随 Windows 深色 / 浅色模式。
- **中英文界面**：托盘菜单支持 `自动` / `中文` / `English` 实时切换（代码、注释与日志全部为英文）。
- **轻量且稳定**：含全局异常兜底、松键丢失自动恢复、**静音检测防误压**（只要在说话就不会被强行打断）、2 MB 自动轮转日志，以及任务计划程序开机自启与崩溃自动重启。

## 快速开始

1. 复制 `config.example.json` 为 `config.json`（或直接修改现有 `config.json`），填入你的百炼 `api_key`。
   - 也可以放在系统环境变量 `DASHSCOPE_API_KEY` 里（优先级高于 `config.json`）。
2. 运行 `QuickVoice.exe`。
3. 右键右下角托盘图标，可切换模型、语言、开机自启或重连麦克风。
4. 编辑 `replace.txt`（一行一条 `错词=正词`），保存即自动生效，无需重启。

## 模型怎么选？（小白速查表）

| 模型 ID | 适合谁 / 特点 | 边说边蹦字 | 预估单价（/小时） | 每月 5 小时 | 松手延迟* |
| --- | --- | --- | --- | --- | --- |
| `qwen-audio-3.1-asr-flash-message` | **默认首选**：**最便宜**，专门针对语音输入法优化，自带去「嗯啊」口水词润色 | 否（松手一次出整句） | **约 ¥0.29** *(实测约 12 tok/s)* | **约 ¥1.45** | **约 380 ms** |
| `fun-asr-realtime-2026-02-28` | **极致速度 + 实时预览**：说话时悬浮条实时蹦字，方言与远场抗噪也强 | **是** | **¥1.19**（`¥0.00033/秒`） | **约 ¥5.94** | **约 260 ms** |

*\*以上数据来源于本机实测，不作为最终结果保证，实际延迟与用量可能因网络和语音内容而异。*

> 提示：百炼控制台里旧的 `qwen3-asr-flash*` 系列已标记即将下线，不建议再选用。  
> 如需接入其他兼容双工 WebSocket 协议的模型，直接在 `config.json` 的 `models` 数组里追加一项即可，重启后会自动出现在托盘菜单中（鼠标悬停可看到 `description` 说明）。

## 配置说明（`config.json`）

完整模板见 [`config/config.example.json`](config/config.example.json)：

| 字段 | 说明 | 默认值 |
| --- | --- | --- |
| `api_key` | 阿里云百炼 API Key（环境变量 `DASHSCOPE_API_KEY` 优先级更高） | `""` |
| `ws_url` | 加密 WebSocket 地址（强制要求 `wss://`） | `wss://dashscope.aliyuncs.com/api-ws/v1/inference` |
| `model` | 当前启用模型 ID（托盘切换时自动更新） | `qwen-audio-3.1-asr-flash-message` |
| `models` | 托盘可选模型列表（`id`、`name`、`description`、可选 `ws_url`、可选 `api_key`） | 内置 2 个默认模型 |
| `hotkey` | 长按语音快捷键（见下方对照表） | `RControlKey` |
| `language` | 界面语言：`auto`（跟随系统）、`zh` 或 `en` | `auto` |
| `hold_threshold_ms` | 短按防误触阈值（`30–600` ms） | `120` |
| `pre_roll_ms` | 内存预录音缓冲时长（`0–1000` ms） | `250` |
| `restore_clipboard` | 粘贴后是否自动恢复原剪贴板文本（仅在未发生变化时恢复） | `true` |
| `clipboard_restore_delay_ms` | 恢复剪贴板前的等待时间（`80–1000` ms） | `180` |
| `max_silence_seconds` | 连续静音多少秒后自动停止（防误压；只要在说话就绝不打断，`0` 为关闭） | `20` |

## 快捷键对照表（`hotkey` 英文名）

`hotkey` 需填写 Windows Forms `Keys` 枚举的英文名：

| 物理按键 | `hotkey` 写法 | 说明 |
| --- | --- | --- |
| 右 `Ctrl` | `RControlKey` | **推荐默认**，几乎不与软件冲突 |
| 左 `Ctrl` | `LControlKey` | 可用；`Ctrl+C/V` 等组合键仍会自动放弃录音 |
| 右 `Shift` | `RShiftKey` | 可能与微软拼音切换中英文冲突 |
| 左 `Shift` | `LShiftKey` | 可能与微软拼音切换中英文冲突 |
| `F8` – `F12` | `F8`、`F9`、`F10`、`F11`、`F12` | 独立功能键，非常干净 |
| `Pause / Break` | `Pause` | 全尺寸键盘上的冷门神键 |
| `Scroll Lock` | `Scroll` | 几乎无软件占用 |
| `Insert` | `Insert` | 独立键 |
| `Caps Lock` | `Capital` | 松开后仍会切换大小写状态 |
| 菜单键 | `Apps` | 右 `Win` 和右 `Ctrl` 中间的键 |
| `Alt` 键 | `LMenu` / `RMenu` | **不推荐**：容易激活前台窗口菜单栏导致粘贴失效 |

## 网络提示

如使用代理软件，建议将 `dashscope.aliyuncs.com`（或 `*.aliyuncs.com`）设为直连规则以降低网络延迟。

## 编译与打包

运行 `.\scripts\build-all.ps1`，一次生成三个发布包到 `dist\` 目录：

- `dist\dotnet-fdd` — `.NET 10` 直出单文件（约 240 KB，需安装 `.NET 10` Desktop Runtime）
- `dist\dotnet-self-contained` — `.NET 10` 自包含压缩单文件（约 49 MB，无需安装环境）
- `dist\net48` — `.NET Framework 4.8`（约 85 KB，Win10/11 系统自带运行时；分发时需保留同目录的 `QuickVoice.exe.config`）

## 目录结构

```text
quick-voice/
├── src/QuickVoice/
│   ├── Program.cs                 # 入口与全局异常兜底
│   ├── App/                       # VoiceAppContext、DictationController、Config、Localization、ThemeSupport
│   ├── Audio/                     # winmm PCM16 采集与预录音环形缓冲
│   ├── Asr/                       # DashScope 双工 WebSocket 客户端
│   ├── Platform/                  # 全局热键、粘贴注入、任务计划、net48 兼容层
│   └── UI/                        # TrayController 与不抢焦点的 StatusOverlay
├── config/                        # config.example.json 与 replace.txt
├── scripts/                       # build-all.ps1 与 uninstall.ps1
└── .github/workflows/             # CI 自动构建与发布工作流
```

## 隐私与日志

- 不向硬盘保存录音；未按住热键时不会上传任何音频数据。
- 按住热键时，音频仅通过加密 `wss://` 从本机直连你配置的 ASR 服务（默认阿里云百炼），使用你自己的 API Key。
- 本项目**不收集任何遥测、统计或个人数据**，也不会向开发者或任何未配置的第三方传输任何数据。
- `quick-voice.log`（超过 2 MB 自动轮转）仅保存在本机，只记录运行状态、耗时、Token 用量与错误信息，绝不记录 API Key 或识别出的文本内容。

## 代码签名政策（Code Signing Policy）

Free code signing provided by [SignPath.io](https://signpath.io/), certificate by [SignPath Foundation](https://signpath.org/).（申请中；获批后，由 GitHub 官方托管环境构建的 Release 安装包将通过 SignPath 自动签名。）

### 团队角色

- **作者 / 提交者（Committers）**：[@rio-csharp](https://github.com/rio-csharp)
- **代码审核（Reviewers）**：[@rio-csharp](https://github.com/rio-csharp)
- **签名审批（Approvers）**：[@rio-csharp](https://github.com/rio-csharp)

所有仓库管理员均启用 GitHub 双因素认证（MFA）。

## 卸载清理

1. 先在托盘菜单取消勾选 **开机自启**（会自动删除 `QuickVoice` 计划任务），退出后直接删除文件夹即可。
2. 或者直接运行 `.\scripts\uninstall.ps1`（加 `-RemoveFolder` 会连同目录一起清理）。

## 许可证

[MIT](LICENSE)
