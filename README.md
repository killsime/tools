# tools

个人 Windows 小工具集，**统一使用 .NET Framework 4.8**。

## 为什么是 .NET Framework 4.8

- **免装运行时**：Win10/11 系统自带 4.8，编译出来拷到任何 Windows 机器双击即用，不需要用户安装 .NET。
- **体积小**：编译产物是单个 exe（几百 KB），不像新版 .NET 需要把运行时打包成几十 MB 的自包含文件。
- **生态成熟**：WinForms、UI Automation、全局钩子这些 Windows 桌面能力都是原生主场。


## 仓库习惯 / 约定

1. **框架固定 net48**：新工具一律用 .NET Framework 4.8，SDK 风格项目文件，不要引入 .NET 6+ 专有 API。
2. **代码能用新语法**：csproj 里设 `<LangVersion>latest</LangVersion>`，file-scoped namespace、`using var`、模式匹配、nullable 注解都能用；但要注意 net48 缺失的 API：
   - `ApplicationConfiguration.Initialize()` → 手动 `EnableVisualStyles()` + `SetCompatibleTextRenderingDefault(false)`
   - `[..n]` 范围语法（依赖 `System.Range`）→ `Substring(0, n)`
   - `string.Contains(x, StringComparison)` → `IndexOf(x, StringComparison) >= 0`
   - `string.IsNullOrEmpty` 没有 `[NotNullWhen]` 注解，编译器推断非空时需显式 `!`
3. **无 VS 也能编译**：靠 NuGet 包 `Microsoft.NETFramework.ReferenceAssemblies.net48` 提供引用程序集，本机只装 .NET SDK 即可构建：
   ```bash
   dotnet build -c Release
   ```
4. **UIA 引用方式**：net48 不用 WPF `FrameworkReference`，改为直接引用 `UIAutomationClient`、`UIAutomationTypes`、`WindowsBase` 三个程序集。
5. **资源放 `res/`**：图标等资源作为 `EmbeddedResource` 嵌入 exe，exe 自包含无需外部文件。注意移到子目录后，嵌入资源名会多一层 `res.` 前缀（`PrimaryPaste.res.mouse.ico`），代码里 `GetManifestResourceStream` 的名字要对应。
6. **零外部依赖**：发布时只需要 exe（可选带上 `exe.config`），不依赖 dll、配置文件或注册表安装。图标已通过 `ApplicationIcon` 设进 exe。
7. **不提交产物**：`bin/`、`obj/`、`*.exe`、`*.dll`、`*.pdb` 等编译产物一律被 `.gitignore` 排除，仓库只存源码和资源。
8. **日志位置**：程序调试日志统一写到 `%LOCALAPPDATA%/<工具名>/debug.log`，不落在项目目录。

## 当前工具

| 工具 | 说明 | 状态 |
|---|---|---|
| `PrimaryPaste.Net48` | 模拟 Linux PRIMARY：选中即记录，鼠标中键粘贴。终端走 UIA + 打字式粘贴，其余窗口走 Ctrl+C / Ctrl+V | 可用 |

## 发布

```bash
cd <工具目录>
dotnet build -c Release
```

产物在 `bin/Release/net48/`，把 exe 拷走即可（config 只有 174B，非必需但建议一起带上）。
