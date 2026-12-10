using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Automation;
using System.Windows.Automation.Text;
using Microsoft.Win32;

namespace PrimaryPaste;

internal static class Program
{
    private const string MutexName = "PrimaryPaste.SingleInstance.7F3A9C21";

    [STAThread]
    private static void Main()
    {
        using var mutex = new Mutex(true, MutexName, out bool createdNew);
        if (!createdNew)
            return;

        // ApplicationConfiguration.Initialize() 是 .NET 6+ API，net48 不存在；
        // 这两个调用已覆盖其实际作用。
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.Run(new TrayContext());
    }
}

/// <summary>
/// 模拟 X11 PRIMARY selection：选中即记录，鼠标中键粘贴。
/// 终端用 UIA 读选区 + 打字式粘贴（Ctrl+C 在终端里是中断信号，必须避开）；
/// 其他程序统一用 Ctrl+C 抓取 + Ctrl+V 粘贴，允许覆盖剪贴板且不还原。
/// </summary>
internal sealed class TrayContext : ApplicationContext
{
    private const int WH_KEYBOARD_LL = 13;
    private const int WH_MOUSE_LL = 14;
    private const int WM_LBUTTONDOWN = 0x0201;
    private const int WM_LBUTTONUP = 0x0202;
    private const int WM_MBUTTONDOWN = 0x0207;
    private const int WM_KEYUP = 0x0101;
    private const int WM_SYSKEYUP = 0x0105;

    private const int VK_SHIFT = 0x10;
    private const int VK_CONTROL = 0x11;
    private const int VK_A = 0x41;
    private const int VK_C = 0x43;
    private const int VK_V = 0x56;

    private const uint INPUT_KEYBOARD = 1;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const uint KEYEVENTF_UNICODE = 0x0004;

    // 给模拟按键打标记，低级键盘钩子据此忽略自己发出的按键，避免连锁抓取。
    private static readonly IntPtr SimTag = new IntPtr(0x5053);

    private readonly NativeMethods.LowLevelProc _mouseProc;
    private readonly NativeMethods.LowLevelProc _keyProc;
    private readonly Form _invokeForm;
    private readonly Thread _workerThread;
    private readonly ManualResetEventSlim _workerReady;
    private readonly NotifyIcon _tray;
    private readonly ContextMenuStrip _menu;
    private readonly ToolStripMenuItem _statusItem;
    private readonly ToolStripMenuItem _toggleItem;
    private readonly ToolStripMenuItem _clearItem;
    private readonly ToolStripMenuItem _startupItem;
    private readonly System.Windows.Forms.Timer _captureTimer;

    private Form? _workerForm;
    private IntPtr _mouseHook;
    private IntPtr _keyHook;
    private bool _enabled = true;
    private volatile bool _busy;
    private volatile bool _pastePending;
    private volatile bool _copyPending;
    private volatile bool _captureRequested;
    private volatile string _primary = string.Empty;
    private Point _dragStart;
    private Point _lastUp;
    private DateTime _lastUpTime;
    private DateTime _lastCapture;

