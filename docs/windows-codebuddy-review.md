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
