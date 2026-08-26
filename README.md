# CodeX Usage Float

Windows 原生轻量 CodeX 用量悬浮窗，使用 WPF .NET 8 构建，不依赖 Electron、Chromium 或 WebView2。

## 构建与运行

```powershell
dotnet restore CodeXUsageFloat.csproj
dotnet build CodeXUsageFloat.csproj -c Release
dotnet run --project CodeXUsageFloat.csproj -c Debug
```

生成的应用位于：

```text
bin\Release\net8.0-windows\CodeXUsageFloat.exe
```

## 功能

- 浅色横向用量卡片：剩余用量环、账户、会员等级、模型、credit、重置次数和更新时间。
- 小组件模式：调整为正方形，只显示剩余用量环。
- 边缘吸附：靠近屏幕四边时变成长条，点击恢复。
- 锁定模式：始终置顶并穿透鼠标事件；`Ctrl + Shift + L` 解锁。
- 托盘菜单：打开、设置、锁定和退出。
- 高级外观：透明度、三阶段状态色、圆角、启动模式和刷新频率。
- PerMonitorV2 DPI 感知，支持多屏幕与高 DPI。

## 数据来源与安全

应用通过本机 `codex login status` 检查自己的登录状态，并优先启动 `codex app-server --listen stdio://`，通过本地 JSON-RPC `account/rateLimits/read` 读取额度窗口、重置时间和可用重置次数；旧版 CLI 再回退到 `/status` 文本解析。不读取或上传 `auth.json`，也不调用未公开的 ChatGPT 私有接口。

悬浮窗为避免干扰 VS Code CodeX，所有 Codex 子进程都使用独立的 `CODEX_HOME`：
`%LOCALAPPDATA%\CodeXUsageFloat\CodexHome`。因此需要在悬浮窗内单独完成一次登录；悬浮窗的登录、刷新和退出不会修改 CLI 或 VS Code 的登录会话。

如果额度接口暂时不可用，设置页会在登录按钮旁显示具体错误，并提供官方用量页面入口：

<https://chatgpt.com/codex/settings/usage>

个人账户的 ChatGPT 额度与 OpenAI API Key 的按 token 计费不是同一套数据，应用不会将两者混合显示。
