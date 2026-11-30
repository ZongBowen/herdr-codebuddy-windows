# Windows 上的 Herdr × CodeBuddy

在 herdr-app 的「＋」菜单选择 **CodeBuddy**，或从 herdr-core 运行 `herdr-codebuddy run`，即可使用本机安装的交互式 CodeBuddy CLI。桌面侧栏、`hc get` 和 `hc wait` 共用同一份状态。真实权限框对应 `blocked/permission`，内置 AskUserQuestion 对应 `blocked/question`。会话退出后，仍打开的 PowerShell 会清除 Agent 状态。

## 安装与升级

需要 Windows x64、.NET Framework 4.x 编译器、PowerShell 5.1 或 7，以及已安装的 CodeBuddy 和 herdr-core。桌面入口需要 herdr-app。在源码仓库运行以下命令。

```powershell
.\build.ps1
.\install.ps1
& "$env:LOCALAPPDATA\Programs\herdr-codebuddy\bin\herdr-codebuddy.exe" doctor --json
```

默认安装目录为 `%LOCALAPPDATA%\Programs\herdr-codebuddy`。安装器登记 **CodeBuddy** 和 **Resume CodeBuddy**，并把稳定入口加入用户 PATH，新开的 PowerShell 可直接使用命令名。重复运行上述命令升级，已运行的实例继续使用原版本。卸载时先退出使用该安装目录的会话，再执行已安装的卸载入口。

```powershell
& "$env:LOCALAPPDATA\Programs\herdr-codebuddy\uninstall.ps1"
```

自定义安装使用 `-InstallDirectory` 和 `-AppDirectory`。`-NoPath` 适用于隔离安装，此时菜单登记绝对路径。App 0.1.18 的菜单探测会截断含空格的绝对命令名，使用此选项时应选无空格的入口目录。普通安装以命令名登记，可在另一台也安装了适配器的 Windows 机器上使用同一个远端菜单。

## 在 Core 中使用

```powershell
hc run --bg --name buddy -- herdr-codebuddy run
hc attach buddy
```

在终端完成 CodeBuddy 的登录或工作区信任步骤，确认 `hc get buddy --json` 显示 idle 后，可从其他进程执行 `hc send --if idle --wait buddy "说明项目入口"`。首次消息只投递一次。恢复已知 ID 时，在原目录执行 `herdr-codebuddy run --resume <session_id>`，也可以在 App 的 **Resume CodeBuddy** 中选择会话。

原生 EXE 和 npm 的 cmd shim 均可从 PATH 发现。`HERDR_CODEBUDDY_CLI` 可指定两者的绝对路径。适配器随每次启动加载自己的 `--plugin-dir`。CodeBuddy 的传统 Hook 沿用原有配置。宿主设置 `CBC_MODS_ALLOW_PROCESS=0` 时，CLI 仍可交互，自动投递的桌面首条消息会等待可信 idle。

## 诊断与覆盖范围

`herdr-codebuddy doctor --json` 报告实际 CLI 路径、版本、插件目录与运行观测。`observed.mod_status` 可区分已送达、已加载但没有送达、尚无加载证据。`observed.route_status` 为 active、closed、stale 或 listener_failed。没有历史观测时 `observed` 为 null。未识别版本可以运行，`tested_version` 单独标记本项目已验证的版本。

已在 Windows x64 实测原生 CodeBuddy 2.187.0、2.188.0，herdr-core 0.1.22 与 herdr-app 0.1.18。2.188.0 的 MCP 客户端对 `elicitation/create` 返回 `-32601`。认证失败可显示 error，交互登录等待尚无已验证的 Mod 起止事件。[完整任务与验收记录](docs/windows-codebuddy-tasklist.md) · [进程、协议和状态机设计](docs/windows-codebuddy-design.md)

## 开发回归

```powershell
npm test
pwsh -File test/install.ps1
python test/windows_e2e.py --app --resume
python test/windows_e2e.py --remote
python test/windows_e2e.py --replace-launcher
python test/windows_e2e.py --restart
python test/windows_e2e.py --template
python test/windows_e2e.py --reporting-disabled
python test/windows_e2e.py --help
```

`npm test` 使用支持 TypeScript 类型擦除的 Node、Python 3 和 PowerShell 7。运行适配器本身无需 Node。端到端测试在 `.tmp/e2e-*` 中启动独立 Core、App 配置和回环模型服务，保留 `events.jsonl` 以及各终端的诊断快照。远端测试通过 `hc machine add --via` 连接同机的第二个 Windows Core。
