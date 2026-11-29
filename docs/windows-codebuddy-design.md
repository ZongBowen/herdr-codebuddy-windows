# Windows 上将 CodeBuddy CLI 接入 herdr-app 与 herdr-core

**建议采用 Mod 加前台启动器。** 用户从 Herdr 的「＋」菜单选择 CodeBuddy，`herdr-codebuddy run` 在当前 ConPTY 中运行真正的交互式 CLI。CodeBuddy Mod 直接观察会话和回合事件，经本次启动专属的 Windows 命名管道发送受限事件帧。启动器持有原终端输出句柄，由它写入 OSC 7501。这样，桌面侧栏和 `hc wait` 读到同一份状态，关闭窗口后桥接仍可工作。第一版可以基于已发布的 Core 实现。

传统 shell Hook 不属于主链路。只有在目标 CodeBuddy 版本的 Mod 事件无法稳定表达某个交互状态时，才为该状态增加经过版本验证的兼容 Hook。

设计基线为 2026-11-26 的本地源码，herdr-app 0.1.18（`a2e8e3ff`）、herdr-core 0.1.22（`329cb66e`）、本机原生 CodeBuddy 2.187.0。目标为 Windows 本地交互终端。下文以“拟新增”标记待实现的命令与资产。原 TUI 只用于辨认参考项目所使用的协议。

## 1. 用户应当得到什么

| 操作 | 预期结果 | 实现位置 |
| --- | --- | --- |
| 从「＋」新建 CodeBuddy 标签，或在 pane 中手动调用启动器 | 保留工作目录、中文输入、粘贴、调整大小和真实权限对话框。退出后回到原 shell | App 程序目录与前台启动器 |
| 提交任务，切到另一标签 | 侧栏显示 CodeBuddy 正在工作。确有权限请求时提示用户，完成后按 Herdr 的已读规则显示 Done / Idle | CodeBuddy Mod → 启动器 → Core 根状态 → App 现有注意力模型 |
| 用 `hc` 启动、发送、等待、重新 attach | `hc get` 和事件订阅可见同一终端的状态。`wait` 可在需要权限时返回，由调用方决定何时继续 | Core 原有 `run/send/wait/get/events/attach` |
| 两个标签在同一仓库同时运行 CodeBuddy | 每个标签只显示自己的会话，任一标签的退出或迟到事件均不清除另一个标签 | 每次启动独立的管道和状态机 |
| 关闭并重新打开 App | 存活的原进程继续运行。若进程已丢失，用户可显式恢复一个已知 CodeBuddy 会话 | Core holder 保存活终端，CodeBuddy 自己管理对话 |

