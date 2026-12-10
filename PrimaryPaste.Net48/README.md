# PrimaryPaste.Net48

一个 Windows 托盘小工具，模拟 Linux/X11 的 **PRIMARY selection** 体验：

> **鼠标选中文本 → 自动记为主选择；在任意程序里按鼠标中键 → 把主选择粘贴出来。**

基于 .NET Framework 4.8 + WinForms，编译出来是单个 exe（约 70 KB），Win10/11 自带运行时，拷到任何 Windows 机器双击即用。

---

## 一、核心原理

### 1. 一句话概括

Windows 没有 X11 那套独立于剪贴板的 PRIMARY 缓冲区，所以这里**借用系统剪贴板当中转站**：选中时抓一次、中键时贴一次。代价是会覆盖你原来的剪贴板内容（按设计**不还原**），换来的是跨程序通用、无需改目标软件。

### 2. 两个全局钩子 + 一个定时器 + 一个后台线程

这是整套设计能"不卡鼠标"的关键。程序有三层：

| 层 | 跑在哪个线程 | 做什么 |
|---|---|---|
| 低级钩子（鼠标 `WH_MOUSE_LL`、键盘 `WH_KEYBOARD_LL`） | UI 线程 | **只置标志位**，绝不碰剪贴板 / UIA / 模拟按键 |
| 常驻 Timer（80ms） | UI 线程 | 轮询标志，把重活派发到后台线程 |
| 执行体（抓选区 / 粘贴） | 独立后台 STA 线程 | 剪贴板读写、UIA、SendInput 等全部重活 |

`_pastePending` / `_copyPending` / `_captureRequested` 都是 `volatile` 标志，钩子回调里赋值即返回。忙的时候（`_busy == true`）标志**保留不丢**，等后台空闲再处理——所以抓取或粘贴期间的鼠标事件不会被吞掉。

### 3. 怎么知道"你选中了"

钩子**只观察、不模拟**，因此完全不影响正常的 `Ctrl+C/V/X/A`：

- **鼠标**：左键按下记起点，抬起时若位移 > 6px（拖拽选中）或 500ms 内双击（双击选词），判定为一次选中。
- **键盘**：`Shift + 方向键/Home/End/PageUp/PageDown` 或 `Ctrl+A` 松开时，判定为一次选中。
- **被动兜底**：用户自己按 `Ctrl+C` 时，也会读一次剪贴板更新主选择（不模拟按键、不改剪贴板）。

### 4. 抓取：按窗口类型分流（关键）

选中发生后，先取前台窗口类名 `GetClassName()` 判断窗口类型，再选抓取策略：

- **终端**（`CASCADIA_HOSTING_WINDOW_CLASS` / `ConsoleWindowClass` / `mintty` / `CYGWIN` / `ConEmu` / `WezTerm` / `Alacritty`）
  → 走 **UIA `TextPattern`** 读选区。因为终端里 `Ctrl+C` 是中断信号，绝不能发。

- **普通窗口 + Electron/Chromium**（类名以 `Chrome_` 开头）
  → 模拟 **`Ctrl+C`**，然后轮询 `GetClipboardSequenceNumber()` 判断剪贴板是否真的变了：
  - 变了 → 读取文本内容，存为主选择
  - 120ms 内没变 → 延迟 60ms **重试一次**（Electron 首次复制常被消息时序吞掉）
  - 两次都失败 → **放弃本次抓取**

  > **重要教训**：非终端路径**绝不退回 UIA 兜底**。曾有一段 UIA 全树遍历 + MSAA COM 的代码，在某些窗口上会挂起且不抛异常，`catch`/`finally` 都拦不住，导致后台线程永久卡死、`_busy` 恒为 `true`、所有鼠标事件被吞，最终进程崩溃。日志实证：进入 UIA 兜底 5 次、完成 0 次。宁可偶发漏抓，也绝不卡死。

### 5. 粘贴：也按窗口类型分流

中键按下时**吞掉原生中键消息**（避免浏览器自动滚动/开新标签），置 `_pastePending` 标志，由后台线程执行：

- **终端**：用 `SendInput` 的 `KEYEVENTF_UNICODE` **逐字符打字**进去。换行统一转成 `\n` 并以 Unicode 字符发送而不是回车键——这样在聊天框里粘贴多行不会按一下就提交。每 300 字符一批，避免单次 `SendInput` 过大。
- **普通窗口 / Electron**：`Clipboard.SetText(主选择)` + 一次 `Ctrl+V`（借鉴 [MiddleMan](https://github.com/harhog/MiddleMan) 的快速粘贴），**覆盖剪贴板后不还原**。

### 6. 自发按键的防连锁标记

程序模拟的每一个按键都在 `dwExtraInfo` 上打 `SimTag`（`0x5053`）标记。键盘钩子看到这个标记就跳过，避免自己发的 `Ctrl+C` 又被当成用户操作触发新一轮抓取。

### 7. 托盘 UI

自绘鼠标中键图标（`res/mouse.ico`，多尺寸）+ 8 个统一风格的蓝色线性菜单图标（`res/menu_*.png`），都是 `EmbeddedResource` 嵌入 exe。菜单用自定义 `ModernMenuRenderer` 实现圆角高亮、微软雅黑字体和分组。托盘菜单可开关、清空主选择、设置开机自启，还有诊断入口。双击托盘图标可查看当前主选择预览。

---

## 二、和 Linux PRIMARY 的本质差别

| | X11 PRIMARY | 本工具 |
|---|---|---|
| 存储 | 独立 PRIMARY 缓冲区 | 借用系统剪贴板 |
| 与 Ctrl+C/V 关系 | 完全隔离，互不干扰 | **会覆盖剪贴板**（设计如此，不还原） |
| 触发粘贴 | 中键 | 中键（一致） |
| 跨程序 | 原生支持 | 靠模拟按键，绝大多数程序可用 |

Windows 无法真正实现隔离的 PRIMARY，这是折中方案的固有取舍。

---

## 三、已知限制

- **Git Bash（mintty）里选中读不到**：mintty 的 UIA 树不暴露选区文本，而终端路径不能发普通 `Ctrl+C`（是中断信号），所以这条路径会失败。曾经试过 `Ctrl+Shift+C` 适配，后按要求撤销。粘贴本身正常。
- **Electron 偶发漏抓**：两次模拟 `Ctrl+C` 都失败时本次放弃，下次重新选中即可。用户手动 `Ctrl+C` 的被动兜底最可靠。
- **需要管理员权限**：全局低级钩子可能被 UAC / 安全软件拦截，安装失败会弹气球提示。

---

## 四、构建与使用

```bash
cd /c/workspace/code/tools/PrimaryPaste.Net48
dotnet build -c Release
```

产物在 `bin/Release/net48/`，拷 `PrimaryPaste.exe` 即可（`PrimaryPaste.exe.config` 仅 174B，非必需但建议一起带上）。

无 Visual Studio 也能编译：靠 NuGet 包 `Microsoft.NETFramework.ReferenceAssemblies.net48` 提供引用程序集。

**调试日志**：`%LOCALAPPDATA%\PrimaryPaste\debug.log`，托盘菜单的"打开日志"可直接查看。排查抓取/粘贴问题时先看这里，会记录窗口类名、剪贴板序列号、耗时等关键信息。

> 注：仓库根 `README.md` 记录整个 tools 仓库的框架约定和踩坑清单，本文只讲这个工具的原理。
