using System;
using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using Vanara.PInvoke;
using Windows.Graphics;
using Windows.System;
using Windows.UI;

namespace Starshot.Frameworks;

public abstract partial class WindowEx : Window
{
    public IntPtr WindowHandle { get; private init; }

    private IntPtr InputSiteHandle { get; init; }

    public double UIScale => User32.GetDpiForWindow(WindowHandle) / 96d;

    public static Microsoft.UI.WindowId MainWindowId { get; protected set; }

    public WindowEx()
    {
        WindowHandle = (IntPtr)AppWindow.Id.Value;
        HWND bridge = (IntPtr)
            User32.FindWindowEx(
                WindowHandle,
                IntPtr.Zero,
                "Microsoft.UI.Content.DesktopChildSiteBridge",
                null
            );
        InputSiteHandle = (IntPtr)
            User32.FindWindowEx(bridge, IntPtr.Zero, "InputSiteWindowClass", null);
        windowSubclassProc = new(WindowSubclassProc);
        inputSiteSubclassProc = new(InputSiteSubclassProc);
        ComCtl32.SetWindowSubclass(WindowHandle, windowSubclassProc, 1001, IntPtr.Zero);
        ComCtl32.SetWindowSubclass(InputSiteHandle, inputSiteSubclassProc, 1002, IntPtr.Zero);
        System.Diagnostics.Debug.Assert(
            InputSiteHandle != IntPtr.Zero,
            "WindowEx: InputSiteHandle is zero — WM_HOTKEY will not be received"
        );
        // 首次激活时再挂 Ctrl+W：Content 由子类 InitializeComponent 设置，构造时还没有
        Activated += WindowEx_FirstActivated;
    }

    #region Ctrl+W Close


    private void WindowEx_FirstActivated(object sender, WindowActivatedEventArgs args)
    {
        Activated -= WindowEx_FirstActivated;
        // Window 不是 UIElement，加速键只能挂在内容根上
        if (!SupportsCtrlWClose || Content is not UIElement root)
        {
            return;
        }
        // 不关掉的话，鼠标悬停时可能冒出「Ctrl+W」的快捷键提示
        root.KeyboardAcceleratorPlacementMode = KeyboardAcceleratorPlacementMode.Hidden;
        KeyboardAccelerator accelerator = new()
        {
            Key = VirtualKey.W,
            Modifiers = VirtualKeyModifiers.Control,
        };
        accelerator.Invoked += CtrlWAccelerator_Invoked;
        root.KeyboardAccelerators.Add(accelerator);
    }

    /// <summary>
    /// 投递 WM_CLOSE，等价于点标题栏 ×；不能用 Close()——它走 Window.Closed 直接销毁窗口，
    /// 不经过 AppWindow.Closing，而「关窗即隐藏到托盘」「关窗即取消下载」这类逻辑都写在 Closing 里。
    /// </summary>
    private void CtrlWAccelerator_Invoked(
        KeyboardAccelerator sender,
        KeyboardAcceleratorInvokedEventArgs args
    )
    {
        if (!CanCloseWithCtrlW())
        {
            return;
        }
        args.Handled = true;
        User32.PostMessage(
            WindowHandle,
            (uint)User32.WindowMessage.WM_CLOSE,
            IntPtr.Zero,
            IntPtr.Zero
        );
    }

    /// <summary>
    /// 子类返回 false 可放行 Ctrl+W（如窗口内正在录制热键，组合键要归录制框）。
    /// </summary>
    protected virtual bool CanCloseWithCtrlW() => true;

    /// <summary>
    /// 是否支持 Ctrl+W 关窗。默认支持；窗口被复用时（关闭只是移出屏幕、不销毁）要覆盖为 false，
    /// 否则加速键会真把常驻窗口销毁掉。
    /// </summary>
    protected virtual bool SupportsCtrlWClose => true;

    #endregion

    #region Message Loop


    private readonly ComCtl32.SUBCLASSPROC windowSubclassProc;

    private readonly ComCtl32.SUBCLASSPROC inputSiteSubclassProc;

    protected virtual unsafe IntPtr WindowSubclassProc(
        HWND hWnd,
        uint uMsg,
        IntPtr wParam,
        IntPtr lParam,
        nuint uIdSubclass,
        IntPtr dwRefData
    )
    {
        return ComCtl32.DefSubclassProc(hWnd, uMsg, wParam, lParam);
    }

    protected virtual unsafe IntPtr InputSiteSubclassProc(
        HWND hWnd,
        uint uMsg,
        IntPtr wParam,
        IntPtr lParam,
        nuint uIdSubclass,
        IntPtr dwRefData
    )
    {
        return ComCtl32.DefSubclassProc(hWnd, uMsg, wParam, lParam);
    }