这里的对标基准来自实际代码。Claude 的程序键为 `claude`，Codex 的启动参数含 `--no-daemon`，Qoder 的键为 `qoder`、命令为 `qodercli`。这三项描述了如何启动和显示程序。每个程序的动态状态都要经过 Core 的报告链路，单加图标和 `run` 只能做到启动与标识。[内置程序目录](https://github.com/herdrdev/herdr-app/blob/a2e8e3ffa84439d4a245a1e6aa8947ef0dd20a1b/defaults/programs.json) · [App 状态投影](https://github.com/herdrdev/herdr-app/blob/a2e8e3ffa84439d4a245a1e6aa8947ef0dd20a1b/src/model.rs)

## 2. Windows 上的断点与实验

**一个 pane 内有两条相关链路。** 前台程序面向 ConPTY，Core 从这条输出解析 OSC 7501。Mod 在 CodeBuddy 进程内运行，通过 `session.start`、`turn.start`、`turn.complete`、`session.end` 和经过验证的权限事件观察生命周期。Mods 默认开启，适配器只需通过本次 CLI 的 `--plugin-dir` 加载自己的插件。Mod 的插件入口位于 `hooks/hooks.json`，使用 `modules` 加载 TypeScript 注册文件。Mod 事件通过命名管道交给启动器，启动器再写入 OSC 7501。传统 command Hook 仍可由用户或项目配置运行，但不承担本适配包的主要上报职责。[Mods 参考](https://www.codebuddy.cn/docs/cli/mods) · [插件参考](https://www.codebuddy.cn/docs/cli/plugins-reference)

Windows 的传统 command Hook 仍由 Git Bash 执行。它影响用户已有的 Hook 和兼容性测试，不构成本适配包的 Mod 上报依赖。官方提供 `CODEBUDDY_CODE_GIT_BASH_PATH` 来指定 `bash.exe`。[Hook 入门指南](https://www.codebuddy.cn/docs/cli/hooks-guide) · [Hook 执行详情](https://www.codebuddy.cn/docs/cli/hooks)

传统 Hook 目前仍是 Beta 接口，匹配的 Hook 并行执行，配置在启动时合并，单个 command 默认有 60 秒限制。它们只进入本适配器的兼容测试和可选回退路径，不能成为 Mods 主链路的时序依据。[Hook 配置与执行](https://www.codebuddy.cn/docs/cli/hooks)

用户提供的两页官方文档描述了传统 Hook，并未声明 CodeBuddy 原生输出 OSC 7501。针对 CodeBuddy 2.179.0 的上游实测中，同一 pane 的前台写入有效，Hook 的 `/dev/tty` 写入失败，甚至 `AttachConsole(-1)` 后向 `CONOUT$` 成功写入也没有产生 Core 状态。这个结果限定于该环境，也只说明传统 Hook 不适合作为 Windows 的终端写出通道。发布前仍应做一次不加载本适配 Mod 的对照测试，排除目标版本已经存在的原生报告，主方案默认始终由 `herdr-codebuddy run` 独占桥接，避免多个状态发布者竞争。[上游 Windows 实测 #42](https://github.com/herdrdev/herdr-core/issues/42)

**本次验证了前台代写这条路径。** 在随机命名的隔离 `HC_SESSION` 和临时 XDG 目录中，用已安装的 `hc 0.1.22` 启动 `powershell.exe -NoExit`。Python 启动器保留真实控制台句柄，模拟交互 CLI 的子进程继承输入输出。测试进程把合成的 Mod 事件帧经 Windows 命名管道送回启动器。每一步由另一个进程调用 `hc get` 确认后才触发下一步。这个实验验证了命名管道、协议解析和清理，尚未验证真实 CodeBuddy Mod 的事件字段和时序。

| 注入的观察 | 同一终端 `t1` 的 `status` | `turn` |
| --- | --- | ---: |
| 就绪 | `idle / codebuddy` | 0 |
| 提交 | `working / codebuddy` | 0 |
| 请求权限 | `blocked / permission / codebuddy` | 1 |
| 继续执行 | `working / codebuddy` | 1 |
| 回答完成 | `done / codebuddy` | 2 |
| 进程退出，启动器写 `clear` | 空，PowerShell 终端仍为 `live` | 2 |

实验验证了传输、协议解析和回到 shell 后的清理。本机真实 `codebuddy.exe --version` 和 `--help` 确认了 2.187.0、`--plugin-dir`、`--resume [sessionId]`。临时插件的 manifest 校验通过。真实 Mod 的加载、事件字段、权限弹窗、手工中断和恢复同一对话留在发布验收中。

## 3. 源码决定的分工

```mermaid
flowchart LR
    Menu["App ＋菜单"] --> Launch["前台启动器"]
    CLI["hc run / 现有 shell"] --> Launch
    Launch -->|继承控制台和环境| CB["CodeBuddy CLI"]
    CB --> Mod["CodeBuddy Mod"]
    Mod -->|本次启动专属命名管道| Launch
    CB -->|原有交互画面| PTY["Windows ConPTY"]
    Launch -->|OSC 7501| PTY
    PTY --> Core["holder → Ghostty VT → Core 状态与事件"]
    Core --> App["App 侧栏、已读状态、通知"]
    Core --> HC["hc get / send / wait / attach"]
```

- **App 负责找程序和呈现状态。** `programs::startable` 收集有 `run` 的目录项。`known_agents` 按目标机器检查 `run[0]`，Windows 本地经 `hc exec` 在 PowerShell 用 `Get-Command` 探测，成功结果缓存至多一分钟。菜单将整组 `agent.run` 传给 `tab.new`。Windows 的 `agent_argv` 默认会把可选首条任务作为单个参数附在 argv 后，逐项引用并通过 PowerShell `-NoExit -Command` 运行。CodeBuddy 入口必须走首条任务延迟发送分支，不能把该文本直接追加到 `herdr-codebuddy run`，由 Core 在 `session.start` 就绪后通过既有首条消息路径投递。该分支落地前，CodeBuddy 菜单只启动空会话，首条任务使用模板或 `hc send`。[程序发现](https://github.com/herdrdev/herdr-app/blob/a2e8e3ffa84439d4a245a1e6aa8947ef0dd20a1b/src/programs.rs) · [缓存与安装标记](https://github.com/herdrdev/herdr-app/blob/a2e8e3ffa84439d4a245a1e6aa8947ef0dd20a1b/src/mods.rs) · [菜单](https://github.com/herdrdev/herdr-app/blob/a2e8e3ffa84439d4a245a1e6aa8947ef0dd20a1b/defaults/mods/new-menu/main.js) · [启动与状态同步](https://github.com/herdrdev/herdr-app/blob/a2e8e3ffa84439d4a245a1e6aa8947ef0dd20a1b/src/window.rs)
- **Core 负责终端事实。** `terminal.run` 注入 `HC_TERMINAL_ID` 和 `HC_TERMINAL_SOCKET`，holder 创建 ConPTY 和作业对象。常规输出经 `take_status_reports → report_status → status::apply`。无 `id` 的报告替换根记录，有 `id` 的进入子记录。根状态每次离开 `working` 都让 `turn` 加一，包括进入权限等待。因此编排方看 `wait.status` 和终端生命周期，不能把 `turn` 增量等同于回答数量。[环境注入](https://github.com/herdrdev/herdr-core/blob/329cb66ebce5eca3d917fcf7364a099046979b49/crates/herdr-core/src/api/run.rs) · [Windows 启动](https://github.com/herdrdev/herdr-core/blob/329cb66ebce5eca3d917fcf7364a099046979b49/crates/herdr-core/src/platform/windows.rs) · [输出处理](https://github.com/herdrdev/herdr-core/blob/329cb66ebce5eca3d917fcf7364a099046979b49/crates/herdr-core/src/viewers.rs) · [状态与轮次](https://github.com/herdrdev/herdr-core/blob/329cb66ebce5eca3d917fcf7364a099046979b49/crates/herdr-core/src/status.rs)
- **CodeBuddy Mod 和启动器负责解释并转送事件。** Mod 观察会话、回合和经过验证的权限事件，只递交白名单字段。启动器保存本次会话、回合、待答请求和上次成功发送的根记录，并串行写出 OSC 7501。Core 的方法表已有查询、订阅和输入操作，当前基线没有写状态的 RPC。`hc send`、`hc keys` 都把数据送往程序输入，用它们写 OSC 会把控制序列送错方向。上游 PR #81 提议为无 TTY 进程提供通用 `hc report`，截至设计日仍开放。首版继续使用启动器，不依赖该 PR。[Core 方法表](https://github.com/herdrdev/herdr-core/blob/329cb66ebce5eca3d917fcf7364a099046979b49/crates/herdr-core/src/api.rs) · [Core 架构约束](https://github.com/herdrdev/herdr-core/blob/329cb66ebce5eca3d917fcf7364a099046979b49/AGENTS.md) · [上游 PR #81](https://github.com/herdrdev/herdr-core/pull/81)

## 4. 现有五个项目能复用什么

路径相对用户提供的 `D:\Code\GitHub\herdr-codebuddy`。下表依据运行时代码，README 和两份草案只作线索。

| 项目与源码入口 | 可复用的部分 | 移植判断 |
| --- | --- | --- |
| `codebuddy-herdr-pro/src/herdr-report.ts` | 事件分类、状态字段白名单和诊断信息 | `findOuterTty()`、`emitOsc()` 不能作为 Windows Mod 的发送路径。保留纯函数并把输出改成命名管道事件帧 |
| `codebuddy-herdr1/herdr-notify/index.js` | 区分权限提示和一般通知，识别 compact，根记录反复带 `app` | `writeToTerminal()` 依赖 `/dev/tty`。只移植事件分类和并发测试，不移植终端写出 |
| `codebuddy-herdr/src/herdr-report.ts` | 事件字段解析、按事件发送、短超时 | `HERDR_SOCKET_PATH` 上的旧 `pane.report_agent` 协议与现有 Core 不兼容。把测试中的输入输出边界改成 Mod 到命名管道 |
| `herdr-codebuddy/herdr-codebuddy-hook.js`、`install.js` | 纯函数区分事件、配置合并及安装测试思路 | 旧 CLI 的 `pane report-agent/release-agent` 不能作为当前 Core 接口。保留状态机测试和会话退休规则 |
| `herdr-codebuddy-plugin/scripts/manage_hooks.js`、`hooks/herdr_agent_state.js` | 安装、检查、卸载的用户操作划分 | manager 需要改为安装 `.codebuddy-plugin/plugin.json`、`hooks/hooks.json` 和 `hooks/register.ts`。传统 `settings.hooks` 不作为默认安装目标 |

## 5. 启动器与 Mod 的实现契约

**交付形态。** 拟新增一个 Windows x64 用户级适配包，包含 `herdr-codebuddy.exe`、`.codebuddy-plugin/plugin.json`、`hooks/hooks.json` 和 `hooks/register.ts`。同一原生二进制只提供 `run` 和 `doctor` 两个子命令，分别承担启动和环境诊断，无需额外安装 Node 或 jq。传统 shell Hook 不需要适配包提供单独的 `hook` 子命令，用户已有的 Hook 仍由 CodeBuddy 自己按原规则加载。`register.ts` 使用 Mods API 注册生命周期事件。首版选择仅为本次 CLI 加载插件的 `--plugin-dir`，安装器提供稳定的插件目录路径。官方把 `--plugin-dir` 定位为本地开发或测试加载入口，因此它是本适配包的版本化依赖，每次 CodeBuddy 升级都要重新验证。这样能用原生安装版 CodeBuddy，也能保留用户和项目已有的传统 Hook、权限规则及企业策略。诊断报告应区分插件文件存在、CLI 接受配置、Mod 已加载和真实事件已送达四个结果。[Mods 参考](https://www.codebuddy.cn/docs/cli/mods) · [插件装载](https://www.codebuddy.cn/docs/cli/plugins) · [插件参考](https://www.codebuddy.cn/docs/cli/plugins-reference)

**启动。** 用户在目标机器运行拟新增的 `herdr-codebuddy run`。启动器先解析真实 `codebuddy.exe` 或 npm 安装的 `codebuddy.cmd`，记录解析结果以供 `doctor` 检查，再创建本次管道并拉起 CLI。继承 cwd、输入、输出、错误、控制台和现有作业对象。启动器只等子进程和管道事件，不读键盘，不创建第二层 PTY，不把 CLI 标准流改成普通管道。这样调整窗口、全屏绘制和交互按键仍由 CodeBuddy 与同一个 ConPTY 处理。

- 最小启动接口为 `run`、`run --resume <ID>`，后续可增加经过验证的 `run --continue`。第一版不把首条任务作为启动器的位置参数，Core 在 Mod 报告 `session.start` 且确认输入条件成立后通过既有首条消息路径投递，交互上等价于一次 `hc send`。参数向原生 EXE 逐项传递。构造 CLI 的 argv 时先给出恢复选项，再把单个 `--plugin-dir <绝对目录>` 放在 argv 末尾，避免其变长 `<dirs...>` 参数吞掉任务文本。npm 的批处理 shim 有独立的 cmd 引用规则，必须验证参数逐字往返。不得把提示词拼进一串 shell 命令。[本机 CLI 对应的参数规范](https://www.codebuddy.cn/docs/cli/cli-reference) · [Core 处理 EXE 与批处理 shim 的参考实现](https://github.com/herdrdev/herdr-core/blob/329cb66ebce5eca3d917fcf7364a099046979b49/crates/herdr-core/src/platform/windows.rs)
- Win32 控制事件由真实前台 CLI 接收。启动器只处理自己的等待和清理，避免重复转发 Ctrl+C，避免设置会被子进程继承的“忽略 Ctrl+C”状态。对正常退出、启动失败和崩溃分别传播真实退出码。子进程主动退出时，先关闭本次状态发布，再由仍持有本次路由的启动器写一次 `clear`，最后交还 shell。`clear` 写出前再次校验路由标识、终端标识和子进程所有权，旧启动器不能清除新实例的状态。Windows 的前台采样不启用 Unix 的返回 shell 自动清理，App 又使用 `-NoExit`，故这一笔清理很重要。[前台检测](https://github.com/herdrdev/herdr-core/blob/329cb66ebce5eca3d917fcf7364a099046979b49/crates/herdr-core/src/foreground.rs) · [平台差异](https://github.com/herdrdev/herdr-core/blob/329cb66ebce5eca3d917fcf7364a099046979b49/crates/herdr-core/src/platform/mod.rs)

**调用。** 下例为拟交付的 Mod 片段。`register.ts` 在 CodeBuddy 进程内注册事件，读取 `HERDR_CODEBUDDY_ROUTE`、`HC_TERMINAL_ID` 和 `HC_TERMINAL_SOCKET`，将事件白名单字段交给同一启动的命名管道客户端。Mod 不向 stdout 或 stderr 写诊断内容。路径含中文和空格的插件安装需做真机验证。

```json
{
  "description": "herdr CodeBuddy status bridge",
  "modules": ["./register.ts"]
}
```

`register.ts` 的最小注册面为 `session.start`、`turn.start`、`turn.complete` 和 `session.end`。权限状态先使用 `tool.check` 的 `decision=ask` 作为候选信号，再用目标版本实际发出的 `classic.Notification`（`notification_type=permission_prompt`）、`classic.PermissionRequest` 或等价事件确认。`classic.*` 只作为兼容观察面，不是主链路，也不要求安装 Git Bash。事件负载不足时保留上一次可信状态，不用超时猜测完成。若事件带有 `session`、`turn`、`generation_id`、`notification_type` 或结束原因，应原样保留经过白名单筛选的关联字段。

**传输和故障边界。** 启动器仅向它创建的子进程环境加入 `HERDR_CODEBUDDY_ROUTE`。每次运行重新生成至少 128 位随机标识，创建只允许当前用户、本机客户端访问的 `\\.\pipe\herdr-codebuddy-<route>`。先成功监听，再启动 CodeBuddy。比较随消息携带的 `HC_TERMINAL_ID` 和启动时记录的值，避免嵌套启动的新 hc 终端继承旧路由。管道按启动实例隔离，即使不同 Core 各有一个 `t1` 或两个 pane 恢复同一 session，也不会撞名。管道标识只做本地路由，同一用户进程仍处于同一信任范围。

Mod 客户端只发送白名单字段。启动器对每条消息限长读取并解析，上限固定为 4096 字节，坏包、未知事件、超时和失去监听器均被记录为诊断计数。管道消息采用长度前缀加 UTF-8 JSON，带版本、终端标识、事件名及可选的会话、回合、请求关联标识和类别。请求内容、工具输入输出、转录路径与正文均无需传输。连接、发送、确认共用 250 ms 截止时间。内部诊断分别记录 `received`、`applied` 和 `osc_written`，只有事件已经串行应用并完成 OSC 写出后才向 Mod 返回成功确认。Mod 上报失败时仍可运行原始 CodeBuddy，且不得阻断 CodeBuddy 的事件链。若子进程已启动，严禁为修复报告而二次启动或重送任务。

**写出。** 启动器校验自己的输出确为控制台，检查 VT 输出模式；在同一把写锁下把整条短帧一次写完。根帧例如 `ESC ] 7501;state=blocked:kind=permission:app=codebuddy ESC \`，其中 ESC 是字节 `0x1B`，最后的 ST 是 `1B 5C`，线上没有示意空格。每条非清除帧都重带 `app=codebuddy`。首版只发状态和可选 `kind`，减少与 TUI 刷新的交错机会。压力测试要覆盖 CLI 一次 VT 序列被拆成多次写入的情况，单进程锁只约束启动器自己的写入。原始 7501 从 holder 的正常输出路径经过，因此新 viewer、事件与 Core 重连都能使用原有机制。[Core 的编码与覆盖语义](https://github.com/herdrdev/herdr-core/blob/329cb66ebce5eca3d917fcf7364a099046979b49/crates/herdr-core/src/status.rs)

## 6. 首版实现契约

本节冻结首版的可实现边界。未列入白名单的事件、字段和命令不进入首版兼容承诺。真实 CodeBuddy 2.187.0 的事件采样若与本契约不一致，应先更新契约和兼容矩阵，再修改状态机。

### 6.1 启动器命令与进程边界

| 项目 | 首版契约 |
| --- | --- |
| 启动命令 | `herdr-codebuddy run` |
| 恢复命令 | `herdr-codebuddy run --resume <session_id>` |
| 诊断命令 | `herdr-codebuddy doctor`，不启动 CodeBuddy 子进程 |
| 首条任务 | 不作为 `run` 的位置参数。由 Core 的首条消息路径在 `session.start` 就绪后投递 |
| 未知参数 | 在创建命名管道和子进程前返回参数错误 |
| CodeBuddy 参数 | `--resume` 等恢复选项逐项传递，单个 `--plugin-dir <绝对路径>` 放在 argv 末尾 |
| 标准流与控制台 | 继承父进程的 stdin、stdout、stderr、控制台和 cwd，不创建第二层 PTY |
| 环境变量 | 继承 Core 注入的 `HC_TERMINAL_ID`、`HC_TERMINAL_SOCKET`，只新增本次启动的 `HERDR_CODEBUDDY_ROUTE` |
| Git Bash | Mods 主链路不依赖 Git Bash。只有用户已有传统 command Hook 时才做额外诊断 |

启动器不解析或改写 CodeBuddy 的交互输入。CodeBuddy 退出后，启动器传播真实退出码并执行一次经过所有权校验的清理。

### 6.2 命名管道协议 v1

**2.187.0 实装校准。** 此版本的 Mod 打包器不能解析 `node:net`。当前实现通过宿主 `$.process.run(argv, {timeoutMs})` 调用插件随附的 x64 管道客户端。客户端只连接本机本次路由，读取并校验 ACK。启动器使用当前用户 SID 的管道 ACL，并拒绝网络登录 SID。两端均通过 Windows 自带的 .NET Framework 编译。构建及复现命令见[仓库说明](../README.md)。

管道名称固定为 `\\.\pipe\herdr-codebuddy-<route>`。`route` 每次运行生成 128 位随机值，只允许当前 Windows 用户访问。启动器先监听管道，再创建 CodeBuddy 进程。

每条消息使用 4 字节小端无符号长度前缀，后接 UTF-8 JSON。JSON 包括前缀在内不得超过 4096 字节。事件消息使用以下字段。

| 字段 | 必填 | 约束 |
| --- | --- | --- |
| `v` | 是 | 固定为 `1` |
| `seq` | 是 | 当前路由内单调递增。重复序号必须幂等处理 |
| `route` | 是 | 必须与启动器创建的路由一致 |
| `terminal_id` | 是 | 必须与启动时记录的 `HC_TERMINAL_ID` 一致 |
| `event` | 是 | 只允许白名单事件名 |
| `session_id` | 否 | CodeBuddy 会话标识，存在时用于会话关联 |
| `turn_id` | 否 | 回合标识，存在时用于回合关联 |
| `generation_id` | 否 | 同一轮 Hook 兼容事件的关联标识 |
| `request_id` | 否 | 2.187.0 的 `tool_use_id`，用于区分同一 generation 的不同请求 |
| `source` | 否 | `session.start` 的来源 |
| `reason` | 否 | `session.end` 的原因 |
| `notification_type` | 否 | 传统通知类型，例如 `permission_prompt` |
| `decision` | 否 | `tool.check` 的权限决策 |
| `kind` | 否 | `permission`、`question` 或 `auth` |

2.187.0 已启用的管道事件为 `session.start`、`session.end`、`turn.start`、`turn.complete`、`classic.Notification`、`classic.PermissionRequest` 和 `tool.call.complete`。最后一项是 Mod 对真实 `tool.call` 的 `next` 调用结束后产生的管道事件，仅在此前观察到匹配的权限请求时发送。此版本线上可选字段为 `turn_id`、`generation_id`、`request_id`、`notification_type`、`reason`。`session_id` 在本实现中必填。表中的 `source`、`decision`、`kind` 为设计预留，当前接收端拒绝这些字段。

首版不传输 prompt、transcript 路径、工具输入、工具输出和通知正文。启动器拒绝未知字段、未知事件、长度超限、路由不匹配和终端标识不匹配的消息。

启动器向 Mod 返回同样带 `v` 和 `seq` 的确认。成功确认表示事件已经应用并完成 OSC 写出。启动器内部单独计数 `received`、`applied` 和 `osc_written`。250 ms 内无法完成连接、读取、状态处理或写出时返回失败，重复发送只使用相同 `seq`，不能产生第二次状态转换。

```json
{"v":1,"seq":42,"ok":true}
{"v":1,"seq":42,"ok":false,"error":"route_mismatch"}
```

Mod 的每个处理器都必须继续调用 `next`。管道断开、确认超时和序列化失败只写受限诊断计数，不阻断 CodeBuddy 的原始事件链，也不向 stdout 或 stderr 写诊断文本。

### 6.3 事件状态机

**2.187.0 事件来源。** 信任新工作区后，先从 `classic.SessionStart.session_id` 取会话 ID，再用 `session.start` 的 `isInteractive=true` 和 `surface=terminal` 确认交互启动。此时直接读 `$.session.id()` 会失败。进入回合后，该 API 可用。`turn.start` 与 `turn.complete` 带有相同的 `turnId`。`classic.UserPromptSubmit` 提供本次 generation。手动批准和 Esc 拒绝均收到权限请求与 `permission_prompt` 通知。Esc 拒绝时没有观察到 `classic.PostToolUse`，但同一 `tool_use_id` 的 `tool.call` 会返回。启动器按 session、generation、request 三者匹配解除等待，回合的 `reason=answer` 随后触发 `done`。自动授权场景未产生 `blocked`。

启动器为每个路由维护当前主 session、当前 turn、待确认权限请求和已退休标识。状态机遵守以下规则。

| 输入 | 状态动作 |
| --- | --- |
| `session.start` | 记录 session 和来源。会话通过登录、信任和输入就绪检查后写 `idle` |
| `turn.start` 或确认后的 `prompt.submit` | 记录 turn 并写 `working` |
| `tool.check` 返回 `decision=ask` | 只记录待确认候选，不直接写 `blocked` |
| `classic.Notification` 的 `notification_type=permission_prompt`，或实测确认的等价事件 | 与当前 session、turn 或 generation 关联成功后写 `blocked:kind=permission` |
| 权限结果或同一请求的完成事件 | 仅关闭对应待答请求。仍有活动 turn 时写 `working` |
| `turn.complete` | 只接受当前 turn。无未解决阻塞时写 `done`，事件明确报告错误时写 `error` |
| `session.end` | 更新 session 关联，不单独写 `clear` |
| CodeBuddy 进程句柄退出 | 关闭路由并写一次 `state=clear:app=codebuddy` |

缺少关联标识的权限结果、工具完成事件和旧 turn 完成事件只记录“因关联不足忽略”。启动器不能用超时推断 `working` 已完成，也不能用单独的 `PermissionDenied` 推断正在等待用户。新 `session.start` 会退休旧 session 的迟到消息。

### 6.4 OSC 7501 输出契约

启动器只发送根记录。状态值限定为 `idle`、`working`、`blocked`、`done`、`error` 和 `clear`。根状态帧采用以下字节结构。

```text
ESC ] 7501;state=<state>[:kind=<kind>]:app=codebuddy ESC \
```

`ESC` 是 `0x1B`，终止符是 `0x1B 0x5C`。`kind` 只在 `blocked` 状态使用，值限定为 `permission`、`question` 和 `auth`。每条状态帧在启动器自己的写锁下用一次 `WriteFile` 写出。写锁不能约束 CodeBuddy 子进程的输出，因此并发写入压测属于发布门槛。

`clear` 发送前必须同时满足进程句柄已退出、路由仍由当前启动器持有、`HC_TERMINAL_ID` 未改变和本路由曾经成功写出过根状态。启动器只发送一次清理帧。

### 6.5 首条任务与 App 契约

App 的 CodeBuddy 程序项固定使用 `run: ["herdr-codebuddy", "run"]`。App 的通用 `task` 不得直接追加到该 argv。首条任务通过 Core 的模板首条消息机制或已有输入 API，在收到可信 `idle` 且未处于 `blocked` 时投递一次。

在 App 的延迟投递分支完成前，菜单只创建空会话。`hc run --bg <template> <task>` 作为首条任务的验收入口，模板命令保持为 `herdr-codebuddy run`。首条消息发送失败时保留失败原因，不重复启动 CodeBuddy，也不重复发送任务。

### 6.6 首个可合并 PoC

完整 App 接入前，先交付一个可独立运行的真实链路 PoC。通过条件如下。

1. 目标版本通过 `--plugin-dir` 加载 `.codebuddy-plugin/plugin.json` 和 `hooks/hooks.json`。
2. 真实 Mod 至少送达 `session.start`、`turn.start`、`turn.complete` 和 `session.end`。
3. 启动器记录管道序号、确认结果和 OSC 字节，`hc get` 可观察到 `idle → working → done → clear`。
4. 权限场景只有在真实 `permission_prompt` 关联成功后进入 `blocked`。
5. Mod 断开、CodeBuddy 崩溃和启动器强制终止都不会造成旧实例清除新实例状态。

## 7. 从生命周期事件生成根状态

下表给出适配器的决策。CodeBuddy Mods 的事件表是主要输入契约，传统 Hook 的输入字段只用于 `classic.*` 兼容事件。表内的状态转换是本设计的选择。目标 CLI 的实测决定启用哪些可选事件。[Mods 事件表](https://www.codebuddy.cn/docs/cli/mods) · [Hook 输入](https://www.codebuddy.cn/docs/cli/hooks) · [插件事件表](https://www.codebuddy.cn/docs/cli/plugins-reference)

| 观察到的主会话事件 | 写入 Core | 判定条件 |
| --- | --- | --- |
| `session.start` | `idle` | 绑定或切换主 session，且会话已能接收输入。若事件早于登录或工作区信任界面，推迟首次就绪报告，并暂缓启用模板首条任务 |
| `turn.start`，必要时回退到 `prompt.submit` | `working` | 记录 Mod 提供的回合标识。若其他 Mod 拒绝提交且缺少后续事件，可能短暂或持续高估活跃状态 |
| `tool.check` 返回 `decision=ask`，并由 `classic.Notification`（`notification_type=permission_prompt`）、`classic.PermissionRequest` 或目标版本的等价事件确认 | `blocked:kind=permission` | 只在目标版本确认事件对应真实用户权限框时发布。自动批准不能闪现 `blocked` |
| `classic.Elicitation` 或目标版本提供的等价事件（待实测启用） | `blocked:kind=question` | 只计入实际用户请求。事件名称、工具名和关联字段用目标版本采样确认 |
| `classic.ElicitationResult`、权限结果或关联工具完成事件 | 条件满足时 `working` | 关闭能关联的待答请求。并行任务中，其他工具完成不能解除当前阻塞。`PermissionDenied` 单独出现不证明正在等待人 |
| `turn.complete` | `done` | 对应当前回合。若 Mod 事件说明该回合因 API 错误结束，写入 `error`。若目标版本允许回合继续，等待新的 `turn.start` |
| 手工中断 | 证实回到输入时 `idle` | 事件语义必须用真实 CLI 验证。缺少可信信号时保留最后一次观测，不能用超时猜测 `done` |
| `session.compact`、`session.end`、子代理启停 | 保留主状态或更新会话关联 | 压缩可能发生在工作中。`/clear` 的新旧 session 成对处理。子代理的结束不能结束主回合，首版不发布其独立状态。记录 `session.start` 的来源、`session.end` 的原因和可选 `generation_id` |
| 真实 CLI 进程退出 | `clear` | 进程句柄确认退出后关闭路由、清除根记录。仅有 `session.end` 不足以确认进程已退出 |

**并行与乱序。** CodeBuddy 会并行运行匹配的传统 Hooks，Mods 事件也可能在不同阶段到达。启动器在内存按路由串行处理，区分活动 session、活动回合、已结束回合和待答请求。切换主会话后忽略已退休会话的消息，新回合开始后忽略旧回合的完成事件。只有启动器等待的进程能够结束整条路由。首版遇到无标识或无法区分主、子来源的工具事件时不据此重开结束回合或解除阻塞。对于同轮未知顺序，在缺少请求关联信息时等待明确根事件校正。接收序号只能记录抵达顺序，写入 OSC 的 `id` 也不能承载回合序号。实现应记录“因关联不足忽略”计数，供现场诊断。

**展示。** Core 的根状态与 App 的可见词不同。例如后台 `working → done` 后，用户查看该标签，App 可以显示 Idle，`hc get` 依然显示原始 `done`。App 把 `error` 投影成需要处理的 Blocked；这是正确的桌面行为。无需为 CodeBuddy 增加一套侧栏或通知逻辑。[App 的 set_word、alert_for 与 status](https://github.com/herdrdev/herdr-app/blob/a2e8e3ffa84439d4a245a1e6aa8947ef0dd20a1b/src/model.rs)

## 8. 接入正常启动入口与会话恢复

**先交付可试用的 Windows 包。** 安装器把适配包写入版本目录，PATH 上保留稳定的启动入口。将下面的对象按键合并到 App 用户目录的 `programs.json`（`HERDR_APP_HOME` 或默认的 `~/.config/herdr-app`）。`match` 既覆盖真实命令名，也能在启动器刚起来、首个 OSC 尚未到达时识别其名字。图标可先用 App 已有的 `icons/agent.svg`。[App 用户程序表格式](https://github.com/herdrdev/herdr-app/blob/a2e8e3ffa84439d4a245a1e6aa8947ef0dd20a1b/defaults/AGENTS.md)

```json
{
  "programs": {
    "codebuddy": {
      "name": "CodeBuddy",
      "icon": "icons/agent.svg",
      "run": ["herdr-codebuddy", "run"],
      "match": ["cbc", "codebuddy.cmd", "herdr-codebuddy"],
      "tint": true
    }
  }
}
```

安装前分别验证启动器、真实 CLI 和 Mod 插件。当前 App 只探测 `run[0]`，只安装一个启动器就可能显示“已安装”；本地包应在三项资产均可用后才登记目录项，启动时再检查一次。Git Bash 只在用户仍启用传统 command Hook 时作为额外依赖检查。用户级程序表同样用于远程菜单，故本地试用应说明远端也会探测这个名字。首版固定使用 `run:["herdr-codebuddy", "run"]`，不在菜单中动态替换官方 CLI。后续若需要双探测，再由 `known_agents` 对**本地 Windows** 同批探测真实 CLI、启动器和插件，为满足条件的机器返回增强 argv。保留用户显式指定的 `run`，缓存键纳入依赖检测，菜单排序可沿用现有规则。对上游 App 的改动到此即可。

**Core 单独使用。** 验收时可以在 PowerShell 中执行下面的拟用示例。裸 `hc run --bg codebuddy` 或在 shell 里直接键入真实 `codebuddy` 会绕开启动器，Mod 事件没有命名管道接收方，Core 也不会得到 CodeBuddy 状态。需要状态时从菜单、`herdr-codebuddy run` 或独立命名的模板进入。避免安装一个同名 `codebuddy.exe` 遮蔽官方程序，也避免用同名模板把 `--resume` 等参数误当提示词。

```powershell
hc run --bg --name buddy -- herdr-codebuddy run
hc get buddy --json
hc send buddy "解释当前项目的入口" --wait --timeout 30
hc get buddy --json
```

需要角色与首条任务时，在目标机的 `%APPDATA%\herdr-core\templates\buddy-review.md`（或 `XDG_CONFIG_HOME\herdr-core\templates`）提供如下可选模板。Core 通过 `sh -c` 执行模板，需单独确认 `sh` 在 Core 的 PATH 上。指定 CodeBuddy 的 Git Bash 路径并不会自动满足这个条件。首条消息由 Core 在报告就绪并满足输入条件后发送，避免把同一任务再追加到启动命令。可用 `hc run --bg buddy-review "检查错误处理"` 调用。[Core 模板与就绪策略](https://github.com/herdrdev/herdr-core/blob/329cb66ebce5eca3d917fcf7364a099046979b49/docs/templates.md)

```markdown
---
description: 用 CodeBuddy 检查代码
command: herdr-codebuddy run
---
请先阅读相关实现，再说明发现的问题。
```

**恢复。** 窗口重开先重连原终端，Core 计划内重启可接管存活的 holder。若程序确实丢失，Core 的 `keep` 恢复的是 shell。首版支持在原工作目录显式运行 `herdr-codebuddy run --resume <session_id>`，再用新的启动路由绑定 Mod 报告的会话。更方便的「恢复上次 CodeBuddy 对话」可作为后续 App 动作：由启动器保存最后一次已确认的主 session ID、cwd、机器/Core 身份及终端标识，按更新原子替换当前用户私有记录；动作只在匹配的机器和目录构造固定 argv。校验 ID 的类型、长度和控制字符，不保存任意可执行命令。同目录多个会话供用户选择，找不到指定 ID 则显示恢复失败。用 `--continue` 会选最近会话，不保证恢复用户点选的那个。恢复发生在用户显式选择后，禁止重发上轮提示或重演工具操作。[Core 的 keep 语义](https://github.com/herdrdev/herdr-core/blob/329cb66ebce5eca3d917fcf7364a099046979b49/README.md) · [CodeBuddy 恢复参数](https://www.codebuddy.cn/docs/cli/cli-reference)

**升级与卸载。** 先写完并校验新版适配包，再切换下一次启动使用的版本。运行中的启动器和 Mod 插件应保持同一版本目录直至退出，避免换版导致事件无法送达或字段解释不一致。安装器记录自己新增的 App 目录项与原有值。重复安装应幂等，遇到损坏 JSON 或用户已编辑的冲突项，保留原文件并指出冲突。卸载只回滚仍匹配安装记录的字段。会话级插件随本次启动退出；如果选择持久安装方式，则由 CodeBuddy 自己启用、禁用和管理作用域。已有用户或项目传统 hooks 会继续合并，应检查是否同时启用了其他状态发布者。外部修改设置在运行中的 CodeBuddy 里需要通过 `/hooks` 审核。[Mods 参考](https://www.codebuddy.cn/docs/cli/mods) · [Hook 配置层次与快照](https://www.codebuddy.cn/docs/cli/hooks)

## 9. 实施顺序与发布验收

拟新增的 `herdr-codebuddy doctor` 应输出实际解析到的 CLI、适配器和插件路径及版本，标明当前是否有 Core 终端身份、是否已绑定本次路由、Mod 是否加载、最近成功送达的事件类别和时间。Git Bash 路径只在用户启用传统 command Hook 时检查。路径检查可在普通 PowerShell 下执行，事件送达需在受管会话中观察。路由随机值与 Mod 输入正文不写入日志。若 `hc get` 中始终没有 `status.app`，先查 Mod 是否加载、事件是否进管道，再查启动器写出的帧；若 `hc get` 已有正确报告而界面异常，再查 App 的终端归属、已读和焦点。这样可以直接区分该修哪一层。

| 顺序 | 交付内容 | 通过条件 |
| --- | --- | --- |
| 1. 建立基线 | 使用相同版本的纯 CodeBuddy、不加载本适配 Mod，再用小程序在相同终端写一条已知 OSC | 记录双方的 `hc get`、事件和版本。区分 CLI 原生覆盖、ConPTY 传输故障和 Mod 缺失 |
| 2. 交付适配包 | 启动器、Mod 插件、原生管道客户端、`doctor`。在真实 CodeBuddy 中采集经过字段筛选的事件时间线 | 主流程从就绪、提交、真实权限框、批准或拒绝到完成均能解释。自动许可不闪现 Blocked。共享终端下输入、粘贴、滚动、resize、Ctrl+C 与直接运行一致 |
| 3. 验证 Core 契约 | 在隔离 `HC_SESSION`/XDG 目录测试真实 ConPTY，对照 `hc events`、`get`、`send --wait`、`wait` 和重连 | 请求权限时 wait 返回 blocked，恢复工作后可等到 done。两 pane、同 cwd、同 session ID、迟到 Stop、子代理、重复通知均不串状态。退出回 shell 后无残留 |
| 4. 接通 App 与安装 | 在隔离 `HERDR_APP_HOME` 登记程序，并在实际桌面验收。覆盖 EXE、npm shim、PowerShell 5.1/7，路径含空格、中文和单引号 | 菜单项、名称、图标、前后台已读、通知、首条任务、关闭再打开窗口均正确。重复安装、升级和卸载保留用户的配置 |
| 5. 验证缺失事件和异常退出 | 手工取消、`/clear`、`/compact`、`/resume`、工具失败、CLI 崩溃、强制终止启动器、Mod 加载失败、管道超时、重启 Core | 因认证或信任未就绪时不输入任务。记录缺失 Mod 事件时可观察到的状态与持续时间。诊断须区分“最后一次上报”“会话已结束”“桥接已断开”。恢复得到相同的 CodeBuddy 会话且不自动执行旧任务 |

**两个发布边界需要单独记录。** 一是强杀启动器但保留外层 PowerShell 时，可能无人能写最后的 `clear`。实现阶段应测试在启动器之外、同一前台调用的 `finally` 清理，或在确认状态所有者已消失后使用受限的清理流程；须防止旧实例清除新实例。二是高频工具活动。按状态变化去重只能节省 OSC 输出，无法省掉每次 Mod 事件处理。对比关闭插件和启用插件两种设置，记录每轮 Mod 事件次数、P50/P95 延迟、丢弃数，优先收窄工具事件观察面。没有证据能正确关联并行请求时，应公布覆盖限制，不用超时猜一个完成状态。

建议用同仓库的 Windows 回归测试作为 Core 基准，其中已有真实 ConPTY 上的 `idle → working → done` 与 `send --wait`。新适配包补的是现有测试未覆盖的那一段，即 CodeBuddy Mod 事件经过命名管道后能否回到正确终端。真实 CodeBuddy 则负责验证这些事件是否真实代表屏幕上用户看到的行为。[Core Windows 集成测试](https://github.com/herdrdev/herdr-core/blob/329cb66ebce5eca3d917fcf7364a099046979b49/crates/herdr-core/tests/windows.rs)
