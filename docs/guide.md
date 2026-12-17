# VPetLink 使用指南

[返回首页](../README.md) · [安装与绑定](../README.md#安装与绑定) · [Codex 钩子](#codex-钩子) · [桌宠对话](#桌宠对话) · [小小桌宠](#小小桌宠) · [版本与存档](#版本与存档) · [检查和清理](#检查和清理)

## 支持的 Agent

安装钩子以及为 Claude Code 或 Antigravity 打开新的桌宠对话窗口时，插件会在后台运行本机转发器自检。自动检查当前架构的 `DOTNET_ROOT` 变量、通用 `DOTNET_ROOT`、系统安装目录和 `PATH` 中的运行时。首选环境无法启动或超时会继续尝试其他路径。

| Agent | 连接方式 | 使用说明 |
| --- | --- | --- |
| [Claude Code](https://code.claude.com/docs/en/agent-view#list-sessions-as-json) | 本机 CLI | 需要 PATH 中的 `claude.exe` 或 `claude.cmd` 支持 `agents --json`。读取 CLI 可见的会话，活跃时每 4 秒、空闲时每 9 秒查询一次。后台任务有明确的完成和失败状态，交互会话转空闲时只收工。此来源提供会话级状态。 |
| [OpenCode V2](https://opencode.ai/docs/build/api/) | 本机共享服务 | 自动发现已运行的服务，订阅事件，重连时读取活跃会话并每 30 秒校准。独立的无认证服务可在连接设置中填本机 HTTP 回环地址并点击「应用并绑定」。 |
| [Antigravity](https://antigravity.google/docs/hooks/) | 全局钩子 | 同意后在 `~/.gemini/config/hooks.json` 添加 `vpetlink` 分组。应用 2.38.0+、CLI 1.5.22+ 可按根会话归并。等待提示对应 `ask_question`。桌宠重启后从下次事件恢复联动。 |
| [DeepSeek Harness](https://github.com/deepseek-ai/deepseek-harness/blob/master/apps/desktop/README.md#bundled-command-runtime) | 本机状态插件 | 桌面版先初始化并完全退出（包括托盘），点击「绑定」会自动查找桌面版。手动定位时选安装目录中的 `DeepSeek Harness.exe`。使用 npm 版时在连接设置中勾选 Web 配置。已装插件可以只绑定。重启客户端生效。卸载或移动萝莉链接前请先在「清理」页卸载状态插件。 |
| [Codex](https://learn.chatgpt.com/docs/hooks) | 用户级钩子或共享服务 | 桌面端、CLI 通用连接使用下方钩子流程。已接入 App Server 的客户端可以直接绑定对应服务。 |

### Codex 钩子

1. 点击 Codex 旁的「绑定」，确认通道、配置文件和转发工具路径。需要 .NET 8 或更新的运行时。
2. 在 Codex 设置中找到「钩子」，英文界面可搜索 Hook，命令行可用 `/hooks`。检查并信任当前通道的 VPetLink.Hooks.dll 命令。
3. 回到「联动 → Codex → 指引」，点击「检查绑定」。插件会自检转发器，并向本机 Codex 查询当前通道的钩子状态。确认后，下一次任务或工具事件可以验证实际接收情况。

打开链接设置、进入 Codex 指引或刷新「清理」页时，插件会通过本机 Codex 的 `hooks/list` 自动核对信任状态。检查不会发送对话或更改授权。每个通道单独统计，「清理 → 详情」可查看需要处理的项目。

| 提示 | 怎么处理 |
| --- | --- |
| 需重新信任 | 迁移转发器等操作会改变命令。在 Codex「设置 → 钩子」核对新路径，重新信任对应的 VPetLink 项目。 |
| 未信任或已停用 | 在 Codex 核对来源，信任或启用提示中的项目，回到指引再次检查。 |
| 信任状态未核实 | 本机查询超时、结果不完整或版本不兼容时，请直接在 Codex 中核对。 |

「绑定」将转发命令合并到当前用户的 `$CODEX_HOME/hooks.json`。未设置该环境变量时，Windows 使用 `%USERPROFILE%\.codex\hooks.json`。修改前保留带时间的备份。相同路径和通道可重复绑定。已配置转发器时可在「高级连接设置」中勾选「已有钩子，仅监听」。

独立转发器在 `%LOCALAPPDATA%\VPetLink\state` 下按通道维护快照，包括会话、回合、子 Agent 标识、状态、更新时间、开工信号和临时线程标记。游戏关闭时转发器也会记录状态变化。

- 桌宠重连时，收到明确开工事件的普通会话可恢复最近 30 分钟的运行状态。旧快照中缺少开工依据的运行记录只恢复最近 2 分钟。
- [Codex 钩子](https://learn.chatgpt.com/docs/hooks)明确报告会话文件路径为空时，联动只暂存该信号，连续 2 分钟未更新便过期。后续事件确认会话文件后再显示分身、统计工作。共享服务按线程的临时标记筛选。
- 仅靠工具事件补回的运行状态，超过 2 分钟没有新活动时收起。已确认开工的回合保留至结束或连续 30 分钟未更新。结束标记保留 30 分钟，用于识别迟到事件。
- [PermissionRequest](https://developers.openai.com/codex/hooks#permissionrequest) 也可能由自动审批处理。若 12 秒后仍没有后续事件，主宠会短暂显示「收到审批请求」，保持工作状态。新事件到达后更新，最迟在请求满 2 分钟后的下一次轮询收起，重启时只恢复运行状态。共享服务会根据客户端报告的等待状态显示「等你处理」。
- 若客户端异常退出后仍有残留，在「联动 → Codex → 指引 → 清理残留状态」核对 ID 和最近更新时间，选中对应记录后点击「清理选中状态」。同一通道的桌宠共享状态。清理只影响选中的联动记录，后续新回合照常显示。

### Codex 其他连接方式

| 方式 | 适用情况 | 设置 |
| --- | --- | --- |
| 本机共享服务 | 会话位于已启动的本机共享服务 | 游戏的 PATH 中需要有支持 `codex app-server proxy` 的 Codex CLI |
| 本机 WebSocket | 客户端已连接同一台本机 [App Server](https://learn.chatgpt.com/docs/app-server) | 填写已有服务的回环地址，例如 `ws://127.0.0.1:4500`，支持无需认证的本机端点 |
| 通用连接 · Codex 钩子（Hook） | 支持本地命令钩子的桌面端和 CLI | 默认通道是 `default`。已有转发工具时填写对应通道，勾选「已有钩子，仅监听」，再点击「应用并绑定」 |

共享服务和 WebSocket 只显示对应服务已加载的会话。若连接成功但工作时仍然空闲，先确认会话是否在同一个服务上。连接中断后插件会自动重试。

### 手动配置独立转发工具

1. 将 `artifacts/VPetLink.Hooks/VPetLink.Hooks-0.4.0.zip` 解压到固定目录。安装 .NET 8 或更新的运行时，在该目录执行以下命令生成配置片段。可把 `default` 改为独立通道名。

   ```powershell
   dotnet .\VPetLink.Hooks.dll --config default
   ```

2. 将输出的事件处理器按事件名合并到用户级 `$CODEX_HOME/hooks.json` 或受信任项目的 `.codex/hooks.json`，保留已有配置。工具使用绝对路径，移动后需重新生成片段。
3. 在 Codex CLI 的 `/hooks` 或桌面端的 Hooks 设置中检查并信任这些命令。详见 [Codex Hooks 文档](https://learn.chatgpt.com/docs/hooks)。
4. 在「高级连接设置」中选择「通用连接 · Codex 钩子（Hook）」，填写通道名，勾选「已有钩子，仅监听」，点击「应用并绑定」。

工具通过当前用户的本机命名管道转发事件名、会话、回合与子 Agent 标识。Hooks 从监听开始接收事件，等待提示依赖审批事件，完成提示表示收到回复结束事件。若需要区分任务失败或等待用户输入，优先使用共享服务或 WebSocket。

## 工作

「链接设置 → 工作」按桌宠存档保存。桌宠对话和向主 Agent 提供标题都可单独设置，初始关闭。

### 小小桌宠的任务

在「链接设置 → 小小桌宠」开启「鼠标悬停时显示任务」后，常态来访的小小桌宠显示「游荡中……」。任务分身的浮签显示 Agent 图标、标题和状态点。子代理的标题前有紫色分支图标。状态点蓝色表示运行，橙色表示等待，红色表示失败，绿色表示完成。标题可能包含首条消息。没有标题时优先显示成员 UUID 末 8 位，可对照「Codex → 指引 → 清理残留状态」里的编号。子代理优先显示自己的标题，点击跳转到所属根会话。

| 来源 | 标题 | 点击操作 |
| --- | --- | --- |
| Codex | 钩子模式每 2 秒检查[本机标题索引](https://github.com/openai/codex/blob/rust-v0.177.3/codex-rs/rollout/src/session_index.rs#L22-L32)末尾 4 MiB，子线程优先使用自己的名字。共享服务和 WebSocket 接收线程改名事件 | 用[官方深链](https://learn.chatgpt.com/docs/reference/commands#deep-links)打开对应线程 |
| Claude Code | 活跃时约每 4 秒更新本机会话列表中的名称 | 唤回 Claude 桌面窗口 |
| Antigravity | 开启标题且有活跃会话时，通过[本机 CLI 会话列表](https://antigravity.google/docs/cli/conversations/#listing-saved-conversations)匹配 UUID。每 10 秒最多查询一次，限列表前 50 项，未匹配到时显示编号 | 唤回桌面应用或 IDE |
| OpenCode V2 | 接收改名事件，约每 30 秒重新核对活跃会话元数据 | 用[桌面深链](https://github.com/anomalyco/opencode/pull/64180)定位会话，需客户端支持 |
| DeepSeek Harness | 桌面版和 Web 版各自配对。0.4.1 版状态插件接收[标题事件](https://github.com/deepseek-ai/deepseek-harness/blob/dsh-v0.3.0-rc.2/packages/session/session-title/src/index.ts#L275-L302)，每 4 秒核对现有会话标题 | 唤回桌面窗口 |

深链是否能定位到会话取决于客户端版本和当前账户。未注册对应协议时尝试唤回运行中的应用。

DSH 只显示编号时，在「清理」页核对对应客户端的配对状态和桥接版本。如果联动页持续提示「仅收到状态」，先完全退出对应客户端，再到「联动 → 高级连接设置」选择桌面版或 Web 配置，点「安装并绑定」后重启该客户端。两端可同时工作，升级时分别操作。只有已配对且桌宠需要标题时，桥接才按需查询标题。标题暂时不可用时会在后续心跳重试。

浮签使用 [Codex 应用图标](https://openai.com/index/introducing-the-codex-app/)、[Google Antigravity 彩色标志](https://antigravity.google/press/)与 [DeepSeek Harness Windows 托盘图标](https://github.com/deepseek-ai/deepseek-harness/blob/master/apps/desktop/resources/tray-windows.ico)。

### 桌宠对话

1. 选择主 Agent，编辑这只桌宠的人格并保存。主 Agent 与状态绑定分别配置。可用「恢复萝莉斯」载入内置人格。
2. 在「链接设置 → 工作 → 聊天栏接管方式」选择自动接管或仅在游戏设置中手动选择。每只桌宠独立保存。
3. 右键主宠，点标有 Agent 名称的头顶按钮展开对话。Ctrl + Enter 发送，Enter 换行。回复期间可停止等待。收起保留对话，点「新对话」可选择接上最后一组问答，或从空白对话开始。两种方式都可查阅记忆和历史。

**自动接管（默认）** 在开启桌宠对话后生效。插件记住原接口，在游戏加载完成后临时接管头顶聊天栏。关闭对话或切到手动模式会恢复原接口、原生聊天或原本的关闭状态。原接口缺失或无法辨认时，回到原生聊天选择器并提示重选。

在游戏设置里改用其他接口或关闭聊天栏会暂停自动接管，重启游戏后仍保留选择。在「工作」页点「恢复接管」可立即重新接入。

**仅在游戏设置中手动选择** 会沿用游戏的选择。需要使用桌宠对话时，在游戏「设置 → 系统 → 自定义聊天接口」选择「萝莉链接」。切换接管方式会保留当前草稿。

在人格框里点选插入 `{桌宠名}` 和 `{主人名}`，也可使用原版的 `{name}` 和 `{hostname}`。例如「你是{桌宠名}，活泼好奇，有自己的主见，也在意{主人名}的感受。」发送时按当前存档填入名字，留空时分别用「萝莉斯」和「主人」。改名后在下一次发言时更新人格，沿用原会话。自定义人格按模板原文保存。

| 主 Agent | 本机条件与工具范围 |
| --- | --- |
| Codex（实验性） | 依次检查 PATH 中的原生 `codex.exe`、npm 的 `@openai/codex` 安装和已注册的商店版。CLI 需支持 [App Server](https://learn.chatgpt.com/docs/app-server) 的[空执行环境](https://github.com/openai/codex/blob/rust-v0.177.3/codex-rs/app-server-protocol/src/protocol/v2/thread.rs#L150-L157)。工作页「检查 / 登录」优先复用本宠已有的 [ChatGPT 登录](https://learn.chatgpt.com/docs/auth)，首次使用需要浏览器授权。每个存档使用独立的 CODEX_HOME，通过系统凭据库保存登录。运行前核对本宠专用线程、只读沙箱、执行环境和扩展配置。 |
| Claude Code（本机订阅，默认） | 在本机原版 `claude.exe` 2.1.259+ 中用 `/login` 登录自己的 Claude 订阅，在「工作」页点「检查登录」并保存。点桌宠头顶的「Claude 订阅」发言，按[账号用量规则](https://support.claude.com/en/articles/15036540-use-the-claude-agent-sdk-with-your-claude-plan)消耗额度。额外用量取决于账号设置。 |
| Claude Code（Anthropic API） | 在「工作」页选择「Anthropic API（按量付费）」。启动游戏前在环境中配置自己的 `ANTHROPIC_API_KEY`，通过 [`--bare` 模式](https://code.claude.com/docs/en/headless#start-faster-with-bare-mode)调用，按 API 用量单独计费。 |
| Antigravity CLI（实验性） | 在官方 `agy.exe` 中登录。使用[双向流式对话](https://antigravity.google/docs/cli/headless/)和每个窗口专用的[自定义 Agent](https://antigravity.google/docs/subagents/)。CLI 需在接收输入前报告专用 Agent、工作目录、权限和完整工具列表，并连通本宠 MCP。检查失败会停止发送。CLI 可能保存本地会话，工具权限沿用官方服务的规则。 |
| OpenCode V2 | 绑定本机服务，可使用默认模型或指定模型。为本宠创建独立的[原生会话](https://opencode.ai/docs/build/api/#session)，发送前核对会话标识、目录、权限与[实时工具列表](https://github.com/anomalyco/opencode/blob/f938afaf78fb42923bfcff44ccb4c05875ccf6a3/packages/core/src/session/context-usage.ts#L256-L263)。工具由插件调度，搜索使用服务配置的搜索提供方。会话在 OpenCode 中可见，桌宠联动会跳过此会话。 |
| DeepSeek Harness（桌面版） | 完全退出 DSH，在「联动 → 高级连接设置」勾选「安装时启用桌宠对话」，点「安装并绑定」，再启动桌面版。登录并把默认模型设为 [DeepSeek Account](https://github.com/deepseek-ai/deepseek-harness/blob/dsh-v0.2.2-rc.5/packages/llm/llm-deepseek-account/README.md)。专用消息流使用轻量模式，调用消耗账号额度。 |

两种 Claude 模式都使用本机原版 CLI 的[受限模式](https://code.claude.com/docs/en/cli-reference)和当前窗口的专用 MCP。订阅模式在新窗口首次发言前检查 `claude auth status` 和当前 CLI 进程返回的订阅信息。若登录不明或存在[认证冲突](https://code.claude.com/docs/en/authentication#authentication-precedence)，发送会中止，输入框保留草稿。若游戏继承了 `ANTHROPIC_API_KEY`，请从未设置该密钥的环境启动游戏。

桌宠内对话在点击「发送」或按 Ctrl + Enter 时提交给主 Agent。Codex 通过 [App Server 动态工具](https://learn.chatgpt.com/docs/app-server#dynamic-tool-calls-experimental)调用同一套本宠工具，Claude Code 和 Antigravity 通过当前窗口专用的 stdio MCP 连接。OpenCode 与 DeepSeek 桌面对话由插件逐步调用桌宠工具。搜索能力取决于主 Agent 及账号。

### 对话代理

「工作 → 对话代理」按存档设置 Codex、Claude Code 和 Antigravity 对话的网络连接。检查登录使用当前选择，保存后从下次调用生效。OpenCode 和 DeepSeek Harness 由各自的本机服务管理外部连接。

- 系统代理为默认选项。Codex 使用 [Windows 系统代理](https://github.com/openai/codex/blob/rust-v0.177.3/codex-rs/features/src/lib.rs#L1797-L1811)，Claude Code 和 Antigravity 使用 [.NET 默认代理](https://learn.microsoft.com/en-us/dotnet/api/system.net.http.httpclient.defaultproxy)解析各自的服务地址。
- 指定代理可填写 `http://127.0.0.1:7890` 或 `127.0.0.1:7890`，地址只包含协议、主机和端口。Codex 的 WebSocket 连接建议使用支持 CONNECT 的 HTTP 代理。
- 「不使用代理」让对话进程直连。各模式都只调整插件启动的对话进程，联动与本机服务仍走原有连接。

聊天框会显示等待时长和当前步骤。Codex 报告[重试](https://learn.chatgpt.com/docs/app-server#errors)时会更新提示，单轮最多等待 3 分钟，可随时点「停止」。超时或停止时，若输入框为空则恢复本轮草稿。

### 模型和上下文

头顶栏向上展开聊天面板，上方放不下时优先借用角色两侧的空位。输入框下方可切换模型，选择会按存档和主 Agent 保存。

- Codex 读取本机 [App Server 模型列表和推理强度](https://learn.chatgpt.com/docs/app-server#list-models-modellist)，切换后下一轮在同一线程使用新选择。模型可用性以登录账号为准。
- Claude Code 和 OpenCode V2 从各自客户端读取模型列表。Claude Code 可选择客户端提供的推理强度。Antigravity CLI 可手动填写 `agy models` 中的 ID。DeepSeek Harness 跟随桌面端的模型。
- Claude Code 和 Antigravity 切换模型、OpenCode 切回默认模型时，下次发言开启新窗口，接上最近一组问答。
- 圆环标出上下文占比，悬停可看已用、剩余百分比和标记数量。Codex 使用最近一次请求的用量，Claude Code 使用客户端的窗口摘要，OpenCode 使用最近的实测输入和可用输入上限。缺少可靠读数时显示「—」。

### 记忆与对话窗口

在「链接设置 → 记忆」中调整各项参数。每只桌宠按存档在 `%LOCALAPPDATA%\VPetLink\pets` 下使用独立的 `work<存档标识>.pet` 工作区。成功问答和记忆保存在本机明文文件中。升级时自动迁移属于当前用户的旧设置，首次使用工作区时导入旧问答、记忆和笔记。旧目录保留，桌宠专用 Codex 可能需要重新登录。

- 首次发言时提供人格、当前时间、桌宠状态和活动。之后默认每隔 30 分钟在下一次发言时补充。饱食、饮水、心情、体力、健康、好感中任一项较上次采样变化超过 30 个百分点，且已间隔 10 分钟，也会补充。生病或康复会在下一条消息立即更新。桌宠可随时用 `get_pet_state` 获取最新值。
- Codex 优先恢复专用线程，重启游戏后也能续聊。上下文压缩后，下次发言会刷新状态。线程恢复与模型提示缓存分别由客户端和服务管理。
- 除 Codex 外，桌宠内对话默认空闲 60 分钟后换窗。Claude Code、Antigravity 在同一窗口中复用客户端进程，重启游戏或进程退出后另开窗口。Claude 订阅的缓存由客户端和服务管理。Claude API 默认申请 1 小时提示缓存，可切换为 5 分钟。
- OpenCode 复用同一个服务端会话，逐条追加输入和工具结果。DeepSeek 桌面版通过 DSH 的 [模型服务](https://github.com/deepseek-ai/deepseek-harness/blob/dsh-v0.2.2-rc.5/packages/llm/llm/README.md)保留同一会话编号和有序消息，模型交互文本与工具结果另存于本宠的 `deepseek/`，连接恢复时重建原有前缀。该消息流独立于 DSH 工作会话列表。空闲时限内重启游戏，两者都可续聊。
- OpenCode 和 DSH 返回缓存用量时，对话框展示最近一次模型调用的缓存读取量。实际命中和计费以服务为准。
- 自动换窗时带上可见历史中最后一组成功问答，双方各最多 1000 字，超长时保留首尾。历史位于 `conversations/`，桌宠可通过 `window_current`、`window_list`、`window_recent`、`window_search`、`window_read` 查看当前窗口、按日期或关键词回查问答。
- 主 Agent 按需读取、搜索、追加、修订和删除 `Memory.md` 中的记忆。每个新窗口自动带入「核心记忆」章节前 500 字。删除记忆条目只修改记忆文件，问答记录单独保存。
- 默认各主 Agent 仅能查询自己的私人历史，使用 `providers/<Agent>/Memory.md`。开启跨 Agent 共享后，其他服务商也可能收到本宠以往的问答和记忆。共享文件位于工作区根目录，首次从最近用过且有记忆文件的主 Agent 复制。关闭共享后各自回到私人记录，共享期间的内容留在共享区。
- 笔记与记忆使用相同的共享范围，单独保存在 `notes.json`。OpenCode 还按模型提供方隔离私人数据。工作区根目录的旧笔记在开启共享后可查询。每份笔记文件最多 64 条，每条最多 4000 字。

「对话时允许桌宠状态变化」默认开启。养成开启时，`get_pet_state` 查询当前状态。主 Agent 可以用 `pet_react` 选择问候、吃饭、喝水、玩耍、困意、健康、心情或等级话题。插件从本宠加载的预设问答中匹配当前条件，在回复成功后核对存档和条件，每轮最多结算一次日常幅度的变化。关闭此项仍可询问当前状态。

聊天时可以查询已绑定 Agent 和活跃会话的状态。允许查看标题后，主 Agent 在查询时也可看到会话标题。

## 联动与动画

- 主宠显示空闲、运行中、等你处理、任务失败、任务完成。等待审批或输入时优先提醒。所有工作结束后，主宠结果提示保留约 3 秒。空闲时收起标签。
- **陪伴模式**在主宠空闲时播放一次提示动画。预览也只演示动画。
- **助手模式**在有任务运行且主宠空闲时，通过游戏的工作菜单接口开工。使用当前角色可用的工作动画和联动点击台词。点击工作面板左上角的切换键，依次查看当前 Agent 的已用时间、活跃会话数、累计金钱收益，或折叠面板。子 Agent 归入所属会话计数。
- 游戏按实际工作时间结算。每 5 级解锁一档，最高按 4000 级计算。1、2、3 个及以上活跃会话的饱食消耗系数分别为 3.5、3.6、3.7，饮水为 2.5、2.6、2.7，心情为 1，完工奖为 0。每档由游戏的自动优化接口计算基础收益并检查是否超模。当前版本初始档为 9.5、9.8、10，实际收入受角色状态、增益和游戏时钟影响。换档保留累计收益和已用时间。
- 工作栏按正在运行的 Agent 种类显示标题。同一个 Agent 的多个会话沿用「Codex中……」「Claude中……」「Agy中……」「OpenCode中……」或「DSH中……」。多个 Agent 同时运行时显示「Coding中……」，共用一份工作。仅等待审批或输入时先收工。手动工作、睡眠和日程优先。
- 「联动 → 助手模式 → 连续工作空闲等待时间」默认 30 分钟。空闲时暂停计时和结算，期限内再开工会接着显示累计工作时间和收益。达到期限后从零开始，设为 0 则每次重新计时。切换到陪伴模式、解绑全部来源或退出游戏会结束本次累计。
- 打开桌宠菜单时，分身继续活动，工具栏区域优先显示菜单。
- 主宠通过[当前角色的动作库](https://github.com/LorisYounger/VPet/blob/main/VPet-Simulator.Core/Graph/GraphCore.cs)选取动作，优先匹配萝莉斯的同名动作，再尝试同类动作。主宠头顶会提示等待处理、任务完成和失败。

## 小小桌宠

每只主宠可以单独选择分身来源、行为包和显示上限，默认最多 8 只，可设为 0–20 只。设为 0 时隐藏日常分身。

- **不跟随** 仅按常态循环生成来访分身。
- **跟随会话与子代理** 同时显示根会话和子代理，各自独立计数。
- **仅跟随会话** 是默认来源，同一会话的成员共用一只分身。有人等待处理时优先提示，结束后各自短暂显示结果。
- **仅跟随子代理** 为每个活跃的子 Agent 显示一只分身。
- **常态循环** 默认开启。所选来源空闲约 8–18 秒就有第一批分身来玩，未绑定时也可生效。每批数量按 1/n 的相对权重抽取，逐只入场，玩约 22–55 秒再逐只离开，批次间隔约 55–150 秒。真实成员优先。来访只影响显示。

**小小萝莉斯** 从空中落地。前两只优先站在脚边，更多分身在主宠两侧前后错开半个身位，靠边时向空闲方向补位。平时眨眼、挥手、小跳或坐下打盹。主宠听歌时，分身在普通段左右踏步，高潮段举手连跳。每只分身每次飘出 1–3 个大小、颜色和样式随机的音符。主宠被抚摸时分身会挥手，主宠睡觉时，分身靠着被沿拉起小被子，侧躺熟睡，醒来时掀被坐起。拖动主宠后，每只分身按各自的反应时间和步速追赶。绕跑时两只相隔半圈，沿脚边的椭圆一前一后经过主宠。伙伴们在桌前击掌，底部空间不足时改在桌侧碰头。需要审批、完成或失败会打断互动，显示对应的问号、对勾或叹号。离场时分身举手告别并跳走。

当至少三只小小萝莉斯处于空闲或运行状态、主宠身边有足够空间时，多人游戏会和环绕跑、击掌轮流出现。常态循环来访的分身也会参加。伙伴会等正在打盹或挥手的成员收尾，散场后各自跑回原位。

| 互动 | 人数 | 玩法 |
| --- | --- | --- |
| 三人跳绳 | 3 | 两侧摇绳，中间连跳六次，节奏逐渐加快。 |
| 彩球接力 | 3 | 三只轮流起跳顶球，有时越过中间的伙伴直接传到另一边。 |
| 四人拔河 | 4 | 两队争夺红旗，赢的一边跳起来庆祝，另一边一屁股坐下。 |
| 小火车 | 4 | 四只搭上彩色小火车，车厢依次起伏，轨道随可用空间伸缩。 |
| 叠罗汉 | 3 | 两侧伙伴合拢，托起跳到上方的伙伴，等她落下时再让开。 |

**状态标记** 以环绕主宠的编号和图标显示成员状态。

「链接设置 → 小小桌宠 → 本地预览」可直接点播各项互动。多人游戏每项约 14 秒，包含入场、集合、游戏、归位和离场。环绕跑约 8 秒，击掌约 9 秒，听歌起舞约 12 秒，依次演示普通音乐和高潮音乐。单项点播自动凑齐所需人数，独立于日常显示上限。

「按上限预览」按当前选择的数量演示 18 秒。完整联动使用当前行为包演示三只分身，约 19 秒。预览只使用本地示例数据，可以重播或切换动作。点「停止预览」、关窗或播放结束后恢复实际状态。真实工作的计时、收益与会话数始终取自实际连接。

## 版本与存档

「链接设置」底部显示实际加载的版本和来源。鼠标悬停可查看插件位置和存档目录。标准 Steam 创意工坊目录中的副本显示为「创意工坊版」，手动安装的副本显示为「本地版」。

本地版和工坊版共用当前 Windows 用户的 `%LOCALAPPDATA%\VPetLink\pets`，按游戏提供的桌宠存档标识区分。切换来源时保留绑定、人格、问答和记忆。同一存档在同一 Windows 会话中只启用一份插件。切换版本前先停用另一份，避免游戏在加载插件前报告同名 MOD。

### 开发隔离

在 VPet 的 Steam 启动选项中添加 `--vpetlink-dev`，或让游戏进程继承环境变量 `VPETLINK_DEV=1`。启动后，设置页顶部显示「开发隔离」。退出游戏，移除上述选项和变量后重新启动即可回到常用存档。

- 插件设置、聊天工作区和桌宠专用 Codex 登录使用 `%LOCALAPPDATA%\VPetLink\dev\pets` 下的独立目录。首次进入时使用默认设置，以后保留测试数据。
- 可监听现有的 Codex、Antigravity 钩子和 DSH 状态插件。共用组件及钩子会话记录仅供查看。清理本宠数据只处理测试工作区。
- 原版游戏的养成数据和外部 Agent 服务仍正常运行，助手工作、对话反应和真实发言可能产生游戏结算或账号用量。只看动画可使用「小小桌宠 → 本地预览」。

## 检查和清理

在「链接设置 → 清理」检查当前 Windows 用户的配置。这里会列出 Codex 各通道、Antigravity 的钩子事件数、已绑定的桌宠存档、本进程的监听数量，以及 DeepSeek Harness 桌面版和 Web 版各自的配对记录。若其他存档仍在使用或部分设置不可读，先解除相应绑定或修复设置。

- 「修复」将可识别的旧版钩子迁移至 `%LOCALAPPDATA%\VPetLink\relay`。更新命令后在 Codex 的「设置 → 钩子」再次确认，Antigravity 需要新开会话。
- 「一键清理钩子」会列出准备移除的 Codex 通道和 Antigravity 分组。确认后再次检查占用，每个改动的配置文件在原目录备份一次，同时解除本宠对应的绑定。自动保留其他桌宠占用的通道和无法确认归属的配置。只需移除一组时，点该行的「移除钩子」。
- 新装钩子后如果桌宠绑定保存失败，可在提示中直接清理这次新增的钩子。若只是更新已有配置，可在清理页核对。项目级和自定义命令请在原配置中自行检查，确认没有引用后再点「移除副本」。
- DSH 的桌面版与 Web 版分别检查插件注册、实际链接和本机配对，两版共用桌宠绑定。旧版直连可用「迁移」切换至本机独立目录。操作前退出对应客户端，完成后重新启动。若曾手动停用插件，请在 DSH 内重新启用。使用自定义 `DSH_HOME` 时，请确保桌宠和 DSH 使用同一绝对路径。
- 「用 DSH 卸载」只移除所选客户端的注册。确认两端均已卸载且没有残留后，才会自动解除本宠的 DSH 绑定。「清理残留」将已迁移的旧桥接或已解除注册的本机文件移到备份目录。备份可能包含配对信息，请妥善保管。
- 本宠的专用 ChatGPT 登录、聊天记录和旧版工作区可分别处理。清理本地问答时会同时清理本宠所有主 Agent 的记忆、笔记和 DSH 消息，文件移至回收站。其他客户端的历史由各自管理。

### 已经退订时

可以重新订阅并启用插件，按上面的步骤清理后再退订。手动处理时先备份配置，再核对 Codex 的 `$CODEX_HOME/hooks.json`（默认 `%USERPROFILE%\.codex\hooks.json`）和 Antigravity 的 `%USERPROFILE%\.gemini\config\hooks.json`。只移除调用萝莉链接 `VPetLink.Hooks.dll` 的处理器，保留其他命令和分组。DSH 请分别在对应客户端的插件管理中移除 `dsh-vpetlink`。重新启动对应客户端后检查更改。

## 动作与行为包开发

### 官方动作参考

在仓库根目录运行[参考帧下载脚本](../tools/Get-LorisReferences.ps1)。素材来自[虚拟主播模拟器制作组的 VPet 官方仓库](https://github.com/LorisYounger/VPet/tree/main/VPet-Simulator.Windows/mod/0000_core/pet/vup)，使用前请查看[动画授权说明](https://github.com/LorisYounger/VPet#动画版权声明与授权)。文件默认保存在 `artifacts/LorisReferences`，原文件名末尾的数字表示帧时长（毫秒）。

```powershell
./tools/Get-LorisReferences.ps1 -List
./tools/Get-LorisReferences.ps1 -Action Music,MusicSingle -AllVariants -AllFrames
./tools/Get-LorisReferences.ps1 -Action Yawn,Peek,Bubbles,Squat -Samples 5
```

### 开发行为包

[CompanionHost](../src/VPetLink/Companions/CompanionHost.cs) 为每只主宠单独创建行为包，管理稳定编号、前后画布、菜单显隐和可见时钟。切换行为包、关闭分身或主宠退出时释放实例。实现 [ICompanionPack](../src/VPetLink/Companions/CompanionSets.cs)，在同文件的注册表填写稳定标识、显示名和工厂。

行为包在 `Update` 中按可见时间计算位置和动作帧，`CompanionStage.Cue` 提供主宠动作提示。拖动主宠时，宿主合并位置通知，在输入队列中更新分身追赶位置。其他移动随 WPF 画面刷新，静止时按 `Interval` 唤醒。下表列出图集的基础帧率，单只分身会微调动作节奏。成员清空时，仍需播放离场动画的包通过 `IsExiting` 保留舞台，播放结束后由宿主释放。

[小小萝莉斯](../src/VPetLink/Companions/LittleLoris/LittleLorisPack.cs) 使用内嵌的双倍分辨率图集。每行 8 格，每格 288 × 176 像素，显示为 144 × 88 个 WPF 逻辑像素。单只站立高度约 64，脚底锚点为 (72, 80)。帧号从 0 开始。

| 动作 | 帧号 | 每秒帧数 |
| --- | --- | --- |
| 待机 | 0–15 | 4 |
| 左跑 / 右跑 | 16–23 / 24–31 | 8 |
| 坐下 | 32–41 | 8 |
| 打盹 | 42–53 | 4 |
| 起身 | 54–65 | 8 |
| 双人击掌 | 66–83 | 8 |
| 入场 | 84–93 | 8 |
| 离场 | 94–105 | 8 |
| 拉被侧躺 | 106–121 | 8 |
| 熟睡呼吸 | 122–137 | 4 |
| 掀被坐起 | 138–153 | 8 |
| 踏步摆手 | 154–169 | 8 |
| 举手连跳 | 170–181 | 8 |

[多人互动](../src/VPetLink/Companions/LittleLoris/GroupPlay.cs) 按可见时间统一调度角色和[道具](../src/VPetLink/Companions/LittleLoris/GroupGames.cs)。握绳动作将双人击掌的第 72–77 帧按左右两半分别取样，使用对应的手心和脚底位置定位。角色按关键帧换姿势，物体轨迹和角色位移随画面刷新。
