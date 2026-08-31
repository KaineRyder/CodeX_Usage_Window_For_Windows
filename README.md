# CodeX Usage Float

Windows 原生 CodeX/Codex 用量悬浮窗。它使用 WPF 和 .NET 8 构建，以轻量的桌面窗口持续显示账户额度、重置时间和当前登录状态，不依赖 Electron、Chromium 或 WebView2。

> 本项目是非官方客户端，不代表 OpenAI。额度数据由本机 Codex CLI 提供，具体结果请以官方用量面板为准。

## 功能

- 实时显示五小时额度和周额度、剩余百分比、重置时间、可用重置次数、credit、账户和会员等级。
- <img width="535" height="189" alt="PixPin_2026-08-31_10-51-16" src="https://github.com/user-attachments/assets/99b1860c-0eb0-4a27-b01d-a1b7de6c5fba" />
- 登录设置：在应用内打开官方浏览器授权流程，登录完成后自动同步额度，也可以退出当前悬浮窗会话。
- 三种显示形态：
  - **完整卡片**：显示账户资料、额度环、模型、额度窗口和更新时间。

    <img width="516" height="170" alt="PixPin_2026-08-31_10-51-44" src="https://github.com/user-attachments/assets/773e9f7a-23d6-4299-be8f-cdd5d6ad0f25" />
  - **小组件模式**：缩小为正方形，突出显示额度环。

    <img width="229" height="229" alt="PixPin_2026-08-31_10-52-01" src="https://github.com/user-attachments/assets/b7bd5819-2092-40c1-8874-5423e026f237" />
  - **边缘吸附**：靠近屏幕四边后变为紧凑信息条，可选择显示五小时额度或周额度。

    <img width="278" height="33" alt="PixPin_2026-08-31_10-52-16" src="https://github.com/user-attachments/assets/2338090e-ee28-495f-8f27-49b197f368ef" />

    <img width="46" height="150" alt="PixPin_2026-08-31_10-52-23" src="https://github.com/user-attachments/assets/0a8c910a-c4cd-4fee-9998-2f293f97a209" />

- 可拖动和调整窗口大小，支持多显示器与 PerMonitorV2 高 DPI。
- 锁定模式：窗口保持置顶并穿透鼠标事件；点击锁图标可以解锁。
- 系统托盘：支持打开窗口、进入设置、锁定/解锁和退出应用。
- 可选开机自启动：使用当前用户的 Windows 启动项，不需要管理员权限。
- 外观自定义：浅色、深色或跟随系统主题，透明度、圆角、窗口缩放、动画、三阶段状态色和阈值均可调整。
- 单实例运行：重复启动时会激活已经运行的窗口，不会创建多个托盘图标。

## 环境要求

- Windows（WPF 桌面应用，仅支持 Windows）。
- .NET 8 SDK；运行已构建的程序至少需要 .NET 8 Desktop Runtime。
- 已安装 Codex CLI，并确保应用可以找到 `codex` 命令。应用会依次检查 `%APPDATA%\npm\codex.cmd`、PATH 中的 `codex.cmd`/`codex.bat`/`codex.exe`。

可以先在 PowerShell 中确认 CLI 可用：

```powershell
codex --version
```

如果应用提示未检测到 Codex CLI，请将 CLI 所在目录加入当前用户的 PATH，然后重新启动应用。

## 构建与运行

在项目根目录执行：

```powershell
dotnet restore CodeXUsageFloat.csproj
dotnet build CodeXUsageFloat.csproj -c Release
dotnet run --project CodeXUsageFloat.csproj -c Debug
```

Release 构建输出：

```text
bin\Release\net8.0-windows\CodeXUsageFloat.exe
```

也可以发布一个供本机运行的 Release 目录：

```powershell
dotnet publish CodeXUsageFloat.csproj -c Release --self-contained false
```

发布版本仍需要目标电脑安装 .NET 8 Desktop Runtime 和 Codex CLI。

## 使用说明

1. 启动应用后，悬浮窗会出现在桌面上，同时创建系统托盘图标。
2. 点击设置，在“Codex 登录”区域点击“登录”。浏览器打开官方授权页面后完成登录，返回应用即可自动读取额度。
3. 使用卡片顶部的刷新按钮手动同步；也可以在设置中选择每 1 分钟、每 5 分钟或手动刷新。
4. 使用模式按钮在完整卡片和小组件模式之间切换。拖动窗口到屏幕边缘可触发边缘吸附，点击吸附条即可恢复窗口。
5. 点击锁图标进入或退出锁定模式。锁定后窗口仍然置顶，但大部分鼠标事件会穿透到下方应用。
6. 右键点击托盘图标可以打开窗口、进入设置、锁定/解锁或退出程序。

## 数据来源与隐私

应用不会读取或上传 `auth.json`，也不调用未公开的 ChatGPT 私有接口。数据读取流程如下：

1. 通过本机 `codex login status` 检查 CLI 登录状态。
2. 优先启动 `codex app-server --listen stdio://`，通过本地 JSON-RPC 的 `account/read` 和 `account/rateLimits/read` 读取账户与额度。
3. 如果当前 CLI 不支持额度接口，则回退到 CLI 交互状态文本解析。

为了避免影响 CLI 或 VS Code 中使用的 Codex 会话，悬浮窗的所有 Codex 子进程都使用独立的 `CODEX_HOME`：

```text
%LOCALAPPDATA%\CodeXUsageFloat\CodexHome
```

因此，第一次使用时需要在悬浮窗内单独完成登录。悬浮窗的登录、刷新和退出不会修改 CLI 或 VS Code 使用的其他登录会话。

应用设置保存在：

```text
%APPDATA%\CodeXUsageFloat\settings.json
```

## 故障排查

### 未检测到 Codex CLI

确认 `codex --version` 可以在 PowerShell 中执行，并检查 CLI 所在目录是否已加入当前用户 PATH。修改 PATH 后需要重新启动应用。

### 已登录但额度无法同步

先点击刷新，或打开设置中的“官方用量面板”核对账户状态。不同版本 Codex CLI 暴露的额度字段可能不同；当本地接口暂时不可用时，应用会在设置页显示具体错误。

### 查看错误日志

未处理的桌面异常会追加记录到应用程序目录下的：

```text
codex-float-errors.log
```

## 项目结构

```text
CodeXUsageFloat.csproj       WPF/.NET 8 项目配置
MainWindow.xaml(.cs)         主窗口、模式切换、设置与托盘交互
Models/                      额度、账户和应用设置模型
Services/                    Codex CLI/app-server、设置和开机启动服务
ViewModels/                  主窗口状态绑定
Controls/                    自定义额度环控件
Interop/                     Windows 原生窗口、DPI 和工作区调用
Assets/                      应用图标与 Logo
```

## 许可证

本项目使用 [MIT License](LICENSE)。