    private static readonly string LogPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "PrimaryPaste", "debug.log");

    public TrayContext()
    {
        _mouseProc = MouseHookCallback;
        _keyProc = KeyboardHookCallback;

        // UI 线程的隐藏窗体：仅用于把托盘刷新切回 UI 线程。
        _invokeForm = new Form
        {
            ShowInTaskbar = false,
            WindowState = FormWindowState.Minimized,
            FormBorderStyle = FormBorderStyle.None,
            Opacity = 0
        };
        _invokeForm.CreateControl();

        // 独立的后台 STA 线程，跑自己的消息循环。
        // 所有剪贴板 / UIA / SendInput 重活都在这里执行，绝不阻塞 UI 线程和钩子回调。
        _workerReady = new ManualResetEventSlim(false);
        _workerThread = new Thread(WorkerLoop)
        {
            IsBackground = true,
            Name = "PrimaryPaste.Worker"
        };
        _workerThread.SetApartmentState(ApartmentState.STA);
        _workerThread.Start();
        _workerReady.Wait();

        // 常驻 UI 定时器只做「派发」，不执行重活；钩子回调只置标志。
        _captureTimer = new System.Windows.Forms.Timer { Interval = 80 };
        _captureTimer.Tick += (_, _) => TimerTick();
        _captureTimer.Start();

        _menu = new ContextMenuStrip();
        _menu.Renderer = new ModernMenuRenderer();
        _menu.Font = new Font("Microsoft YaHei UI", 9.5f);
        _menu.ImageScalingSize = new Size(24, 24);
        _menu.Padding = new Padding(5, 7, 5, 7);
        _menu.ShowImageMargin = true;

        var header = new ToolStripMenuItem("PrimaryPaste")
        {
            Tag = "static",
            Font = new Font("Microsoft YaHei UI", 10.5f, FontStyle.Bold),
            ForeColor = Color.FromArgb(47, 128, 237)
        };
        var subtitle = new ToolStripMenuItem("选中即记录 · 中键即粘贴")
        {
            Tag = "static",
            Font = new Font("Microsoft YaHei UI", 8.5f),
            ForeColor = Color.FromArgb(130, 140, 155)
        };

        _statusItem = new ToolStripMenuItem("主选择：（空）")
        {
            Tag = "static",
            Image = MenuIcon("clipboard"),
            ForeColor = Color.FromArgb(70, 80, 95)
        };
        _toggleItem = new ToolStripMenuItem("启用", MenuIcon("power"), (_, _) =>
        {
            _enabled = !_enabled;
            UpdateMenu();
        });
        _clearItem = new ToolStripMenuItem("清空主选择", MenuIcon("clear"), (_, _) =>
        {
            _primary = string.Empty;
            UpdateMenu();
        });
        _startupItem = new ToolStripMenuItem("开机自启", MenuIcon("startup"), (_, _) => ToggleStartup());
        var testItem = new ToolStripMenuItem("测试打字粘贴", MenuIcon("keyboard"), (_, _) =>
        {
            AppendLog("手动触发打字测试");
            try
            {
                TypeText("PrimaryPaste 测试 123\n");
                AppendLog("打字测试完成");
            }
            catch (Exception ex)
            {
                AppendLog("打字测试失败: " + ex.Message);
            }
        });
        var logItem = new ToolStripMenuItem("打开日志", MenuIcon("log"), (_, _) =>
        {
            try { Process.Start("notepad.exe", LogPath); }
            catch { }
        });
        var exitItem = new ToolStripMenuItem("退出", MenuIcon("exit"), (_, _) => ExitThread());

        _menu.Items.AddRange(new ToolStripItem[]
        {
            header,
            subtitle,
            new ToolStripSeparator(),
            _statusItem,
            new ToolStripSeparator(),
            _toggleItem,
            _clearItem,
            _startupItem,
            new ToolStripSeparator(),
            testItem,
            logItem,
            new ToolStripSeparator(),
            exitItem
        });

        _tray = new NotifyIcon
        {
            Icon = LoadTrayIcon(),
            Visible = true,
            ContextMenuStrip = _menu
        };
        _tray.DoubleClick += (_, _) =>
            _tray.ShowBalloonTip(1800, "当前主选择", Preview(_primary), ToolTipIcon.Info);

        InstallHooks();
        UpdateMenu();
    }

    private void InstallHooks()
    {
        IntPtr hMod = NativeMethods.GetModuleHandle(null);
        _mouseHook = NativeMethods.SetWindowsHookEx(WH_MOUSE_LL, _mouseProc, hMod, 0);
        _keyHook = NativeMethods.SetWindowsHookEx(WH_KEYBOARD_LL, _keyProc, hMod, 0);

        AppendLog($"钩子安装 mouse={_mouseHook}, key={_keyHook}");

        if (_mouseHook == IntPtr.Zero || _keyHook == IntPtr.Zero)
        {
            _tray.ShowBalloonTip(3000, "PrimaryPaste",
                "全局钩子安装失败，请以管理员身份运行或检查安全软件拦截。", ToolTipIcon.Warning);
        }
    }

    private IntPtr MouseHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            // 不在钩子回调里判断 _busy：忙时也要记录事件，由 TimerTick 延后处理，
            // 否则抓取/粘贴期间的鼠标事件会被直接吞掉。
            if (nCode >= 0 && _enabled)
            {
                int msg = wParam.ToInt32();
                var hs = Marshal.PtrToStructure<NativeMethods.MSLLHOOKSTRUCT>(lParam);

                switch (msg)
                {
                    case WM_LBUTTONDOWN:
                        _dragStart = new Point(hs.pt.X, hs.pt.Y);
                        break;

                    case WM_LBUTTONUP:
                    {
                        var now = DateTime.Now;
                        bool dragged = Math.Abs(hs.pt.X - _dragStart.X) + Math.Abs(hs.pt.Y - _dragStart.Y) > 6;
                        bool doubleClicked = (now - _lastUpTime).TotalMilliseconds < 500
                            && Math.Abs(hs.pt.X - _lastUp.X) + Math.Abs(hs.pt.Y - _lastUp.Y) < 8;

                        if (dragged || doubleClicked)
                            ScheduleCapture();

                        _lastUp = new Point(hs.pt.X, hs.pt.Y);
                        _lastUpTime = now;
                        break;
                    }

                    case WM_MBUTTONDOWN:
                        AppendLog($"中键按下，主选择长度={_primary.Length}");
                        if (!string.IsNullOrEmpty(_primary))
                        {
                            // 吞掉中键，避免浏览器的自动滚动 / 打开标签页等默认行为。
                            // 不用 BeginInvoke：直接置标志，让 UI 定时器在 STA 线程上执行粘贴。
                            _pastePending = true;
                            ScheduleCapture();
                            return (IntPtr)1;
                        }
                        break;
                }
            }
        }
        catch
        {
            // 钩子回调绝不能抛异常。
        }

        return NativeMethods.CallNextHookEx(_mouseHook, nCode, wParam, lParam);
    }

    private IntPtr KeyboardHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            if (nCode >= 0 && _enabled)
            {
                int msg = wParam.ToInt32();
                if (msg is WM_KEYUP or WM_SYSKEYUP)
                {
                    var kbd = Marshal.PtrToStructure<NativeMethods.KBDLLHOOKSTRUCT>(lParam);
                    // 忽略我们自己用 SendInput 发出的按键，避免 Ctrl+C 抓取触发连锁读取。
                    if (kbd.dwExtraInfo == SimTag)
                        return NativeMethods.CallNextHookEx(_keyHook, nCode, wParam, lParam);

                    int vk = (int)kbd.vkCode;
                    bool shift = (NativeMethods.GetKeyState(VK_SHIFT) & 0x8000) != 0;
                    bool control = (NativeMethods.GetKeyState(VK_CONTROL) & 0x8000) != 0;

                    // 只“观察”键盘选择动作，不模拟任何按键，因此不影响 Ctrl+C/V/X/A。
                    bool selecting = shift && (vk is >= 0x24 and <= 0x28
                        || (vk == VK_A && control));

                    if (selecting)
                    {
                        ScheduleCapture();
                    }
                    else if (vk == VK_C && control && !shift)
                    {
                        // 用户自己按了 Ctrl+C：被动读一次剪贴板作为兜底，不模拟按键、不改剪贴板。
                        _copyPending = true;
                        ScheduleCapture();
                    }
                }
            }
        }
        catch
        {
        }

        return NativeMethods.CallNextHookEx(_keyHook, nCode, wParam, lParam);
    }

    /// <summary>
    /// 后台 STA 线程的消息循环。承载所有可能阻塞的重活，UI 线程和钩子永远畅通。
    /// </summary>
    private void WorkerLoop()
    {
        var form = new Form
        {
            ShowInTaskbar = false,
            WindowState = FormWindowState.Minimized,
            FormBorderStyle = FormBorderStyle.None,
            Opacity = 0
        };
        form.CreateControl();
        _workerForm = form;
        _workerReady.Set();
        Application.Run(form);
    }

    /// <summary>
    /// 钩子回调里只置标志，绝不 BeginInvoke（低级钩子回调里 BeginInvoke 不可靠）。
    /// 由常驻 UI 定时器 TimerTick 轮询，再派发到后台 STA 线程。
    /// </summary>
    private void ScheduleCapture()
    {
        _captureRequested = true;
    }

    private void TimerTick()
    {
        // 后台正忙时保留 pending 标志，等空闲后补做，绝不把事件丢掉。
        if (_busy)
            return;

        if (_pastePending)
        {
            _pastePending = false;
            _captureRequested = false;
            Dispatch(() => PastePrimary());
        }
        else if (_copyPending)
        {
            _copyPending = false;
            _captureRequested = false;
            Dispatch(() => CaptureFromClipboard());
        }
        else if (_captureRequested)
        {
            _captureRequested = false;
            Dispatch(() => CaptureSelection());
        }
    }

    /// <summary>
    /// 把工作投递到后台 STA 线程执行；同一时刻只允许一个任务在跑，避免重复抓取。
    /// </summary>
    private void Dispatch(Action work)
    {
        Form? form = _workerForm;
        if (form == null || form.IsDisposed)
            return;

        try
        {
            form.BeginInvoke(new Action(() =>
            {
                try { work(); }
                catch (Exception ex) { AppendLog("后台任务异常: " + ex.Message); }
            }));
        }
        catch (Exception ex)
        {
            AppendLog("派发任务失败: " + ex.Message);
        }
    }

    /// <summary>
    /// 判断是否终端窗口。终端里 Ctrl+C 是中断信号，必须排除，改走 UIA + 打字式粘贴。
    /// </summary>
    private static bool IsTerminalForeground()
    {
        IntPtr hwnd = NativeMethods.GetForegroundWindow();
        if (hwnd == IntPtr.Zero)
            return false;

        var className = new StringBuilder(256);
        NativeMethods.GetClassName(hwnd, className, className.Capacity);
        string name = className.ToString();
        AppendLog($"前台窗口类名: {name}");

        // Windows Terminal / 经典 conhost / Git Bash(mintty) / Cygwin / ConEmu / WezTerm / Alacritty
        return name is "CASCADIA_HOSTING_WINDOW_CLASS" or "ConsoleWindowClass"
            or "mintty" or "CYGWIN" or "ConEmuWindowClass" or "WezTermWindowClass"
            or "Alacritty" || name.StartsWith("mintty", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Electron / Chromium 系窗口（类名以 Chrome_ 开头）。
    /// 这类窗口的 UIA 树默认不构建、兜底必然为 null，需要区别对待。
    /// 不打印日志——上游 IsTerminalForeground 已经记录过类名。
    /// </summary>
    private static bool IsChromiumForeground()
    {
        IntPtr hwnd = NativeMethods.GetForegroundWindow();
        if (hwnd == IntPtr.Zero)
            return false;

        var className = new StringBuilder(256);
        NativeMethods.GetClassName(hwnd, className, className.Capacity);
        return className.ToString().StartsWith("Chrome_", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 非终端窗口：选中后发 Ctrl+C 抓取选区，直接覆盖剪贴板、不还原。
    /// 首次失败会延迟重试一次（Electron 里焦点/消息时序常导致首击丢失）。
    /// 终端里 Ctrl+C 是中断信号，绝不能走这条路。
    /// </summary>
    private bool TryCaptureViaCtrlC()
    {
        // 用户自己按着 Ctrl 时不去抢按键状态。
        if ((NativeMethods.GetKeyState(VK_CONTROL) & 0x8000) != 0)
            return false;

        bool chromium = IsChromiumForeground();
        AppendLog($"非终端窗口：使用 Ctrl+C 抓取选区{(chromium ? "（Electron）" : "")}");
        _busy = true;
        var sw = Stopwatch.StartNew();

        try
        {
            // 第一次尝试
            uint before = NativeMethods.GetClipboardSequenceNumber();
            string text = SendCopyAndWait(before, 120);

            // 首次没复制成功：延迟 60ms 再发一次。
            // Electron 里首次 Ctrl+C 常被消息时序吞掉，重试能救回大部分失败。
            if (string.IsNullOrEmpty(text))
            {
                AppendLog("  首次 Ctrl+C 无结果，延迟 60ms 重试");
                Thread.Sleep(60);
                before = NativeMethods.GetClipboardSequenceNumber();
                text = SendCopyAndWait(before, 120);
                AppendLog($"  重试后长度 {text.Length}，累计耗时 {sw.ElapsedMilliseconds}ms");
            }

            // 绝不在非终端路径调用 UIA：ReadSelectedText 在全树遍历 / MSAA COM 调用时
            // 会在后台 STA 线程挂起且不抛异常，catch/finally 都拦不住，
            // _busy 永久为 true 会让所有后续鼠标事件被吞，最终进程崩溃退出。
            // 日志实证：进入 UIA 兜底 5 次、完成 0 次。Ctrl+C 失败就放弃本次抓取。

            if (!string.IsNullOrEmpty(text) && text != _primary)
            {
                _primary = text;
                UpdateMenuOnUi();
                AppendLog("主选择已更新（Ctrl+C）");
                return true;
            }
        }
        catch (Exception ex)
        {
            AppendLog("Ctrl+C 抓取异常: " + ex.Message);
        }
        finally
        {
            _busy = false;
        }

        return false;
    }

    /// <summary>
    /// 发一次 Ctrl+C，轮询剪贴板序列号直到变化或超时，返回读到的文本。
    /// </summary>
    private static string SendCopyAndWait(uint before, int timeoutMs)
    {
        var inputs = new[]
        {
            KeyInput((ushort)VK_CONTROL, 0, 0, SimTag),
            KeyInput((ushort)VK_C, 0, 0, SimTag),
            KeyInput((ushort)VK_C, 0, KEYEVENTF_KEYUP, SimTag),
            KeyInput((ushort)VK_CONTROL, 0, KEYEVENTF_KEYUP, SimTag)
        };

        uint sent = NativeMethods.SendInput(
            (uint)inputs.Length, inputs, Marshal.SizeOf<NativeMethods.INPUT>());

        string text = string.Empty;
        uint after = before;
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            after = NativeMethods.GetClipboardSequenceNumber();
            if (after != before)
            {
                text = ReadClipboardTextSafely(out bool clipFailed);
                if (clipFailed)
                    AppendLog("  警告：剪贴板读取失败（可能正被其他程序占用）");
                if (!string.IsNullOrEmpty(text))
                    break;
            }
            Thread.Sleep(4);
        }

        AppendLog($"Ctrl+C 发送 {sent}/{inputs.Length}，序列号 {before}->{after}，读到长度 {text.Length}，耗时 {sw.ElapsedMilliseconds}ms");
        return text;
    }

    /// <summary>
    /// 用 UI Automation 直接读当前焦点控件的选区文本，不碰剪贴板。
    /// </summary>
    private void CaptureSelection()
    {
        if (_busy || (DateTime.Now - _lastCapture).TotalMilliseconds < 150)
            return;

        _lastCapture = DateTime.Now;
        AppendLog("触发选区读取");

        try
        {
            // 非终端统一走 Ctrl+C；只有终端走 UIA（Ctrl+C 会中断程序）。
            if (!IsTerminalForeground())
            {
                // 无论成功失败都不再 fallback 到 UIA：全树遍历极慢，是卡顿主因。
                TryCaptureViaCtrlC();
                return;
            }

            // 终端：UIA 读取（Ctrl+C 在终端是中断信号，不能发）。
            var sw = Stopwatch.StartNew();
            string? text = ReadSelectedText(_lastUp);
            AppendLog($"UIA 结果: {(text == null ? "null" : $"长度 {text.Length}")}，耗时 {sw.ElapsedMilliseconds}ms");

            if (!string.IsNullOrEmpty(text) && text != _primary)
            {
                // net48 的 IsNullOrEmpty 没有 [NotNullWhen] 注解，编译器推断非空需显式断言。
                _primary = text!;
                UpdateMenuOnUi();
                AppendLog("主选择已更新");
            }
        }
        catch (Exception ex)
        {
            AppendLog("选区读取异常: " + ex.Message);
        }
    }

    /// <summary>
    /// 用户自己按 Ctrl+C 后被动读取剪贴板（只读取，不修改、不模拟按键）。
    /// 作为 UIA 读不到选区时的兜底，例如 Typora 这类 Electron 程序。
    /// </summary>
    private void CaptureFromClipboard()
    {
        AppendLog("触发 Ctrl+C 兜底读取");
        try
        {
            string text = Clipboard.GetText();
            AppendLog($"剪贴板读取结果: {(string.IsNullOrEmpty(text) ? "空" : $"长度 {text.Length}")}");

            if (!string.IsNullOrEmpty(text) && text != _primary)
            {
                _primary = text;
                UpdateMenuOnUi();
                AppendLog("主选择已更新（来自 Ctrl+C）");
            }
        }
        catch (Exception ex)
        {
            AppendLog("Ctrl+C 兜底读取异常: " + ex.Message);
        }
    }

    private static string? ReadSelectedText(Point? mousePoint)
    {
        var roots = new List<AutomationElement?>();

        // 优先取鼠标松开位置下的元素，再取焦点元素。
        if (mousePoint != null)
        {
            try
            {
                roots.Add(AutomationElement.FromPoint(
                    new System.Windows.Point(mousePoint.Value.X, mousePoint.Value.Y)));
            }
            catch { }
        }
        roots.Add(AutomationElement.FocusedElement);

        foreach (AutomationElement? root in roots)
        {
            if (root == null)
                continue;

            // 1) 自身与祖先链（ControlView + RawView 两条路径）
            foreach (TreeWalker walker in new[] { TreeWalker.ControlViewWalker, TreeWalker.RawViewWalker })
            {
                AutomationElement? element = root;
                for (int depth = 0; element != null && depth < 16; depth++)
                {
                    if (TryReadSelection(element, out string? text))
                        return text;

                    try { element = walker.GetParent(element); }
                    catch { element = null; }
                }
            }

            // 2) 只查直接子级（不再 FindAll(Descendants) 遍历整棵树——那在复杂窗口里是秒级卡顿）
            try
            {
                AutomationElementCollection children = root.FindAll(
                    TreeScope.Children, Condition.TrueCondition);
                int limit = Math.Min(children.Count, 24);
                for (int i = 0; i < limit; i++)
                {
                    if (TryReadSelection(children[i], out string? text))
                        return text;
                }
            }
            catch
            {
            }
        }

        // 不再做 MSAA 兜底：AccessibleObjectFromWindow 是跨进程 COM 调用，
        // 在某些窗口上会永久挂起且不抛异常（日志实证 5 进 0 出），是进程崩溃的另一处隐患。
        return null;
    }

    private static bool TryReadSelection(AutomationElement element, out string? text)
    {
        text = null;

        // 1) UIA TextPattern（原生控件、部分新版本 Chromium）
        try
        {
            if (element.TryGetCurrentPattern(TextPattern.Pattern, out object? pattern)
                && pattern is TextPattern textPattern)
            {
                TextPatternRange[] ranges = textPattern.GetSelection();
                if (ranges.Length > 0)
                {
                    text = ranges[0].GetText(-1);
                    if (!string.IsNullOrEmpty(text))
                    {
                        AppendLog($"  选区来自 TextPattern / {element.Current.ClassName}，长度 {text.Length}");
                        return true;
                    }
                }
            }
        }
        catch
        {
        }

        text = null;
        return false;
    }

    /// <summary>
    /// 用 SendInput 把字符直接“打”进当前焦点控件，完全不经过剪贴板。
    /// </summary>
    private void PastePrimary()
    {
        if (_busy || string.IsNullOrEmpty(_primary))
            return;

        _busy = true;
        AppendLog($"开始中键粘贴，长度={_primary.Length}");

        try
        {
            // 按当前前台窗口决定：终端打字式，其余 Ctrl+V。
            if (IsTerminalForeground())
                TypeText(_primary);
            else
                FastPaste(_primary);

            AppendLog("中键粘贴发送完成");
        }
        catch (Exception ex)
        {
            AppendLog("中键粘贴失败: " + ex.Message);
            try
            {
                _invokeForm.BeginInvoke(new Action(() =>
                    _tray.ShowBalloonTip(1800, "PrimaryPaste", "粘贴失败，目标程序可能不接受模拟输入。", ToolTipIcon.Warning)));
            }
            catch { }
        }
        finally
        {
            _busy = false;
        }
    }

    /// <summary>
    /// 借鉴 MiddleMan 的快速粘贴：写剪贴板 + 一次 Ctrl+V，不还原（用户允许覆盖剪贴板）。
    /// </summary>
    private static void FastPaste(string text)
    {
        Clipboard.SetText(text);

        var inputs = new[]
        {
            KeyInput((ushort)VK_CONTROL, 0, 0),
            KeyInput((ushort)VK_V, 0, 0),
            KeyInput((ushort)VK_V, 0, KEYEVENTF_KEYUP),
            KeyInput((ushort)VK_CONTROL, 0, KEYEVENTF_KEYUP)
        };

        uint sent = NativeMethods.SendInput(
            (uint)inputs.Length, inputs, Marshal.SizeOf<NativeMethods.INPUT>());
        AppendLog($"快速粘贴 Ctrl+V 发送 {sent}/{inputs.Length}");
    }

    private static void TypeText(string text)
    {
        string normalized = text.Replace("\r\n", "\n").Replace("\r", "\n");
        const int chunkSize = 300;

        for (int offset = 0; offset < normalized.Length; offset += chunkSize)
        {
            int length = Math.Min(chunkSize, normalized.Length - offset);
            var inputs = new List<NativeMethods.INPUT>(length * 2);

            for (int i = 0; i < length; i++)
            {
                char c = normalized[offset + i];
                // 换行也用 Unicode 字符发送，不按回车键，避免聊天框里直接提交。
                inputs.Add(KeyInput(0, c, KEYEVENTF_UNICODE));
                inputs.Add(KeyInput(0, c, KEYEVENTF_UNICODE | KEYEVENTF_KEYUP));
            }

            if (inputs.Count == 0)
                continue;

            NativeMethods.INPUT[] array = inputs.ToArray();
            uint sent = NativeMethods.SendInput(
                (uint)array.Length, array, Marshal.SizeOf<NativeMethods.INPUT>());

            AppendLog($"SendInput 发送 {sent}/{array.Length}");

            if (sent != array.Length)
                throw new InvalidOperationException("SendInput 只发送了部分字符");

            if (offset + length < normalized.Length)
                Thread.Sleep(5);
        }
    }

    /// <summary>
    /// 从嵌入资源加载自绘的鼠标中键托盘图标；失败则退回系统默认图标。
    /// </summary>
    private static Icon LoadTrayIcon()
    {
        try
        {
            using var stream = typeof(TrayContext).Assembly
                .GetManifestResourceStream("PrimaryPaste.res.mouse.ico");
            if (stream != null)
                return new Icon(stream);
        }
        catch
        {
        }
        return SystemIcons.Application;
    }

    /// <summary>
    /// 从嵌入资源加载统一风格的菜单图标。
    /// </summary>
    private static Image? MenuIcon(string name)
    {
        try
        {
            using var stream = typeof(TrayContext).Assembly
                .GetManifestResourceStream($"PrimaryPaste.res.menu_{name}.png");
            return stream == null ? null : new Bitmap(stream);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 圆角菜单渲染器：白色底、圆角蓝色高亮、细分隔线，接近 Win11 系统菜单风格。
    /// </summary>
    private sealed class ModernMenuRenderer : ToolStripProfessionalRenderer
    {
        public ModernMenuRenderer() : base(new ModernColorTable()) { }

        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
        {
            if (!e.Item.Enabled || e.Item.Tag is "static")
                return;

            var rect = new Rectangle(2, 1, e.Item.Width - 4, e.Item.Height - 2);
            if (e.Item.Selected)
            {
                using var path = RoundRectPath(rect, 5);
                using var brush = new SolidBrush(e.Item.Pressed
                    ? Color.FromArgb(47, 128, 237)
                    : Color.FromArgb(232, 241, 254));
                e.Graphics.FillPath(brush, path);
            }
        }

        protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
        {
            int y = e.Item.Height / 2;
            using var pen = new Pen(Color.FromArgb(226, 230, 236));
            e.Graphics.DrawLine(pen, 10, y, e.Item.Width - 10, y);
        }

        protected override void OnRenderImageMargin(ToolStripRenderEventArgs e)
        {
            using var brush = new SolidBrush(Color.White);
            e.Graphics.FillRectangle(brush, e.AffectedBounds);
        }

        private static GraphicsPath RoundRectPath(Rectangle r, int radius)
        {
            var path = new GraphicsPath();
            path.AddArc(r.X, r.Y, radius * 2, radius * 2, 180, 90);
            path.AddArc(r.Right - radius * 2, r.Y, radius * 2, radius * 2, 270, 90);
            path.AddArc(r.Right - radius * 2, r.Bottom - radius * 2, radius * 2, radius * 2, 0, 90);
            path.AddArc(r.X, r.Bottom - radius * 2, radius * 2, radius * 2, 90, 90);
            path.CloseFigure();
            return path;
        }
    }

    private sealed class ModernColorTable : ProfessionalColorTable
    {
        public override Color ToolStripDropDownBackground => Color.White;
        public override Color MenuStripGradientBegin => Color.White;
        public override Color MenuStripGradientEnd => Color.White;
        public override Color MenuItemSelected => Color.FromArgb(232, 241, 254);
        public override Color MenuItemBorder => Color.Transparent;
        public override Color SeparatorDark => Color.FromArgb(226, 230, 236);
        public override Color SeparatorLight => Color.White;
        public override Color ImageMarginGradientBegin => Color.White;
        public override Color ImageMarginGradientMiddle => Color.White;
        public override Color ImageMarginGradientEnd => Color.White;
        public override Color CheckBackground => Color.FromArgb(47, 128, 237);
    }

    /// <summary>
    /// 读剪贴板纯文本；被其他程序锁定时返回空并通过 failed 告知调用方。
    /// </summary>
    private static string ReadClipboardTextSafely(out bool failed)
    {
        failed = false;
        try
        {
            return Clipboard.GetText() ?? string.Empty;
        }
        catch
        {
            failed = true;
            return string.Empty;
        }
    }

    private static NativeMethods.INPUT KeyInput(ushort virtualKey, ushort scanCode, uint flags)
        => KeyInput(virtualKey, scanCode, flags, IntPtr.Zero);

    private static NativeMethods.INPUT KeyInput(ushort virtualKey, ushort scanCode, uint flags, IntPtr extraInfo)
    {
        return new NativeMethods.INPUT
        {
            type = INPUT_KEYBOARD,
            U = new NativeMethods.INPUTUNION
            {
                ki = new NativeMethods.KEYBDINPUT
                {
                    wVk = virtualKey,
                    wScan = scanCode,
                    dwFlags = flags,
                    time = 0,
                    dwExtraInfo = extraInfo
                }
            }
        };
    }

    private static void AppendLog(string message)
    {
        try
        {
            string? dir = Path.GetDirectoryName(LogPath);
            if (dir != null)
                Directory.CreateDirectory(dir);
            if (File.Exists(LogPath) && new FileInfo(LogPath).Length > 1024 * 1024)
                File.Delete(LogPath);
            File.AppendAllText(LogPath, $"{DateTime.Now:HH:mm:ss.fff} {message}{Environment.NewLine}");
        }
        catch
        {
        }
    }

    /// <summary>
    /// 后台线程更新托盘状态：必须切回 UI 线程，否则跨线程访问控件会抛异常。
    /// </summary>
    private void UpdateMenuOnUi()
    {
        try
        {
            if (_invokeForm.InvokeRequired)
                _invokeForm.BeginInvoke(new Action(UpdateMenu));
            else
                UpdateMenu();
        }
        catch
        {
        }
    }

    private void UpdateMenu()
    {
        string preview = Preview(_primary);
        _statusItem.Text = string.IsNullOrEmpty(_primary) ? "主选择：（空）" : "主选择：" + preview;
        _toggleItem.Text = _enabled ? "已启用（点击停用）" : "已停用（点击启用）";
        _clearItem.Enabled = !string.IsNullOrEmpty(_primary);
        _startupItem.Text = IsStartupEnabled() ? "开机自启（点击关闭）" : "开机自启（点击开启）";
        _tray.Text = string.IsNullOrEmpty(_primary) ? "PrimaryPaste - 主选择为空" : "PrimaryPaste - " + preview;
    }

    private static string Preview(string text)
    {
        if (string.IsNullOrEmpty(text))
            return "（空）";

        string oneLine = text.Replace("\r", " ").Replace("\n", " ").Trim();
        // [..48] 依赖 .NET Core 的 System.Range，net48 没有，改用 Substring。
        return oneLine.Length <= 48 ? oneLine : oneLine.Substring(0, 48) + "…";
    }

    private static bool IsStartupEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", false);
        return key?.GetValue("PrimaryPaste") is string value
            // Contains(string, StringComparison) 是 .NET Core 2.1+ 重载，net48 无。
            && value.IndexOf("PrimaryPaste.exe", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    private void ToggleStartup()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true);
            if (key == null)
                return;

            if (IsStartupEnabled())
                key.DeleteValue("PrimaryPaste", false);
            else
                key.SetValue("PrimaryPaste", $"\"{Application.ExecutablePath}\"");

            UpdateMenu();
        }
        catch
        {
            _tray.ShowBalloonTip(2000, "PrimaryPaste", "设置开机自启失败。", ToolTipIcon.Warning);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            if (_mouseHook != IntPtr.Zero)
                NativeMethods.UnhookWindowsHookEx(_mouseHook);
            if (_keyHook != IntPtr.Zero)
                NativeMethods.UnhookWindowsHookEx(_keyHook);

            _captureTimer.Dispose();

            // 停止后台 STA 线程的消息循环。
            Form? worker = _workerForm;
            if (worker != null && !worker.IsDisposed)
            {
                try { worker.BeginInvoke(new Action(() => Application.ExitThread())); }
                catch { }
            }

            _tray.Dispose();
            _menu.Dispose();
            _invokeForm.Dispose();
        }
        base.Dispose(disposing);
    }

    private static class NativeMethods
    {
        internal delegate IntPtr LowLevelProc(int nCode, IntPtr wParam, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential)]
        internal struct POINT
        {
            public int X;
            public int Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct MSLLHOOKSTRUCT
        {
            public POINT pt;
            public uint mouseData;
            public uint flags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct KBDLLHOOKSTRUCT
        {
            public uint vkCode;
            public uint scanCode;
            public uint flags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct INPUT
        {
            public uint type;
            public INPUTUNION U;
        }

        [StructLayout(LayoutKind.Explicit)]
        internal struct INPUTUNION
        {
            [FieldOffset(0)] public KEYBDINPUT ki;
            [FieldOffset(0)] public MOUSEINPUT mi;
            [FieldOffset(0)] public HARDWAREINPUT hi;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct KEYBDINPUT
        {
            public ushort wVk;
            public ushort wScan;
            public uint dwFlags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct MOUSEINPUT
        {
            public int dx;
            public int dy;
            public uint mouseData;
            public uint dwFlags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct HARDWAREINPUT
        {
            public uint uMsg;
            public ushort wParamL;
            public ushort wParamH;
        }

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        internal static extern IntPtr SetWindowsHookEx(int idHook, LowLevelProc lpfn, IntPtr hMod, uint dwThreadId);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool UnhookWindowsHookEx(IntPtr hhk);

        [DllImport("user32.dll")]
        internal static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        internal static extern short GetKeyState(int nVirtKey);

        [DllImport("user32.dll", SetLastError = true)]
        internal static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

        [DllImport("kernel32.dll", CharSet = CharSet.Auto)]
        internal static extern IntPtr GetModuleHandle(string? lpModuleName);

        [DllImport("user32.dll")]
        internal static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        internal static extern uint GetClipboardSequenceNumber();

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        internal static extern int GetClassName(
            IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);
    }
}
