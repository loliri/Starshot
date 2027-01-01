using System;
using System.Collections.Generic;
using System.Threading;
using Vanara.PInvoke;

namespace Starshot.Features.Setting;

/// <summary>
/// 游戏内热键兜底监听（ReShade 同款机制）。
///
/// 原理：星际公民等游戏通过 Raw Input 注册键盘设备并带 RIDEV_NOHOTKEYS 标志，
/// 游戏窗口前台时 win32k 不再为系统热键生成 WM_HOTKEY，Starshot 的
/// RegisterHotKey 全部失效；但 GetAsyncKeyState 读取的是 win32k 的异步键状态表，
/// 由输入线程直接维护，与目标窗口的消息队列、热键处理完全无关——这正是
/// ReShade 的覆盖层热键在游戏内仍然生效的原因。
///
/// 实现：后台线程以 ~15ms 周期轮询各快捷键组合的 GetAsyncKeyState，
/// 检测"所有修饰键 + 主键"从松开到按下的上升沿，再触发与 WM_HOTKEY
/// 相同的动作分发。桌面场景下 RegisterHotKey 仍然有效，通过以下两级去重
/// 避免双发：
/// 1. WM_HOTKEY 到达时记录时间戳（<see cref="NoteSystemHandled"/>），
///    轮询在 150ms 内看到同一次按下沿时跳过；
/// 2. 前台窗口属于 Starshot 自身进程（区域选区浮层等）时跳过，
///    避免浮层交互期间重入触发。
///
/// 本文件只依赖 Vanara：轮询核心 <see cref="PollOnce"/> 的组合配置、键状态、
/// 去重与前台判断均由委托注入，测试工程可直接链接本文件做无输入注入的逻辑验证。
/// </summary>
internal static class GameHotkeyWatcher
{
    /// <summary>WM_HOTKEY 已处理同一按下的去重窗口（毫秒）。轮询周期 ~15ms，窗口取 10 倍余量。</summary>
    internal const int SystemHandledDedupMs = 150;

    /// <summary>轮询周期（毫秒）。足够快以命中快速点按（人手按下至少 ~50ms），又几乎不占 CPU。</summary>
    internal const int PollIntervalMs = 15;

    private static readonly object StateLock = new();

    /// <summary>每个快捷键上一轮轮询的"组合是否处于按下"状态（上升沿检测）。</summary>
    private static readonly Dictionary<int, bool> PrevDownStates = new();

    /// <summary>WM_HOTKEY 最近一次到达的时间戳（Environment.TickCount64），按快捷键 id 记录。</summary>
    private static readonly Dictionary<int, long> SystemHandledTicks = new();

    private static Action<int>? _dispatch;
    private static Func<bool>? _isEnabled;
    private static Thread? _thread;
    private static volatile bool _running;

    /// <summary>
    /// 启动轮询线程。重复调用只更新动作分发委托（热键组合全程读
    /// HotkeyManager 的实时配置，改键无需重启线程）；isEnabled 控制
    /// 轮询是否生效（每轮读取，设置页开关即时生效）。
    /// </summary>
    public static void Start(Action<int> dispatch, Func<bool>? isEnabled = null)
    {
        _dispatch = dispatch;
        _isEnabled = isEnabled;
        if (_running)
        {
            return;
        }
        _running = true;
        _thread = new Thread(PollLoop)
        {
            IsBackground = true,
            Name = "GameHotkeyWatcher",
            Priority = ThreadPriority.BelowNormal,
        };
        _thread.Start();
    }

    /// <summary>WM_HOTKEY 到达时由窗口过程调用，记录该快捷键刚被系统路径处理过。</summary>
    public static void NoteSystemHandled(int id)
    {
        lock (StateLock)
        {
            SystemHandledTicks[id] = Environment.TickCount64;
        }
    }

    private static void PollLoop()
    {
        while (_running)
        {
            try
            {
                if (_isEnabled?.Invoke() ?? true)
                {
                    PollOnce(
                        IsKeyDown,
                        GetConfiguredCombo,
                        IsSystemHandledRecently,
                        SelfIsForeground,
                        id => _dispatch?.Invoke(id),
                        PrevDownStates
                    );
                }
            }
            catch
            {
                // 轮询失败（如句柄类异常）不应中断监听；下一轮重试。
            }
            Thread.Sleep(PollIntervalMs);
        }
    }

