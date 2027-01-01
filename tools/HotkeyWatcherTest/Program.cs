using Starshot.Features.Setting;
using Vanara.PInvoke;

namespace HotkeyWatcherTest;

/// <summary>
/// GameHotkeyWatcher 轮询决策逻辑的自动化验证。
/// 全程模拟键状态驱动 PollOnce，无窗口、无键盘注入、无前台干扰。
/// 运行：dotnet run（退出码非 0 = 有断言失败）。
/// </summary>
internal static class Program
{
    private const int Id = 44445; // Alt + W
    private const uint ModsAlt = (uint)User32.HotKeyModifiers.MOD_ALT;
    private const uint ModsAltNoRepeat =
        (uint)User32.HotKeyModifiers.MOD_ALT | (uint)User32.HotKeyModifiers.MOD_NOREPEAT;
    private const uint KeyW = (uint)User32.VK.VK_W;

    private static int _passed;
    private static int _failed;

    private static void Check(string name, bool condition)
    {
        if (condition)
        {
            _passed++;
            Console.WriteLine($"  PASS  {name}");
        }
        else
        {
            _failed++;
            Console.WriteLine($"  FAIL  {name}");
        }
    }

    /// <summary>模拟一轮轮询：down 为当前按下的 VK 集合，返回触发的 id 列表。</summary>
    private static List<int> Poll(
        Dictionary<int, bool> prevStates,
        HashSet<int> down,
        (uint, uint)? combo,
        Func<int, bool>? systemHandledRecently = null,
        bool selfForeground = false
    )
    {
        var fired = new List<int>();
        GameHotkeyWatcher.PollOnce(
            vk => down.Contains(vk),
            id => id == Id ? combo : null, // 仅 44445 配置了该组合，其余 id 视为未配置
            systemHandledRecently ?? (_ => false),
            () => selfForeground,
            fired.Add,
            prevStates
        );
        return fired;
    }

    /// <summary>始终按着 Alt+W 的键状态（配合自管理的 prevStates 使用）。</summary>
    private static bool AltWDown(int vk) => vk is (int)User32.VK.VK_MENU or (int)User32.VK.VK_W;

    private static void Main()
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        Console.WriteLine("== GameHotkeyWatcher 逻辑验证（模拟驱动，无输入注入）==");

        // ---- 1. 上升沿触发、按住不重复 ----
        var prev = new Dictionary<int, bool>();
        var down = new HashSet<int> { (int)User32.VK.VK_MENU, (int)User32.VK.VK_W };
        (uint, uint)? combo = (ModsAlt, KeyW);
        Check("1a 按下沿首次触发", Poll(prev, down, combo).SequenceEqual(new[] { Id }));
        Check("1b 按住期间不重复触发", Poll(prev, down, combo).Count == 0);
        Check("1c 继续按住仍不触发", Poll(prev, down, combo).Count == 0);

        // ---- 2. 松开后再按再次触发 ----
        down.Remove((int)User32.VK.VK_W);
        Check("2a 松开不触发", Poll(prev, down, combo).Count == 0);
        down.Add((int)User32.VK.VK_W);
        Check("2b 再次按下再次触发", Poll(prev, down, combo).SequenceEqual(new[] { Id }));

        // ---- 3. 修饰键 / 主键不满足不触发 ----
        var prevOnly = new Dictionary<int, bool>();
        Check(
            "3a 仅主键无 Alt 不触发",
            Poll(prevOnly, new HashSet<int> { (int)User32.VK.VK_W }, combo).Count == 0
        );
        Check(
            "3b 仅 Alt 无主键不触发",
            Poll(prevOnly, new HashSet<int> { (int)User32.VK.VK_MENU }, combo).Count == 0
        );
        Check(
            "3c 错误主键不触发",
            Poll(
                prevOnly,
                new HashSet<int> { (int)User32.VK.VK_MENU, (int)User32.VK.VK_Q },
                combo
            ).Count == 0
        );

        // ---- 4. 先键后修饰键（顺序无关）----
        var prevOrder = new Dictionary<int, bool>();
        var orderDown = new HashSet<int> { (int)User32.VK.VK_W };
        Check("4a 只有主键（Alt 未按）不触发", Poll(prevOrder, orderDown, combo).Count == 0);
        orderDown.Add((int)User32.VK.VK_MENU); // 补按 Alt —— 组合此刻成立
        Check(
            "4b 补按修饰键后组合成立触发",
            Poll(prevOrder, orderDown, combo).SequenceEqual(new[] { Id })
        );

        // ---- 5. MOD_NOREPEAT 位不影响修饰键判断 ----
        var prevNr = new Dictionary<int, bool>();
        Check(
            "5 MOD_NOREPEAT 位忽略，正常触发",
            Poll(prevNr, down, (ModsAltNoRepeat, KeyW)).SequenceEqual(new[] { Id })
        );

