using System;
using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Composition;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Starshot.Features.Setting;
using Starshot.Frameworks;
using Starshot.Helpers;
using Starshot.Language;
using Vanara.PInvoke;
using Windows.Foundation;
using Windows.Graphics;

namespace Starshot.Features.Recording;

internal enum RecordingIndicatorState
{
    Recording,
    Saving,
    Saved,
    Error,
}

/// <summary>
/// 录屏指示浮窗：录制中红点+计时+HDR/SDR+fps，点击停止；随后依次显示 保存中/已保存(点击定位文件)/失败。
/// 始终 WDA_EXCLUDEFROMCAPTURE（0x11），不进录屏画面。
/// </summary>
public sealed partial class RecordingIndicatorWindow : WindowEx
{
    /// <summary>
    /// 浮窗是复用的：隐藏用 AppWindow.Hide()，Ctrl+W 的 WM_CLOSE 会真销毁常驻窗口。
    /// </summary>
    protected override bool SupportsCtrlWClose => false;

    private const double MinWindowWidth = 140;
    private const double MaxWindowWidth = 380;
    private const double MinWindowHeight = 44;
    private const int MarginDip = 16;

    private readonly ILogger<RecordingIndicatorWindow> _logger =
        AppConfig.GetLogger<RecordingIndicatorWindow>();

    private RecordingIndicatorState _state;
    private ScreenRecorder? _recorder;
    private DispatcherTimer? _elapsedTimer;
    private CancellationTokenSource? _hideCts;
    private string? _savedFile;
    private nint _monitor;
    private Visual? _contentVisual;
    private Vector3KeyFrameAnimation? _showAnimation;
    private long _lastShowAnimationTs;

    public RecordingIndicatorWindow()
    {
        InitializeComponent();
        SystemBackdrop = new TransparentBackdrop();
        InitializeWindow();
        this.Closed += RecordingIndicatorWindow_Closed;
    }

