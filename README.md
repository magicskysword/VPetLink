<p align="center">
  <img src="mod/icon.png" width="128" alt="VPetLink 萝莉链接">
</p>

<h1 align="center">VPetLink · 萝莉链接</h1>

<p align="center">
  <strong>给你的 AI 会话添一双小短腿。</strong>
</p>

<p align="center">
  <a href="#主要功能">主要功能</a> · <a href="#小小萝莉斯图鉴">动图一览</a> · <a href="#安装与绑定">快速开始</a> · <a href="docs/guide.md">使用指南</a> · <a href="#从源码构建">从源码构建</a>
</p>

**VPetLink** 是 [虚拟桌宠模拟器 VPet](https://github.com/LorisYounger/VPet) 的 Windows 插件。它让桌宠同时关注多个 AI 编程助手。主宠照看全局，每个会话和子代理都可以化身为一只小小萝莉斯。

当 Codex 在改代码、OpenCode 在跑测试，你瞥一眼桌角，就知道谁还在忙、谁已经收工、谁正举着小问号等你拿主意。

![Codex 和 OpenCode 先后开工，两只小小萝莉斯分别跟随各自的会话，一项任务完成后另一项继续运行](docs/images/assistant-work.gif)

## 主要功能

- **[多 Agent 联动](docs/guide.md#支持的-agent)**　一只桌宠可以同时连接 Codex、Claude Code、Antigravity、OpenCode V2 和 DeepSeek Harness。养了好几只桌宠，也可以让她们各管一组。
- **[会话分身](docs/guide.md#小小桌宠的任务)**　小小萝莉斯会提醒你处理审批或补充输入，也会带来任务完成或失败的消息。悬停可看会话标题，点击可唤回应用，部分客户端还能直接跳到对应会话。
- **[陪伴与助手模式](docs/guide.md#联动与动画)**　陪伴模式下，桌宠照常玩耍，偶尔用动作捎来消息。助手模式下，她会跟着任务开工，在游戏里赚取收益。多个会话共用一份工作计时，只要还有任务在跑，她就会继续工作。
- **[桌宠对话](docs/guide.md#桌宠对话)**　问问萝莉斯「还有哪件事在等我？」或是接着聊昨天没讲完的故事。每只桌宠都有独立的人格、对话记录和记忆。

## 小小萝莉斯图鉴

拖动主宠时，小家伙们会一个接一个地追上来。跑得快的已经在脚边站好了，慢半拍的才刚刚起步。就算今天没开会话，也偶尔会有几只来串门。

| 各自认领一个任务 | 绕到背后，偷偷超车 |
| :---: | :---: |
| ![悬停查看主会话和子代理的任务标题与状态](docs/images/task-labels.gif) | ![两只小小萝莉斯绕着主宠脚边一前一后地跑](docs/images/orbit.gif) |
| **两只摇绳，一只跳，少一只都不行！** | **一、二，拉——哎哟！** |
| ![两只小小萝莉斯摇绳，中间的伙伴连跳六下](docs/images/jump-rope.gif) | ![四只小小萝莉斯分队拔河，输的一边一屁股坐下](docs/images/tug-of-war.gif) |
| **副歌一到，一起蹦！** | **挤一挤，刚好放下两床小被子** |
| ![小小萝莉斯跟着主宠踏步、举手连跳，身边飘出彩色音符](docs/images/dance.gif) | ![两只小小萝莉斯挨着主宠，各自拉起小被子睡觉](docs/images/bedtime.gif) |

还藏着彩球接力、叠罗汉和小火车。想一次看个够，可以直接用[本地预览](docs/guide.md#小小桌宠)点播动画，无需连接 Agent，也不消耗模型额度。

## 安装与绑定

支持 Windows 版 VPet，界面随游戏语言切换，提供简体中文、繁體中文、English 和日本語。

1. 通过 Steam 创意工坊订阅，或将[从源码构建](#从源码构建)的安装包解压到游戏的 `mod/` 目录。手动安装时应能看到 `mod/VPetLink/info.lps`。
2. 在 VPet 的 MOD 管理中启用「萝莉链接」，允许加载代码插件并重启游戏。
3. 打开 **自定 → 链接设置 → 联动**，绑定本机 Agent。使用 Codex 钩子时，请按[连接指引](docs/guide.md#codex-钩子)完成信任确认。

桌宠对话与任务联动可以独立使用。发送对话会消耗所选服务的额度。会话标题可能包含首条消息，是否让主 Agent 看到标题由你决定。[了解对话与记忆的共享范围](docs/guide.md#记忆与对话窗口)

> [!IMPORTANT]
> **卸载或退订前，请先在「链接设置 → 清理」移除钩子和 DeepSeek Harness 桥接。** 直接退订会保留外部客户端的配置。[清理步骤](docs/guide.md#检查和清理) · [已经退订怎么办](docs/guide.md#已经退订时)

## 从源码构建

在 Windows 上安装 .NET 8 SDK 或更高版本，在仓库根目录运行以下命令。

```powershell
dotnet build VPetLink.sln -c Release
```

构建会生成完整安装包 `artifacts/VPetLink/VPetLink-<版本>.zip`，内含主插件、钩子转发器和 DeepSeek Harness 桥接。开发时可直接复制 `artifacts/VPetLink/mod/VPetLink/` 到游戏的 `mod/` 目录，使用[隔离存档](docs/guide.md#开发隔离)试用。

[主插件源码](src/VPetLink) · [插件清单与图标](mod) · [钩子转发器](tools/VPetLink.Hooks) · [DeepSeek Harness 桥接](tools/DeepSeek.VPetLink) · [行为包开发](docs/guide.md#开发行为包)

## 许可与素材

原创代码采用 [Apache License 2.0](LICENSE)。

小小萝莉斯和演示动图均基于虚拟主播模拟器制作组提供的 [VPet 官方素材](https://github.com/LorisYounger/VPet) 二次创作而成。详见[素材与第三方声明](THIRD_PARTY_NOTICES.md)。