    /// <summary>
    /// 单轮轮询（可测试核心）：对每个已配置快捷键做上升沿检测并按去重规则触发。
    /// prevStates 由调用方持有（真实线程持有 <see cref="PrevDownStates"/>，测试可注入）。
    /// getCombo 返回 null 表示该快捷键未配置（主键为 0），跳过。
    /// </summary>
    internal static void PollOnce(
        Func<int, bool> isKeyDown,
        Func<int, (uint Modifiers, uint Key)?> getCombo,
        Func<int, bool> isSystemHandledRecently,
        Func<bool> selfIsForeground,
        Action<int> fire,
        Dictionary<int, bool> prevStates
    )
    {
        foreach (int id in HotkeyIds)
        {
            (uint, uint)? combo = getCombo(id);
            if (combo is not (uint modifiers, uint key) || key == 0)
            {
                prevStates[id] = false;
                continue;
            }

            bool down = IsComboDown(modifiers, key, isKeyDown);
            bool prev = prevStates.TryGetValue(id, out bool p) && p;
            prevStates[id] = down;

            if (prev || !down)
            {
                continue;
            }

            if (isSystemHandledRecently(id))
            {
                continue;
            }
            if (selfIsForeground())
            {
                // 自家浮层在前台：不触发，但按键沿状态已更新，松开后可正常触发
                continue;
            }
            fire(id);
        }
    }

    /// <summary>测试用快捷键 id 列表（与 HotkeyManager 一致）。</summary>
    internal static readonly int[] HotkeyIds = { 44445, 44446, 44447, 44448, 44449, 44450 };

    /// <summary>真实快捷键配置：HotkeyManager 实时值（设置页改键即时生效）。
    /// 测试工程（HOTKEY_WATCHER_STANDALONE）无 HotkeyManager，返回 null 走"未配置"路径。</summary>
#if HOTKEY_WATCHER_STANDALONE
    private static (uint, uint)? GetConfiguredCombo(int id) => null;
#else
    private static (uint, uint)? GetConfiguredCombo(int id)
    {
        return HotkeyManager.GetHotkeyInfo(id) is { } info && info.Key != 0
            ? ((uint)info.Modifiers, (uint)info.Key)
            : null;
    }
#endif

    /// <summary>所有修饰键 + 主键当前是否按下（GetAsyncKeyState 高位）。</summary>
    private static bool IsComboDown(uint modifiers, uint key, Func<int, bool> isKeyDown)
    {
        if (!isKeyDown((int)key))
        {
            return false;
        }
        return IsModifierDown(modifiers, User32.HotKeyModifiers.MOD_ALT, isKeyDown)
            && IsModifierDown(modifiers, User32.HotKeyModifiers.MOD_CONTROL, isKeyDown)
            && IsModifierDown(modifiers, User32.HotKeyModifiers.MOD_SHIFT, isKeyDown)
            && IsModifierDown(modifiers, User32.HotKeyModifiers.MOD_WIN, isKeyDown);
    }

    /// <summary>
    /// 单个修饰键位检查：组合里要求该修饰键时，其 VK 必须按下；
    /// 组合里不要求时直接通过（MOD_NOREPEAT 等非修饰位一律忽略）。
    /// MOD_WIN 对左右 Win 键任一按下均成立。
    /// </summary>
    private static bool IsModifierDown(
        uint modifiers,
        User32.HotKeyModifiers modifier,
        Func<int, bool> isKeyDown
    )
    {
        if ((modifiers & (uint)modifier) == 0)
        {
            return true;
        }
        return modifier switch
        {
            User32.HotKeyModifiers.MOD_ALT => isKeyDown((int)User32.VK.VK_MENU),
            User32.HotKeyModifiers.MOD_CONTROL => isKeyDown((int)User32.VK.VK_CONTROL),
            User32.HotKeyModifiers.MOD_SHIFT => isKeyDown((int)User32.VK.VK_SHIFT),
            User32.HotKeyModifiers.MOD_WIN => isKeyDown((int)User32.VK.VK_LWIN)
                || isKeyDown((int)User32.VK.VK_RWIN),
            _ => true,
        };
    }

    /// <summary>真实键状态：win32k 异步键状态表（游戏无法屏蔽的读取通道）。</summary>
    private static bool IsKeyDown(int vk)
    {
        return (User32.GetAsyncKeyState((User32.VK)vk) & 0x8000) != 0;
    }

    internal static bool IsSystemHandledRecently(int id)
    {
        lock (StateLock)
        {
            return SystemHandledTicks.TryGetValue(id, out long tick)
                && Environment.TickCount64 - tick < SystemHandledDedupMs;
        }
    }

    /// <summary>
    /// 前台窗口是否属于本进程：区域选区浮层 / 主窗口激活期间跳过触发，
    /// 避免轮询与浮层内部按键处理互相干扰（等价 RegisterHotKey 在自家前台时的语义）。
    /// </summary>
    private static bool SelfIsForeground()
    {
        try
        {
            HWND hwnd = User32.GetForegroundWindow();
            if (hwnd.IsNull)
            {
                return false;
            }
            _ = User32.GetWindowThreadProcessId(hwnd, out uint pid);
            return pid == (uint)Environment.ProcessId;
        }
        catch
        {
            return false;
        }
    }
}
