# Windows 上的 Herdr × CodeBuddy

从 Herdr 的 CodeBuddy 标签页运行本机的 `codebuddy.exe`。Mod 观察真实会话、回合和权限框，通过 Windows 命名管道把事件交给前台启动器。`herdr-core` 接收 OSC 7501，桌面 App 复用已有的 Agent 状态展示。

## 构建和试用

在本仓库的 PowerShell 中运行。构建使用 Windows x64 的 .NET Framework 4.x 编译器，生成 `bin/herdr-codebuddy.exe` 与 `plugin/bin/herdr-event.exe`。运行时使用这两个文件和仓库里的 `plugin` 目录。原生 CLI 可通过 PATH 查找，也可用环境变量 `HERDR_CODEBUDDY_CLI` 指定 EXE 的绝对路径。

```powershell
.\build.ps1
.\bin\herdr-codebuddy.exe doctor --json
hc run --bg --name buddy -- "$PWD\bin\herdr-codebuddy.exe" run
hc attach buddy
```

在该终端完成 CodeBuddy 的登录或工作区信任步骤。另开 PowerShell 可以执行 `hc get buddy --json`、`hc events --terminal buddy --json`。已处于 Herdr 的 shell 中时也可以直接运行启动器。恢复已知会话用 `.\bin\herdr-codebuddy.exe run --resume <session_id>`。

直接运行 `codebuddy.exe --plugin-dir "$PWD\plugin"` 只检查插件能否加载。由 `herdr-codebuddy run` 启动时，Mod 才有当前终端专属的上报管道。宿主禁用 Mod 的进程 API（`CBC_MODS_ALLOW_PROCESS=0`）时，CodeBuddy 仍可交互，Herdr 收不到这条链路的状态。[CodeBuddy Mods 宿主 API](https://www.codebuddy.cn/docs/cli/mods)

## 桌面入口

在本仓库执行 `pwsh -File .\register-app.ps1`，在 App 的「＋」菜单选择 **CodeBuddy**，进入后输入任务。脚本按键合并用户的 `programs.json`，写入本次构建的绝对路径。可用 `-AppDirectory <目录>` 指定另一份 App 配置。若已有不同的 `codebuddy` 配置项，脚本保留该条目并报告冲突。移除该条目即可撤销注册。

桌面端 0.1.18 的通用 `task` 参数会被追加到 Agent 的命令行。当前入口支持空会话和会话内输入。需要从另一进程投递任务时，在确认 `hc get` 显示该终端已就绪后执行 `hc send`。

## 已验证的版本和场景

在 Windows x64 上使用原生 CodeBuddy 2.187.0、herdr-core 0.1.22 和 herdr-app 0.1.18 验证。测试模型在回环地址返回固定响应，CLI、权限选择、进程、ConPTY 和 Core 事件均使用本机实现。

| 场景 | Core 中观察到的变化 |
| --- | --- |
| 新工作区 | 信任对话框期间无状态，确认后出现 `idle` |
| 提交任务，出现文件创建确认框 | `working → blocked(kind=permission)` |
| 批准或按 Esc 拒绝 | 对应工具调用返回后 `working → done`，两种选择分别检查文件存在或缺失 |
| 已配置 Write 自动批准 | `idle → working → done` |
| 从保留的 PowerShell 执行 `/exit` | Shell 存活，`hc get` 的 `status` 为 `null` |
| 按会话 ID 恢复 | 新启动器收到 `idle`，退出后再次清除状态 |
| 强制结束正在等待权限的启动器，同一终端启动新实例 | 新实例发布 `idle` 后再结束旧 CLI，新状态保留。强制结束新 CLI 后，仍存活的启动器清除状态 |
| 关闭 Mod 进程能力 | CodeBuddy 仍完成测试任务，Core 全程未收到状态 |

```powershell
.\test\native.ps1
python test/windows_e2e.py --app --resume
python test/windows_e2e.py --decision deny
python test/windows_e2e.py --decision auto
python test/windows_e2e.py --replace-launcher
python test/windows_e2e.py --reporting-disabled
```

端到端测试在 `.tmp/e2e-*` 创建独立的 Core、App 配置和空工作区。测试结束后，`events.jsonl` 保留 Core 的实际记录。范围、协议与后续发布验收见[设计文档](docs/windows-codebuddy-design.md)。