        // ---- 6. WM_HOTKEY 去重：系统路径刚处理过则跳过（桌面防双发，真实时钟）----
        var prevDedup = new Dictionary<int, bool>();
        int dedupHits = 0;
        GameHotkeyWatcher.NoteSystemHandled(Id); // 模拟 WM_HOTKEY 刚到达
        GameHotkeyWatcher.PollOnce(
            AltWDown,
            id => id == Id ? combo : null,
            GameHotkeyWatcher.IsSystemHandledRecently,
            () => false,
            _ => dedupHits++,
            prevDedup
        );
        Check("6a 去重窗口内同一次按下不双发", dedupHits == 0);
        System.Threading.Thread.Sleep(160); // 越过 150ms 去重窗口
        prevDedup[Id] = false; // 模拟一次"松开→再按"的新按下沿
        int afterWindow = 0;
        GameHotkeyWatcher.PollOnce(
            AltWDown,
            id => id == Id ? combo : null,
            GameHotkeyWatcher.IsSystemHandledRecently,
            () => false,
            _ => afterWindow++,
            prevDedup
        );
        Check("6b 去重窗口过期后新按下沿触发", afterWindow == 1);
        Check("6c 去重窗口过期后查询返回 false", !GameHotkeyWatcher.IsSystemHandledRecently(Id));

        // ---- 7. 自家前台跳过 + 沿状态推进 ----
        var prevSelf = new Dictionary<int, bool>();
        int selfFired = 0;
        GameHotkeyWatcher.PollOnce(
            AltWDown,
            id => id == Id ? combo : null,
            _ => false,
            () => true,
            _ => selfFired++,
            prevSelf
        );
        Check("7a 自家进程前台不触发", selfFired == 0);
        Check("7b 按键沿状态已推进为按下", prevSelf.TryGetValue(Id, out bool sd) && sd);
        int selfFired2 = 0;
        GameHotkeyWatcher.PollOnce(
            AltWDown,
            id => id == Id ? combo : null,
            _ => false,
            () => false,
            _ => selfFired2++,
            prevSelf
        );
        Check("7c 持续按住且前台恢复不补触发（需重新按下）", selfFired2 == 0);

        // ---- 8. 未配置 / 主键为 0 的快捷键跳过 ----
        var prevEmpty = new Dictionary<int, bool>();
        Check("8a 未配置组合不触发", Poll(prevEmpty, down, null).Count == 0);
        Check("8b 主键为 0 视为未配置", Poll(prevEmpty, down, (ModsAlt, 0)).Count == 0);

        // ---- 9. MOD_WIN 左右键任一成立 ----
        (uint, uint)? winCombo = ((uint)User32.HotKeyModifiers.MOD_WIN, KeyW);
        var prevWin = new Dictionary<int, bool>();
        Check(
            "9a 左 Win 成立",
            Poll(
                    prevWin,
                    new HashSet<int> { (int)User32.VK.VK_LWIN, (int)User32.VK.VK_W },
                    winCombo
                )
                .SequenceEqual(new[] { Id })
        );
        var prevWin2 = new Dictionary<int, bool>();
        Check(
            "9b 右 Win 成立",
            Poll(
                    prevWin2,
                    new HashSet<int> { (int)User32.VK.VK_RWIN, (int)User32.VK.VK_W },
                    winCombo
                )
                .SequenceEqual(new[] { Id })
        );

        // ---- 10. 多修饰键组合 Alt+Ctrl+W ----
        (uint, uint)? combo2 = (
            (uint)User32.HotKeyModifiers.MOD_ALT | (uint)User32.HotKeyModifiers.MOD_CONTROL,
            KeyW
        );
        var prev2 = new Dictionary<int, bool>();
        Check(
            "10a 缺 Ctrl 不触发",
            Poll(
                prev2,
                new HashSet<int> { (int)User32.VK.VK_MENU, (int)User32.VK.VK_W },
                combo2
            ).Count == 0
        );
        var prev3 = new Dictionary<int, bool>();
        Check(
            "10b Alt+Ctrl+W 触发",
            Poll(
                    prev3,
                    new HashSet<int>
                    {
                        (int)User32.VK.VK_MENU,
                        (int)User32.VK.VK_CONTROL,
                        (int)User32.VK.VK_W,
                    },
                    combo2
                )
                .SequenceEqual(new[] { Id })
        );

        // ---- 11. 常量与 id 覆盖 ----
        Check(
            "11 快捷键 id 列表与 HotkeyManager 一致",
            GameHotkeyWatcher.HotkeyIds.SequenceEqual(
                new[] { 44445, 44446, 44447, 44448, 44449, 44450 }
            )
        );
        Check("11b 轮询周期 15ms", GameHotkeyWatcher.PollIntervalMs == 15);
        Check("11c 去重窗口 150ms", GameHotkeyWatcher.SystemHandledDedupMs == 150);

        Console.WriteLine($"\n结果：{_passed} 通过，{_failed} 失败");
        Environment.Exit(_failed == 0 ? 0 : 1);
    }
}