    private void InitializeWindow()
    {
        AppWindow.TitleBar.ExtendsContentIntoTitleBar = true;
        AppWindow.IsShownInSwitchers = false;
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.IsMaximizable = false;
            presenter.IsResizable = false;
            presenter.SetBorderAndTitleBar(false, false);
            presenter.IsAlwaysOnTop = true;
            User32.WindowStyles style = (User32.WindowStyles)
                User32.GetWindowLong(WindowHandle, User32.WindowLongFlags.GWL_STYLE);
            style &= ~User32.WindowStyles.WS_DLGFRAME;
            User32.SetWindowLong(WindowHandle, User32.WindowLongFlags.GWL_STYLE, (nint)style);
            User32.WindowStylesEx styleEx = (User32.WindowStylesEx)
                User32.GetWindowLong(WindowHandle, User32.WindowLongFlags.GWL_EXSTYLE);
            styleEx |= User32.WindowStylesEx.WS_EX_TOPMOST;
            User32.SetWindowLong(WindowHandle, User32.WindowLongFlags.GWL_EXSTYLE, (nint)styleEx);
        }
        // 录制指示窗任何时候都不能进画面，恒 0x11（不受 HideInfoWindowFromCapture 设置影响）
        SetWindowDisplayAffinity(WindowHandle, 0x11u);
    }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetWindowDisplayAffinity(IntPtr hwnd, uint dwAffinity);

    [LibraryImport("Shcore.dll")]
    private static partial int GetDpiForMonitor(
        nint hmonitor,
        int dpiType,
        out uint dpiX,
        out uint dpiY
    );

    private void RecordingIndicatorWindow_Closed(object sender, WindowEventArgs args)
    {
        _hideCts?.Cancel();
        StopElapsedTimer();
        this.Closed -= RecordingIndicatorWindow_Closed;
    }

    /// <summary>
    /// 录制开始：红点 + 计时 + HDR/SDR + fps，定位到录制屏右上角，点击停止
    /// </summary>
    internal void ShowRecording(nint monitor, ScreenRecorder recorder, bool hdr, int fps)
    {
        try
        {
            _recorder = recorder;
            _savedFile = null;
            _monitor = monitor;
            _hideCts?.Cancel();
            _state = RecordingIndicatorState.Recording;
            Ellipse_RecDot.Visibility = Visibility.Visible;
            ProgressRing_Saving.Visibility = Visibility.Collapsed;
            FontIcon_Saved.Visibility = Visibility.Collapsed;
            FontIcon_Error.Visibility = Visibility.Collapsed;
            TextBlock_State.Text = "00:00";
            TextBlock_Tag.Text = hdr ? "HDR" : "SDR";
            Border_Tag.Visibility = Visibility.Visible;
            TextBlock_Fps.Text = $"{fps} FPS";
            TextBlock_Fps.Visibility = Visibility.Visible;
            TextBlock_Detail.Visibility = Visibility.Collapsed;
            DisplayWindow();
            StartElapsedTimer();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "RecordingIndicatorWindow.ShowRecording");
        }
    }

    /// <summary>
    /// 正在写盘
    /// </summary>
    public void ShowSaving()
    {
        try
        {
            _state = RecordingIndicatorState.Saving;
            StopElapsedTimer();
            _recorder = null;
            Ellipse_RecDot.Visibility = Visibility.Collapsed;
            ProgressRing_Saving.Visibility = Visibility.Visible;
            TextBlock_State.Text = Lang.Record_Saving;
            Border_Tag.Visibility = Visibility.Collapsed;
            TextBlock_Fps.Visibility = Visibility.Collapsed;
            TextBlock_Detail.Visibility = Visibility.Collapsed;
            DisplayWindow();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "RecordingIndicatorWindow.ShowSaving");
        }
    }

    /// <summary>
    /// 保存成功：文件名一行（截断显示），点击用资源管理器定位文件；InfoWindowDuration 后自动隐藏
    /// </summary>
    public void ShowSaved(string file)
    {
        try
        {
            _savedFile = file;
            _state = RecordingIndicatorState.Saved;
            StopElapsedTimer();
            _recorder = null;
            Ellipse_RecDot.Visibility = Visibility.Collapsed;
            ProgressRing_Saving.Visibility = Visibility.Collapsed;
            FontIcon_Saved.Visibility = Visibility.Visible;
            FontIcon_Error.Visibility = Visibility.Collapsed;
            TextBlock_State.Text = Lang.Record_Saved;
            Border_Tag.Visibility = Visibility.Collapsed;
            TextBlock_Fps.Visibility = Visibility.Collapsed;
            TextBlock_Detail.Text = Path.GetFileName(file);
            TextBlock_Detail.TextWrapping = TextWrapping.NoWrap;
            TextBlock_Detail.Visibility = Visibility.Visible;
            DisplayWindow();
            _ = AutoHideAsync(AppConfig.InfoWindowDuration);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "RecordingIndicatorWindow.ShowSaved");
        }
    }

    /// <summary>
    /// 失败：主行"录制失败"，明细行放错误文本（可换行，窗宽上限 ~360 DIP），6 秒后自动隐藏。
    /// monitor=0 时贴光标所在屏。
    /// </summary>
    public void ShowError(string message, nint monitor = 0)
    {
        try
        {
            _state = RecordingIndicatorState.Error;
            StopElapsedTimer();
            _recorder = null;
            if (monitor == 0)
            {
                User32.GetCursorPos(out var pt);
                monitor = User32
                    .MonitorFromPoint(pt, User32.MonitorFlags.MONITOR_DEFAULTTONEAREST)
                    .DangerousGetHandle();
            }
            _monitor = monitor;
            Ellipse_RecDot.Visibility = Visibility.Collapsed;
            ProgressRing_Saving.Visibility = Visibility.Collapsed;
            FontIcon_Saved.Visibility = Visibility.Collapsed;
            FontIcon_Error.Visibility = Visibility.Visible;
            TextBlock_State.Text = Lang.Record_Failed;
            Border_Tag.Visibility = Visibility.Collapsed;
            TextBlock_Fps.Visibility = Visibility.Collapsed;
            TextBlock_Detail.Text = message;
            TextBlock_Detail.TextWrapping = TextWrapping.Wrap;
            TextBlock_Detail.Visibility = Visibility.Visible;
            DisplayWindow();
            _ = AutoHideAsync(6000);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "RecordingIndicatorWindow.ShowError");
        }
    }

    private void StartElapsedTimer()
    {
        StopElapsedTimer();
        _elapsedTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _elapsedTimer.Tick += (_, _) =>
        {
            var elapsed = _recorder?.Elapsed ?? TimeSpan.Zero;
            TextBlock_State.Text =
                elapsed.TotalHours >= 1
                    ? elapsed.ToString(@"h\:mm\:ss")
                    : elapsed.ToString(@"mm\:ss");
        };
        _elapsedTimer.Start();
    }

    private void StopElapsedTimer()
    {
        _elapsedTimer?.Stop();
        _elapsedTimer = null;
    }

    private async Task AutoHideAsync(int delayMs)
    {
        _hideCts?.Cancel();
        _hideCts = new CancellationTokenSource();
        var token = _hideCts.Token;
        try
        {
            await Task.Delay(delayMs, token);
            if (!token.IsCancellationRequested)
            {
                AppWindow.Hide();
            }
        }
        catch (TaskCanceledException) { }
    }

    private void DisplayWindow()
    {
        // 内容自适应：按状态量出期望尺寸（DIP），夹紧到 [140,380]x[44,~]，再乘屏 DPI
        RootGrid.Measure(new Size(MaxWindowWidth, double.PositiveInfinity));
        var desired = RootGrid.DesiredSize;
        double dipW = Math.Clamp(
            desired.Width > 0 ? desired.Width : 200,
            MinWindowWidth,
            MaxWindowWidth
        );
        double dipH = Math.Max(desired.Height, MinWindowHeight);

        nint monitor = _monitor;
        if (monitor == 0)
        {
            User32.GetCursorPos(out var pt);
            monitor = User32
                .MonitorFromPoint(pt, User32.MonitorFlags.MONITOR_DEFAULTTONEAREST)
                .DangerousGetHandle();
        }
        var hmon = new HMONITOR(monitor);
        User32.MONITORINFOEX monitorInfo = new()
        {
            cbSize = (uint)Marshal.SizeOf<User32.MONITORINFOEX>(),
        };
        User32.GetMonitorInfo(hmon, ref monitorInfo);
        var rcWork = monitorInfo.rcWork;
        uint dpi =
            GetDpiForMonitor(monitor, 0, out uint dpiX, out _) == 0
                ? dpiX
                : User32.GetDpiForSystem();
        float dpiScale = dpi / 96f;
        int width = (int)Math.Ceiling(dipW * dpiScale);
        int height = (int)Math.Ceiling(dipH * dpiScale);

        int targetX = rcWork.right - width - (int)(MarginDip * dpiScale);
        int targetY = rcWork.top + (int)(MarginDip * dpiScale);

        // 跨 DPI 屏移动会触发 WM_DPICHANGED，系统默认按比例调整 rect（位置偏）；
        // 连调两次：第一次触发 DPI 更新，第二次时 DPI 已匹配，落到精确位置
        AppWindow.MoveAndResize(new RectInt32(targetX, targetY, width, height));
        AppWindow.MoveAndResize(new RectInt32(targetX, targetY, width, height));
        AppWindow.Show(false);
        StartShowAnimation();
    }

    private void StartShowAnimation()
    {
        long ts = Stopwatch.GetTimestamp();
        if (ts - _lastShowAnimationTs < 0.6 * Stopwatch.Frequency)
        {
            return;
        }
        _contentVisual ??= ElementCompositionPreview.GetElementVisual(RootGrid);
        if (_showAnimation is null)
        {
            _showAnimation = _contentVisual.Compositor.CreateVector3KeyFrameAnimation();
            _showAnimation.InsertKeyFrame(1.0f, new Vector3(-320, 0, 0));
            _showAnimation.Duration = TimeSpan.FromSeconds(0.6);
        }
        _contentVisual.StartAnimation(nameof(_contentVisual.Offset), _showAnimation);
        _lastShowAnimationTs = ts;
    }

    private void RootGrid_Tapped(object sender, TappedRoutedEventArgs e)
    {
        try
        {
            if (_state == RecordingIndicatorState.Recording)
            {
                ScreenRecordService.Stop();
            }
            else if (_state == RecordingIndicatorState.Saved && _savedFile is not null)
            {
                Process.Start(
                    new ProcessStartInfo("explorer.exe", $"/select,\"{_savedFile}\"")
                    {
                        UseShellExecute = true,
                    }
                );
                AppWindow.Hide();
            }
            else if (_state == RecordingIndicatorState.Error)
            {
                AppWindow.Hide();
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "RecordingIndicatorWindow tap");
        }
    }
}
