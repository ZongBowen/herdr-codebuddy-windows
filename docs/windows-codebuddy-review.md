# CodeBuddy Windows 代码审查结果

安装程序可能在首次安装失败后留下无法运行的卸载脚本，也可能在新版本修改菜单定义时拒绝升级。

## 测试结果

- Mod 测试和标准安装测试均通过。
- 启用 npm 的复制安装模式（`--install-links`）后，启动器测试通过。
- 补丁版本和基线版本都在连接原生组件的命名管道时超时。
- 端到端测试在 Core 启动前停止。

## 完整审查意见

### [P2] 确保首次安装失败后仍能卸载

如果 `programs.json` 已包含用户自定义的 CodeBuddy 条目，安装程序会在写入安装记录、启动器和卸载脚本之后中止注册，此时 `current.txt` 尚未创建。卸载脚本依赖这个版本指针，因此一启动就会失败。可以在写入这些安装文件之前验证注册是否可行，或者让卸载脚本根据安装记录完成清理。 [uninstall.ps1 第 3–5 行](../uninstall.ps1#L3-L5)

### [P2] 升级时允许替换用户未修改的菜单条目

新版修改菜单条目的名称、图标或命令时，`SameEntry` 只将已安装条目与新版模板比较。即使用户从未修改旧版安装程序创建的条目，升级也会将其视为自定义冲突，并在切换版本前中止。应先与上次安装时写入的条目比较，再判断用户是否修改过它。 [register-app.ps1 第 44–52 行](../register-app.ps1#L44-L52)

### [P2] 保留用户 PATH 中可展开的条目

如果注册表中的用户 `PATH` 类型为 `REG_EXPAND_SZ`，且包含 `%NVM_SYMLINK%` 之类的条目，`GetEnvironmentVariable` 会先展开变量引用。安装或卸载时重新写入整个 `PATH` 会把这类条目固化为具体路径，此后修改被引用的变量便无法更新这些路径。编辑 `PATH` 时应保留注册表中的原始文本和值类型。 [install.ps1 第 33–38 行](../install.ps1#L33-L38)

### [P2] 相对安装路径应以 PowerShell 的当前位置为准

执行 `Set-Location` 后，PowerShell 的当前位置可能与进程工作目录不同，而 `[IO.Path]::GetFullPath()` 会以进程工作目录为基准解析相对路径。审查时复现了安装文件和应用注册文件都被写到 shell 启动目录下的情况。应先通过 PowerShell 的文件系统提供程序解析 `-InstallDirectory` 和 `-AppDirectory`。 [install.ps1 第 5 行](../install.ps1#L5)

### [P2] 在提示提交的回退逻辑中记录代次标识

当 `prompt.submit` 在 `turn.start` 之前携带代次标识（`generation`）到达时，`Status.Apply` 会设置 `prompted`，却没有保存这个标识。延迟到达的 `classic.Stop` 即使携带上一代的标识，也能通过原生组件的关联检查，并为新提示发布 `idle` 状态。应保存新提示的代次标识，防止上一代的取消事件结束当前提示。 [native/Status.cs 第 64–66 行](../native/Status.cs#L64-L66)

### [P2] 安装 npm 测试包时避免创建符号链接

直接从本地目录安装测试包时，npm 会创建符号链接。没有创建符号链接权限的 Windows 账户运行 `npm test` 时，会在测到启动器之前遇到 `EPERM`。使用 `--install-links` 后，npm 会复制测试包，同时正常生成命令包装脚本。审查时使用该选项通过了同一项测试。 [test/launcher.py 第 25–27 行](../test/launcher.py#L25-L27)

### [P3] 从安装记录对应的构建恢复缺失的固定入口启动器

升级时如果固定入口启动器缺失，安装程序会把新版构建中的启动器复制到原位置，再用原来记录的 `entryHash` 校验它。如果两次构建生成的启动器不同，升级会失败，留下的文件也会导致后续重试继续失败。应从安装记录对应的构建恢复启动器，或者同步更新固定入口的二进制文件和安装记录。 [install.ps1 第 140–145 行](../install.ps1#L140-L145)

### [P3] 将无效帧长度计入报告器的帧错误

`Wire.Read` 在 ACK 帧长度无效时抛出 `InvalidDataException`，`Wire.Write` 在报告超过长度限制时也会抛出该异常。在 .NET Framework 上，现有的 `catch` 分支未捕获此异常，它会传播到 `Main`，最终返回连接错误代码。应在帧读写代码块中捕获该异常，以便将这些故障归入 `reporter_frame`。 [native/Reporter.cs 第 33–35 行](../native/Reporter.cs#L33-L35)

## 第二轮审查：提交 4c658fa

本轮审查的是提交 4c658fa（Integrate Windows CodeBuddy with Herdr app and core）的完整改动。本轮只读代码，没有运行 `npm test` 或端到端测试，与 npm 垫片和 `--scenario` 各场景有关的结论来自读代码推断。前面已有的 8 条意见没有重复列出。

本轮共 9 条意见，其中前 3 条建议优先处理（两条正确性问题，一条性能问题），其余 6 条优先级较低。

### [P2] 权限或提问请求未解决时不要把成功的一轮发布为 error

`turn.complete` 的 reason 为 `answer` 时，只要 `permissions` 或 `questions` 里还有未解决的请求，`Status.Apply` 就发布 `error`。这是有意的设计，`BridgeTests` 里有对应的断言。但这类请求要靠 `tool.call.complete` 和 `classic.ElicitationResult` 来清除，而这两帧在插件队列满 64 条时会因为优先级较低被生命周期事件挤掉，上报失败 3 次后也会丢失。此时实际已经正常回答的一轮会显示为 `error`，用户无法把它和真正出错的一轮区分开。应发布 `done`，并用已有的 `unresolved` 计数暴露丢失的请求，仅在 `turn.complete` 自身报错时才发布 `error`。 [native/Status.cs 第 90 行](../native/Status.cs#L90)

### [P2] 未知的 turn.complete reason 不应一律视为出错

插件把缺失的 `reason` 写成 `unknown`，bridge 则把 `answer` 和 `aborted` 之外的一切 reason 都映射为 `error`；提交之前，无法识别的 reason 会被忽略。只要 CLI 对正常结束的一轮输出其他取值，这一轮就会显示为 `error`。现有测试只覆盖了 `answer`、`error` 和 `aborted`。建议列出已知的终止 reason，无法识别的按 `done` 处理或保持原状态，并补一条未知 reason 的测试。 [plugin/hooks/register.ts 第 86 行](../plugin/hooks/register.ts#L86)

### [P2] 把磁盘写入移出事件的 ACK 路径

bridge 每处理一帧都会写盘：会话记录在 `lock (gate)` 内写入（第 166–167 行），随后 `Snapshot()` 又要序列化并替换状态文件（第 192 行），这些都在 ACK 返回之前完成。管道服务端的预算是 250 毫秒，报告器最多等待 240 毫秒。磁盘较慢或 `%LOCALAPPDATA%` 被实时扫描时，ACK 会超时，插件把超时当作失败重试 3 次，每次重试又触发新的写入，队列积压后开始丢帧。建议把快照交给 writer 线程，或用脏标记加防抖，并把会话记录的写入移到 `gate` 之外。 [native/Server.cs 第 166–192 行](../native/Server.cs#L166-L192)

### [P3] 不要对永久性拒绝重试上报

报告器以退出码 5 表示 bridge 拒绝了这一帧，但 `send` 对所有非零退出码都重试 3 次，每次都重新拉起 `herdr-event.exe`。`unknown_event`、`invalid_field`、`sequence_out_of_order` 这类拒绝重试后结果不变，却最多会让串行队列停滞约 750 毫秒，并把 `reporter_rejected` 重复累加 3 次，掩盖真实的拒绝次数。`output_busy` 和 `write_failed` 同样以退出码 5 返回，它们才是值得重试的。建议让 bridge 在 ACK 中区分可重试的错误，或让报告器用不同的退出码表示它们，插件只对这类错误和连接失败、超时、帧错误（退出码 3、4、6）重试。 [plugin/hooks/register.ts 第 109 行](../plugin/hooks/register.ts#L109)

### [P3] doctor 读取版本号超时时应结束整个进程树

`Version()` 等待 5 秒后只调用 `p.Kill()`。CLI 是 npm 的 `.cmd` 垫片时，被结束的是 `cmd.exe`，真正执行 `codebuddy --version` 的 `node.exe` 会成为孤儿进程并继续运行。建议结束时覆盖整个进程树，例如使用 `taskkill /T` 或作业对象。 [native/Diagnostics.cs 第 50 行](../native/Diagnostics.cs#L50)

### [P3] doctor 的存活探测应容忍访问被拒

`Doctor` 为了判断桥接进程是否仍在运行，会读取它的 `HasExited` 和 `StartTime`。快照里的 `bridge_pid` 在桥接进程退出后可能被其他进程复用，例如属于系统账户的服务，这时读取会抛出 `Win32Exception`，而现有的 `catch` 只覆盖 `ArgumentException` 和 `InvalidOperationException`。结果是 `doctor` 输出一条原始错误并以 1 退出，而不是给出诊断结果。建议在这段探测外整体捕获异常，并把 `active` 置为 `false`。 [native/Diagnostics.cs 第 70 行](../native/Diagnostics.cs#L70)

### [P3] 卸载时给出可读的“版本仍在运行”提示

卸载在取得 `install.lock` 的独占租约之后，会逐个以独占方式打开各版本目录里的 exe，借此判断是否仍有进程在运行。有进程在运行时这里抛出的是原始的共享冲突异常，用户看不到应该关闭哪个进程。建议包一层 `try`/`catch`，改为抛出“仍有已安装的 CodeBuddy 版本在运行，请先关闭”。 [install.ps1 第 78 行](../install.ps1#L78)

### [P3] npm 垫片下 Ctrl+C 退出后会停在批处理确认提示（需实测）

CLI 通过 `cmd.exe /c` 运行 npm 的 `.cmd` 垫片时，相当于在执行一个批处理文件。CLI 因 Ctrl+C 而退出后，`cmd.exe` 会显示 `Terminate batch job (Y/N)?` 并等待输入，启动器和桥接进程随之无法退出，终端状态要到用户再按一次键才会清除。目前只有路径含有 `&`、`(`、`!`、`%` 等 cmd 元字符时才会把垫片解析成直接的 `node.exe` 调用。建议对所有符合标准格式的 npm 垫片都这样处理。此项是按 `cmd.exe` 的通用行为推断的，尚未实际验证。 [native/Launcher.cs 第 77 行](../native/Launcher.cs#L77)

### [P3] 清理过期的会话记录

`resume` 菜单每次都会读取并解析 `state/sessions` 目录下的全部记录，这些记录只在首次观察到某个会话时写入，之后从不清理。工作目录已被删除的会话虽然不会显示，文件仍会留在目录里。长期使用后记录不断累积，打开 `resume` 菜单会越来越慢。建议限制保留的数量或总时长。 [native/Entry.cs 第 24 行](../native/Entry.cs#L24)

## 逐条回复与处理结果

以下判断基于当前工作区的实现和 Windows 回归。原文中的“补丁版本和基线版本连接命名管道超时”以及“端到端测试在 Core 启动前停止”是早期审查时的结果，当前已由后续测试替代。

### 第一轮意见

1. **首次安装失败后无法卸载，合理，已修复。** 根目录卸载脚本现在读取 installation.json，选择仍存在的版本目录中的 install.ps1，不再依赖 current.txt。新增安装冲突后删除 current.txt 的回归，失败安装仍可清理。
2. **升级时误判未修改程序项，合理，已修复。** 安装记录新增 entries，保存适配器上次写入的完整程序项。升级时先将当前项与记录比较，只有用户确实修改过时才保留冲突。卸载仍保留用户修改，并恢复旧版遗留的 CodeBuddy 项。
3. **PATH 的 REG_EXPAND_SZ 变量引用会被展开，合理，已修复。** 安装器改用 HKCU Environment 的原始值和原始 RegistryValueKind 读取与写回，保留诸如 NVM 变量的引用形式。
4. **相对路径基于进程工作目录，合理，已修复。** install.ps1 和 register-app.ps1 统一使用 PowerShell 文件系统提供程序解析参数，遵循 PowerShell 当前目录。
5. **prompt.submit 缺少代次关联，合理，已修复。** Status 保存 promptedGeneration，classic.Stop 只有在代次匹配时才能结束尚未收到 turn.start 的提示。新增了旧代次 Stop 的回归。
6. **npm 测试包可能创建符号链接，合理，已修复。** launcher.py 的离线 npm 安装增加 --install-links，并分别覆盖普通路径和包含中文、空格及 cmd 特殊字符的路径。
7. **固定入口缺失时无法恢复新版本入口，合理，已修复。** 安装器发现入口文件缺失时直接复制当前构建并同步新的 entryHash。现有入口若被用户改动，仍会报告冲突而不覆盖。
8. **无效帧长度没有归入 reporter_frame，合理，已修复。** Reporter 捕获 InvalidDataException 并返回帧错误码 6。桥接输出暂时不可用返回独立的可重试码 7。

### 第二轮意见

1. **未解决请求的正常回答不应被误报为 error，合理，已修复。** turn.complete 的显式失败原因仍发布 error。answer 或缺失、未知原因统一发布 done，同时增加 unresolved 计数，让诊断保留请求丢失事实而不把正常回答显示为失败。
2. **未知 turn.complete reason 不应一律视为 error，合理，已修复。** aborted 发布 idle，error、failed、failure、api_error 和 tool_error 发布 error，其余结束原因发布 done。BridgeTests 新增未知原因覆盖。
3. **磁盘写入应移出 ACK 路径，合理，已修复。** 会话索引和诊断快照进入有界后台写队列。管道状态锁只负责捕获内存快照，ACK 不再等待文件替换和实时扫描。
4. **永久拒绝不应重试，合理，已修复。** Reporter 将协议拒绝返回码 5，将 output_busy、write_failed 和 output_full 返回码 7。Mod 只对连接、超时、帧错误和 7 重试，永久拒绝只计数一次。
5. **doctor 超时应结束 npm 垫片的整个进程树，合理，已修复。** 版本探测超时使用 taskkill /T /F，再补充 Kill，覆盖 cmd.exe 及其 Node 子进程。
6. **doctor 存活探测应容忍访问拒绝，合理，已修复。** 对进程 ID 复用、访问拒绝和 Win32 查询错误统一记录诊断并按非活动处理，doctor 仍能输出 JSON。
7. **卸载时应给出可读的运行中提示，合理，已修复。** 版本文件独占检查捕获共享冲突和访问拒绝，统一提示关闭已安装的 CodeBuddy 版本。
8. **所有标准 npm shim 都应绕过 cmd.exe，合理，已修复。** 启动器现在对所有可识别的 npm Node shim 直接启动 node.exe，不再只在路径含特殊字符时处理。无法识别的 cmd 文件仍使用受限的 cmd 启动方式。
9. **会话记录应限制数量和生命周期，合理，已修复。** Resume 读取时清理无效 JSON、已删除工作目录和超过 90 天的记录，并保留当前 Core 最近 128 条有效记录。90 天和 128 条是本次实现选择，用于给磁盘占用和恢复历史设定有界上限。

## 本轮验证

- npm test 通过，包含 native bridge、Mod 队列、请求关联、普通和特殊路径 npm shim、退出码及短暂 hc 失败。
- test/install.ps1 通过，包含 PowerShell 5.1/7、升级、入口锁、首次安装冲突后的卸载、旧程序项迁移和卸载恢复。
- windows_e2e.py 已通过 App 首条任务与恢复、远端 Core、替换启动器、禁用上报、Core 重启、模板和真实 CodeBuddy 2.187.0/2.188.0 场景。
