# Windows 上 CodeBuddy CLI 与 herdr-app、herdr-core 的集成契约

本适配器使用原生 CodeBuddy、会话级 Mod 和前台启动器。Windows x64 的验证基线为 herdr-app 0.1.18、herdr-core 0.1.22 和 CodeBuddy 2.187.0、2.188.0。传统 command Hook 在 Windows 上需要 Git Bash。这里通过 Mods 的进程 API 调用原生管道客户端。Core 模板使用的 `sh` 是另一项独立依赖。[Mods 宿主接口](https://www.codebuddy.cn/docs/cli/mods) · [Hook 执行详情](https://www.codebuddy.cn/docs/cli/hooks) · [Hook 入门指南](https://www.codebuddy.cn/docs/cli/hooks-guide)

## 启动与首条消息

| 入口 | 交给真正启动器的 argv | 首条消息 |
| --- | --- | --- |
| herdr-app 的 CodeBuddy 程序项 | `run` | App 0.1.18 会将任务追加给 `herdr-codebuddy-app.exe run`。入口截取该参数，经子进程环境交给桥接进程。CLI 子进程环境移除任务 |
| App 的 Resume CodeBuddy | `run --resume ID` | 枚举当前 Core 已观察到、原目录仍存在的会话。用户选择编号后在原 cwd 启动 |
| PowerShell / Core 终端 | `run` 或 `run --resume ID` | `hc send` 由调用者发起 |
| Core 模板 | 模板命令固定为 `herdr-codebuddy run` | 模板任务由 Core 的 `terminal.run` 投递。Windows 需要 Core 能找到 `sh.exe` |

标准入口位于安装目录的 `bin`。引用版本目录时固定至本次进程退出。启动器识别 PATH 上的 `codebuddy.exe` 或 `codebuddy.cmd`，也可用 `HERDR_CODEBUDDY_CLI` 指定绝对路径。实际 CLI 参数为 `[--resume ID] --plugin-dir ABSOLUTE_PLUGIN_DIRECTORY`。CLI 继承原控制台、标准流、工作目录和输入。独立命令行环境可正常交互，具备 Core 终端身份和 VT 控制台时启动状态桥。标准 npm Node shim 无论路径是否含 cmd 元字符，均解析为直接的 `node.exe` 调用，避免 `cmd.exe` 批处理退出时留下确认提示。额外位置参数、非法恢复 ID 或未知命令返回 2。[App 启动源码](https://github.com/herdrdev/herdr-app/blob/a2e8e3ffa84439d4a245a1e6aa8947ef0dd20a1b/src/window.rs)

桥接进程收到当前交互会话的 `session.start` 并成功写出 `idle` 后，取走暂存任务，启动一次 `hc send --if idle -- TERMINAL TEXT`，8 秒内等待其退出。发送失败、Core 条件不成立和桥接退出均不会触发重送。App 自己构造的外层 PowerShell 命令仍可能显示任务文字。适配器不把文字写入事件、诊断或恢复记录。

## 进程与所有权

```mermaid
flowchart LR
    App["App 菜单"] --> Entry["桌面入口"]
    Entry --> Run["herdr-codebuddy run"]
    HC["hc run / PowerShell"] --> Run
    Run --> CB["真正的 CodeBuddy CLI"]
    Run --> Bridge["herdr-bridge.exe"]
    CB --> Mod["TypeScript Mod"]
    Mod --> Reporter["herdr-event.exe"]
    Reporter -->|本机命名管道| Bridge
    CB --> PTY["同一 ConPTY"]
    Bridge -->|OSC 7501| PTY
    PTY --> Core["Core holder、终端状态和事件"]
    Core --> App
```

启动器用 Core socket 与 terminal ID 的哈希限定终端所有权，为每次启动生成 128 位随机 route。桥接进程先取得同一终端的写入互斥量、创建管道并通知 ready，随后启动器启动 CLI。桥接进程持有启动器的真实进程句柄，同时等待退出或正常停止事件。退出前淘汰排队输出并尝试一次 clear，最多等待写线程 500 ms。进程退出后，后继桥接进程才可取得写入权。清理失败可由诊断发现，启动器保持 CLI 的真实退出码。永久失效的控制台无法确认最后的 clear。Core 重启后由原 holder 恢复终端状态。

OSC 帧为 `ESC ] 7501;state=STATE[:kind=KIND]:app=codebuddy ESC \`，ESC 是字节 0x1B。桥接进程在专属线程通过一次 WriteFile 写整帧，按最近成功发布的状态去重。Core 把它当作根报告。进入等待也可能推进 Core 的 turn 计数。[Core 状态处理](https://github.com/herdrdev/herdr-core/blob/329cb66ebce5eca3d917fcf7364a099046979b49/crates/herdr-core/src/status.rs)

## 命名管道 v1

`\\.\pipe\herdr-codebuddy-<route>` 仅接受本机当前用户。每帧为 4 字节小端长度与严格 UTF-8 JSON，正文上限 4092 字节。每个连接一问一答，读取和 ACK 使用 250 ms 连接预算。

| 字段 | 契约 |
| --- | --- |
| `v`, `seq` | 整数，v=1，seq 从 1 递增。只有最大已接收 seq 的同一原始报文可重放 |
| `route`, `terminal_id`, `session_id`, `event` | 必填。先校验 route 和终端归属，再处理 seq |
| `turn_id`, `generation_id`, `request_id` | 可选关联字段。Mod 将对应事件的 tool_use_id、elicitation_id 或 request_id 规范化到管道的 request_id |
| `notification_type`, `source`, `decision`, `kind`, `reason` | 可选字符串。source 保留启动来源，decision 为预留字段。当前 kind 接受 permission、question |
| `drops`, `failures` | Mod 的累计队列丢弃数，以及逗号分隔的连接、超时、ACK 拒绝、帧错误计数 |

字符串字段最长 256 个字符，拒绝未知字段和事件。ACK 形状为 `{"v":1,"seq":1,"ok":true}` 或附 `"ok":false,"error":"…"`。成功表示已应用、忽略或去重，并已完成所需写出。已应用事件遇到 `write_failed` 或 `output_busy` 时，同 seq 重放会重新等待或补写。写屏等待上限 100 ms。监听器重建遇 IOException 最多尝试五次，按 25 ms 的倍数退避，耗尽后记录失效。原生 reporter 退出码 3、4、5、6、7 分别对应连接、超时、ACK 拒绝、帧错误和可重试的桥接输出故障。永久协议拒绝只返回 5，不重复重试。

Mod 保留事件产生顺序，在独立队列中串行启动 reporter。队列最多保留 64 项。生命周期事件可淘汰较低优先级事件，权限事件可淘汰 compact，满队列没有可淘汰项时计入 drops。每条最多尝试三次，重试复用相同报文。250 ms 从每次进程调用开始。计数随下一条成功送达的报文传递，彻底断连时有效计数停在最后一次送达。诊断快照和会话索引由独立后台写线程落盘，不占用管道 ACK 的临界路径。

## 状态与关联

| 事件 | 根状态或动作 |
| --- | --- |
| `session.start` | Mod 将 classic.SessionStart 提供的会话 ID 与交互式 terminal surface 配对，发布 idle。重复启动去重 |
| `prompt.submit`、`turn.start` | working。前者覆盖还未收到 turn.start 的输入阶段 |
| `classic.PermissionRequest` 与 `classic.Notification(permission_prompt)` | 同一回合收齐候选请求和提示后 blocked/permission，两种到达顺序均可 |
| `tool.call.complete` | Mod 在真实 tool.call 的 next 返回或抛出后，按原请求的 session、generation 和 request_id 解除对应等待 |
| `classic.Elicitation`、`classic.ElicitationResult` | 按 request_id 建立和解除 blocked/question。内置 AskUserQuestion 的 tool.call 起止也使用这对事件 |
| `turn.complete` | aborted 为 idle，显式失败原因为 error，其余原因包括 answer 和 unknown 均为 done。仍有未完成请求时累计 unresolved，但不把已结束的正常回答改报为 error |
| `classic.Stop(stop_reason=cancelled)` | 关联当前 generation 的取消使状态回到 idle，可发生在 turn.start 之前 |
| `session.compact`、`session.end` | 压缩保留状态。会话结束退休会话与请求，显式 error 发布 error，其他退出清除报告。切换到新会话从 idle 开始 |

多个待答请求独立移除。question 优先于 permission，最后一个等待结束后回到 working。退休会话和回合各保留最近 64 个 ID，每类候选请求上限 64。Mod 忽略带子 Agent 标识的事件。工具失败后 CLI 可继续完成回答，最终按主回合结果报告。2.188.0 的 MCP 表单实测返回方法不存在，登录成功通知也无法确定认证等待何时开始，当前可发布的等待类型以表中两项为限。[官方通知类型](https://www.codebuddy.cn/docs/cli/hooks)

## 安装、诊断与验收

安装脚本兼容 PowerShell 5.1 和 7。先校验内容寻址的版本目录，再原子替换 `current.txt`。稳定入口取共享文件锁至退出。正常安装将 bin 加入用户 PATH 并以命令名注册 App。PATH 通过注册表原始值和原始类型读写，保留 REG_EXPAND_SZ 中的变量引用。隔离安装可用 `-NoPath` 注册绝对路径。herdr-app 0.1.18 的菜单探测按空白拆分命令输出，因此使用 `-NoPath` 时要在菜单中识别的入口路径应避免空格，工作区和插件目录可以含空格。安装清单记录适配器写入的程序项，后续版本可替换仍未被用户修改的旧项。卸载通过安装清单校验文件和 App 条目，用户修改的内容保留。首个安装在注册冲突后也可通过根目录卸载入口清理，即使 current.txt 尚未写入。对基线版本登记且仍与原模板一致的程序项，安装器迁移到稳定入口，卸载时恢复旧程序项。[App 程序发现](https://github.com/herdrdev/herdr-app/blob/a2e8e3ffa84439d4a245a1e6aa8947ef0dd20a1b/src/programs.rs)

`doctor --json` 输出 CLI 版本和路径、验证过的版本、插件资产、进程能力设置、终端身份及运行快照。快照在 XDG_STATE_HOME 或 LocalAppData 下的 herdr-codebuddy/state。当前终端优先，普通 shell 返回最近一份。route_status 为 active、closed、stale 或 listener_failed，通过 PID 与进程启动时间复核。Mod 的加载标记与桥接收包分别记录为 unobserved、loaded_no_delivery 或 delivered。Mod 加载标记本身也依赖宿主允许写文件，unobserved 表示缺少观测。计数包括已接收、接纳、忽略、写出、拒绝、帧错误、写失败和监听器重建失败。会话索引只保留恢复所需的 cwd、Core 身份和会话 ID。

构建、安装和测试命令见 [使用说明](../README.md)。每个任务的验收范围见 [任务记录](windows-codebuddy-tasklist.md)。

## 参考实现

下列项目来自设计时提供的 herdr-codebuddy 源码集合，表格记录 Windows 方案的取舍。

| 项目与源码入口 | 可复用的部分 | 移植判断 |
| --- | --- | --- |
| `codebuddy-herdr-pro/src/herdr-report.ts` | 事件分类、状态字段白名单和诊断信息 | `findOuterTty()`、`emitOsc()` 不能作为 Windows Mod 的发送路径。保留纯函数并把输出改成命名管道事件帧 |
| `codebuddy-herdr1/herdr-notify/index.js` | 区分权限提示和一般通知，识别 compact，根记录反复带 `app` | `writeToTerminal()` 依赖 `/dev/tty`。只移植事件分类和并发测试，不移植终端写出 |
| `codebuddy-herdr/src/herdr-report.ts` | 事件字段解析、按事件发送、短超时 | `HERDR_SOCKET_PATH` 上的旧 `pane.report_agent` 协议与现有 Core 不兼容。把测试中的输入输出边界改成 Mod 到命名管道 |
| `herdr-codebuddy/herdr-codebuddy-hook.js`、`install.js` | 纯函数区分事件、配置合并及安装测试思路 | 旧 CLI 的 `pane report-agent/release-agent` 不能作为当前 Core 接口。保留状态机测试和会话退休规则 |
| `herdr-codebuddy-plugin/scripts/manage_hooks.js`、`hooks/herdr_agent_state.js` | 安装、检查、卸载的用户操作划分 | manager 需要改为安装 `.codebuddy-plugin/plugin.json`、`hooks/hooks.json` 和 `hooks/register.ts`。传统 `settings.hooks` 不作为默认安装目标 |