    #endregion


    #region Window Method


    public virtual void Show()
    {
        AppWindow.Show(true);
        AppWindow.MoveInZOrderAtTop();
        User32.ShowWindow(WindowHandle, ShowWindowCommand.SW_SHOWNORMAL);
        User32.SetForegroundWindow(WindowHandle);
    }

    public virtual void Hide()
    {
        AppWindow.Hide();
    }

    public virtual void Minimize()
    {
        User32.ShowWindow(WindowHandle, ShowWindowCommand.SW_MINIMIZE);
    }

    public virtual void CenterInScreen(int? width = null, int? height = null)
    {
        width = width <= 0 ? null : width;
        height = height <= 0 ? null : height;
        DisplayArea display = DisplayArea.GetFromWindowId(MainWindowId, DisplayAreaFallback.Nearest)
            ?? DisplayArea.Primary;
        CenterInScreen(display, width, height);
    }

    /// <summary>
    /// 居中到指定显示器（DPI 换算见 <see cref="WindowPlacement.CenterInScreen"/>）。
    /// </summary>
    public virtual void CenterInScreen(
        DisplayArea displayArea,
        int? width = null,
        int? height = null
    )
    {
        WindowPlacement.CenterInScreen(AppWindow, displayArea, width, height);
    }

    public void SetIcon(string? iconPath = null)
    {
        if (string.IsNullOrWhiteSpace(iconPath))
        {
            nint hInstance = Kernel32.GetModuleHandle(null).DangerousGetHandle();
            nint hIcon = User32.LoadIcon(hInstance, "#32512").DangerousGetHandle();
            AppWindow.SetIcon(Win32Interop.GetIconIdFromIcon(hIcon));
        }
        else
        {
            AppWindow.SetIcon(iconPath);
        }
    }

    #endregion


    #region Theme


    public void SetDragRectangles(params RectInt32[] value)
    {
        if (
            AppWindowTitleBar.IsCustomizationSupported()
            && AppWindow.TitleBar.ExtendsContentIntoTitleBar == true
        )
        {
            AppWindow.TitleBar.SetDragRectangles(value);
        }
    }

    public void AdaptTitleBarButtonColorToActuallTheme()
    {
        if (
            AppWindowTitleBar.IsCustomizationSupported()
            && AppWindow.TitleBar.ExtendsContentIntoTitleBar == true
        )
        {
            var titleBar = AppWindow.TitleBar;
            titleBar.ButtonBackgroundColor = Colors.Transparent;
            titleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
            if (Content is FrameworkElement element)
            {
                switch (element.ActualTheme)
                {
                    case ElementTheme.Default:
                        break;
                    case ElementTheme.Light:
                        titleBar.ButtonForegroundColor = Colors.Black;
                        titleBar.ButtonHoverForegroundColor = Colors.Black;
                        titleBar.ButtonHoverBackgroundColor = Color.FromArgb(
                            0x20,
                            0x00,
                            0x00,
                            0x00
                        );
                        titleBar.ButtonInactiveForegroundColor = Color.FromArgb(
                            0xFF,
                            0x99,
                            0x99,
                            0x99
                        );
                        break;
                    case ElementTheme.Dark:
                        titleBar.ButtonForegroundColor = Colors.White;
                        titleBar.ButtonHoverForegroundColor = Colors.White;
                        titleBar.ButtonHoverBackgroundColor = Color.FromArgb(
                            0x20,
                            0xFF,
                            0xFF,
                            0xFF
                        );
                        titleBar.ButtonInactiveForegroundColor = Color.FromArgb(
                            0xFF,
                            0x99,
                            0x99,
                            0x99
                        );
                        break;
                    default:
                        break;
                }
            }
        }
    }

    public virtual void ChangeAccentColor(Color? backColor = null, Color? foreColor = null)
    {
        if (Content is FrameworkElement element)
        {
            if (element.ActualTheme is ElementTheme.Dark)
            {
                element.RequestedTheme = ElementTheme.Light;
                element.RequestedTheme = ElementTheme.Dark;
            }
            if (element.ActualTheme is ElementTheme.Light)
            {
                element.RequestedTheme = ElementTheme.Dark;
                element.RequestedTheme = ElementTheme.Light;
            }
        }
    }

    [return: MarshalAs(UnmanagedType.Bool)]
    [LibraryImport("uxtheme.dll", EntryPoint = "#132", SetLastError = true)]
    protected static partial bool ShouldAppsUseDarkMode();

    [return: MarshalAs(UnmanagedType.Bool)]
    [LibraryImport("uxtheme.dll", EntryPoint = "#138", SetLastError = true)]
    protected static partial bool ShouldSystemUseDarkMode();

    #endregion
}
