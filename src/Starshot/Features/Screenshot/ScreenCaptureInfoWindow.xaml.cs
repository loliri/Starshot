using System;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.Extensions.Logging;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Effects;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;
using Starshot.Features.Setting;
using Starshot.Frameworks;
using Starshot.Helpers;
using Vanara.PInvoke;
using Windows.Foundation;
using Windows.Graphics;
using Windows.Graphics.DirectX;
using Windows.Storage;
using Windows.System;

namespace Starshot.Features.Screenshot;

[INotifyPropertyChanged]
public sealed partial class ScreenCaptureInfoWindow : WindowEx
{
    /// <summary>
    /// 浮窗是复用的：隐藏用 AppWindow.Hide()，Ctrl+W 的 WM_CLOSE 会真销毁常驻窗口。
    /// </summary>
    protected override bool SupportsCtrlWClose => false;

    private const int WindowWidth = 320;

    private const int WindowHeight = 100;

    private readonly ILogger<ScreenCaptureInfoWindow> _logger =
        AppConfig.GetLogger<ScreenCaptureInfoWindow>();

    public ScreenCaptureInfoWindow()
    {
        InitializeComponent();
        SystemBackdrop = new TransparentBackdrop();
        InitializeWindow();
        // 不能删除，防止在 SW_SHOWNOACTIVATE 显示后没有文字
        this.Bindings.Update();
        WeakReferenceMessenger.Default.Register<LanguageChangedMessage>(this, (_, _) =>
            this.Bindings.Update()
        );
        this.Closed += ScreenCaptureInfoWindow_Closed;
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
        ApplyCaptureAffinity();
    }

    /// <summary>
    /// 按设置应用 WDA_EXCLUDEFROMCAPTURE。关闭时置 WDA_NONE。
    /// </summary>
    public void ApplyCaptureAffinity()
    {
        SetWindowDisplayAffinity(WindowHandle, AppConfig.HideInfoWindowFromCapture ? 0x11u : 0x0u);
    }

    private void ScreenCaptureInfoWindow_Closed(object sender, WindowEventArgs args)
    {
        WeakReferenceMessenger.Default.UnregisterAll(this);
        this.Closed -= ScreenCaptureInfoWindow_Closed;
        Button_OpenImage.Click -= Button_OpenImage_Click;
        Button_OpenLog.Click -= Button_OpenLog_Click;
    }

    public bool IsSuccess
    {
        get;
        set => SetProperty(ref field, value);
    }

    public bool IsError
    {
        get;
        set => SetProperty(ref field, value);
    }

    private int _captureImageCount;

    private int _finishedImageCount;

    private bool _isCopy; // 仅复制模式：显示"已复制"而非"已保存"+打开按钮

    private string? _statusTextOverride; // OCR 复制等场景的状态文案覆盖（null=默认"已复制"）

    private bool _noCopyStatus; // 空结果等"非成功非失败"态：右侧图标转黄、小字改"未复制"

    private bool _canOpenClipboardImage; // 仅复制模式下右侧改为"打开"按钮，点击打开剪贴板图片

    private string? _errorTextOverride; // OCR 失败等场景的错误主文案覆盖（null=默认"截图失败"）

    private string? _lastFile;

    private CanvasImageSource _imageSource;

    private const int E_SURFACE_CONTENTS_LOST = unchecked((int)0x802B0020);

    private CancellationTokenSource? _cancellationTokenSource;

    private CancellationToken _openImageCancellationToken;

    // 区域路径（光标定位变体）的会话级缓存：首帧采样光标所在屏 + DPI，进度/成功更新复用，不跟手
    private bool _hasCursorMonitorRect;
    private RECT _cursorMonitorRect;
    private uint _cursorMonitorDpi;

    /// <summary>
    /// 开始截图后调用此方法显示信息
    /// </summary>
    /// <param name="hwnd"></param>
    /// <param name="bitmap"></param>
    /// <param name="maxCLL"></param>
    public void CaptureStart(nint hwnd, CanvasBitmap bitmap, float maxCLL = -1)
    {
        IsSuccess = true;
        IsError = false;
        _isCopy = false;
        _captureImageCount++;
        CropImage(bitmap, User32.GetDpiForWindow(hwnd), maxCLL);
        _cancellationTokenSource?.Cancel();
        DisplayWindow(hwnd, true);
    }

    /// <summary>
    /// 开始截图后调用此方法显示信息
    /// </summary>
    /// <param name="hwnd"></param>
    /// <param name="bitmap"></param>
    /// <param name="maxCLL"></param>
    public void CaptureStart(
        Microsoft.UI.DisplayId displayId,
        CanvasBitmap bitmap,
        float maxCLL = -1
    )
    {
        IsSuccess = true;
        IsError = false;
        _isCopy = false;
        _captureImageCount++;
        CropImage(bitmap, GetDpiForMonitor(displayId), maxCLL);
        _cancellationTokenSource?.Cancel();
        _hasCursorMonitorRect = false; // 新会话：让 DisplayWindow 重新采样光标所在屏
        DisplayWindow(true);
    }

    /// <summary>
    /// 截图成功后调用此方法来显示截图信息窗口
    /// </summary>
    /// <param name="hwnd"></param>
    /// <param name="bitmap"></param>
    /// <param name="file"></param>
    /// <param name="maxCLL"></param>
    public void CaptureSuccess(nint hwnd, CanvasBitmap bitmap, string file, float maxCLL = -1)
    {
        try
        {
            if (IsError)
            {
                CropImage(bitmap, User32.GetDpiForWindow(hwnd), maxCLL);
            }
            IsSuccess = true;
            IsError = false;
            _isCopy = false;
            _lastFile = file;
            _finishedImageCount++;
            _cancellationTokenSource?.Cancel();
            _cancellationTokenSource = new CancellationTokenSource();
            _openImageCancellationToken = _cancellationTokenSource.Token;
            DisplayWindow(hwnd, false, _cancellationTokenSource.Token);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "CaptureSuccess");
        }
    }

    public void CaptureSuccess(
        Microsoft.UI.DisplayId displayId,
        CanvasBitmap bitmap,
        string file,
        float maxCLL = -1
    )
    {
        try
        {
            if (IsError)
            {
                CropImage(bitmap, GetDpiForMonitor(displayId), maxCLL);
            }
            IsSuccess = true;
            IsError = false;
            _isCopy = false;
            _lastFile = file;
            _finishedImageCount++;
            _cancellationTokenSource?.Cancel();
            _cancellationTokenSource = new CancellationTokenSource();
            _openImageCancellationToken = _cancellationTokenSource.Token;
            DisplayWindow(false, _cancellationTokenSource.Token);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "CaptureSuccess");
        }
    }

    /// <summary>
    /// 仅复制成功：显示缩略图 + "已复制"，无文件；右侧默认无打开按钮，canOpenClipboardImage 时改为打开剪贴板图片。
    /// statusText 覆盖状态主文案（OCR 复制传"已复制识别文本"）；noCopy=true 表示
    /// 非成功非失败的中性态（未识别到文字）：右侧图标转黄、小字改"未复制"。
    /// canOpenClipboardImage=true 时右侧换成"打开"按钮，点击打开剪贴板图片。
    /// </summary>
    public void CaptureCopySuccess(
        Microsoft.UI.DisplayId displayId,
        CanvasBitmap? bitmap,
        float maxCLL = -1,
        string? statusText = null,
        bool noCopy = false,
        bool canOpenClipboardImage = false
    )
    {
        _statusTextOverride = statusText;
        _noCopyStatus = noCopy;
        _canOpenClipboardImage = canOpenClipboardImage;
        if (bitmap is null)
            return;
        try
        {
            IsSuccess = true;
            IsError = false;
            _isCopy = true;
            _captureImageCount++;
            _finishedImageCount++;
            _logger.LogInformation(
                "InfoWindow CaptureCopySuccess: total={Total}, finished={Finished}",
                _captureImageCount,
                _finishedImageCount
            );
            CropImage(bitmap, GetDpiForMonitor(displayId), maxCLL);
            _cancellationTokenSource?.Cancel();
            _cancellationTokenSource = new CancellationTokenSource();
            _openImageCancellationToken = _cancellationTokenSource.Token;
            _hasCursorMonitorRect = false; // copy-only 不走 CaptureStart，这里补重置：浮窗重新采样光标所在屏
            DisplayWindow(false, _cancellationTokenSource.Token);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "CaptureCopySuccess");
        }
    }

    [LibraryImport("Shcore.dll")]
    private static partial int GetDpiForMonitor(
        nint hmonitor,
        int dpiType,
        out uint dpiX,
        out uint dpiY
    );

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetWindowDisplayAffinity(IntPtr hwnd, uint dwAffinity);

    private static uint GetDpiForMonitor(Microsoft.UI.DisplayId displayId)
    {
        return GetDpiForMonitor((nint)displayId.Value);
    }

    private static uint GetDpiForMonitor(nint hmonitor)
    {
        // 失败时 out 参数是未写入的栈内存，检查 HRESULT；兜底改问系统 DPI（随用户缩放设置，
        // 如 150% 机器返回 144），不写死 96 以免高缩放用户浮窗尺寸失真
        return GetDpiForMonitor(hmonitor, 0, out uint dpiX, out _) == 0
            ? dpiX
            : User32.GetDpiForSystem();
    }

    /// <summary>
    /// 根据 _isCopy / complete 设置状态文字、图标、按钮（仅复制模式显示"已复制"，
    /// 需要时可改为打开剪贴板图片的按钮）
    /// </summary>
    private void ApplyStatusVisual()
    {
        bool complete = _finishedImageCount == _captureImageCount;
        if (_isCopy)
        {
            TextBlock_State.Text = _statusTextOverride ?? Lang.Common_CopiedToClipboard;
            if (_noCopyStatus)
            {
                // 中性态（未识别到文字）：图标黄、小字"未复制"——非成功非失败
                FontIcon_CopyStatus.Foreground = (
                    Application.Current.Resources["SystemFillColorCautionBrush"]
                    as Microsoft.UI.Xaml.Media.Brush
                )!;
                TextBlock_CopyStatusDetail.Text = Lang.Ocr_NotCopied;
            }
            else
            {
                // 单例复用：中性态染色后，正常复制要恢复绿对勾与"已复制"
                FontIcon_CopyStatus.Foreground = (
                    Application.Current.Resources["SystemFillColorSuccessBrush"]
                    as Microsoft.UI.Xaml.Media.Brush
                )!;
                TextBlock_CopyStatusDetail.Text = Lang.Starshot_InfoCopied;
            }
            ProgressRing_Process.Visibility = Visibility.Collapsed;
            // 与保存态同构：第二列显示完成勾；中性态（未识别到文字）非成功，不显示
            FontIcon_Complete.Visibility = _noCopyStatus
                ? Visibility.Collapsed
                : Visibility.Visible;
            if (_captureImageCount > 1)
            {
                // 复制态也要显示任务进度（n/total），否则多任务时浮窗看不出又进了一个任务
                TextBlock_Repeat.Visibility = Visibility.Visible;
                TextBlock_Repeat.Text = $"{_finishedImageCount}/{_captureImageCount}";
            }
            else
            {
                TextBlock_Repeat.Visibility = Visibility.Collapsed;
            }
            Button_OpenImage.Visibility = _canOpenClipboardImage
                ? Visibility.Visible
                : Visibility.Collapsed;
            StackPanel_CopyStatus.Visibility = _canOpenClipboardImage
                ? Visibility.Collapsed
                : Visibility.Visible;
            return;
        }
        StackPanel_CopyStatus.Visibility = Visibility.Collapsed;
        TextBlock_State.Text = complete
            ? Lang.ScreenCaptureInfoWindow_ScreenshotSaved
            : Lang.ScreenCaptureInfoWindow_ProcessingImage;
        ProgressRing_Process.Visibility = complete ? Visibility.Collapsed : Visibility.Visible;
        FontIcon_Complete.Visibility = complete ? Visibility.Visible : Visibility.Collapsed;
        if (_captureImageCount > 1)
        {
            TextBlock_Repeat.Visibility = Visibility.Visible;
            TextBlock_Repeat.Text = $"{_finishedImageCount}/{_captureImageCount}";
        }
        else
        {
            TextBlock_Repeat.Visibility = Visibility.Collapsed;
        }
        Button_OpenImage.Visibility =
            IsSuccess && _finishedImageCount > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// 剪裁并缩放至正方形大小
    /// </summary>
    /// <param name="hwnd"></param>
    /// <param name="bitmap"></param>
    /// <param name="maxCLL"></param>
    private void CropImage(CanvasBitmap bitmap, uint dpi, float maxCLL = -1)
    {
        float dpiScale = dpi / 96f;
        float targetSize = 72 * dpiScale;

        float cropSize = Math.Min(bitmap.SizeInPixels.Width, bitmap.SizeInPixels.Height);
        float cropX = (bitmap.SizeInPixels.Width - cropSize) / 2f;
        float cropY = (bitmap.SizeInPixels.Height - cropSize) / 2f;
        using CropEffect cropEffect = new()
        {
            Source = bitmap,
            SourceRectangle = new Rect(cropX, cropY, cropSize, cropSize),
        };

        float imageScale = targetSize / cropSize;
        using ScaleEffect scaleEffect = new()
        {
            Source = cropEffect,
            Scale = new Vector2(imageScale, imageScale),
            InterpolationMode = CanvasImageInterpolation.HighQualityCubic,
        };

        ICanvasImage output = scaleEffect;
        if (bitmap.Format is DirectXPixelFormat.R16G16B16A16Float)
        {
            float sdrWhite = AppConfig.SdrWhiteLevel;
            HdrToneMapEffect toneMapEffect = new()
            {
                Source = scaleEffect,
                InputMaxLuminance = maxCLL,
                OutputMaxLuminance = sdrWhite,
                DisplayMode = HdrToneMapEffectDisplayMode.Hdr,
            };
            WhiteLevelAdjustmentEffect whiteLevelEffect = new()
            {
                Source = toneMapEffect,
                InputWhiteLevel = 80,
                OutputWhiteLevel = sdrWhite,
            };
            GammaTransferEffect gammaEffect = new()
            {
                Source = whiteLevelEffect,
                RedExponent = 0.4545f,
                GreenExponent = 0.4545f,
                BlueExponent = 0.4545f,
            };
            output = gammaEffect;
        }

        CanvasDevice device = CanvasDevice.GetSharedDevice();
        if (
            _imageSource is null
            || _imageSource.Size.Width != targetSize
            || _imageSource.Device != device
        )
        {
            _imageSource = new CanvasImageSource(device, targetSize, targetSize, 96);
        }
        try
        {
            DrawThumbnail(output, cropX, cropY, imageScale);
        }
        catch (Exception ex) when (ex.HResult == E_SURFACE_CONTENTS_LOST)
        {
            _imageSource = new CanvasImageSource(device, targetSize, targetSize, 96);
            DrawThumbnail(output, cropX, cropY, imageScale);
        }
        ThumbnailImage.Source = _imageSource;
    }

    private void DrawThumbnail(ICanvasImage image, float cropX, float cropY, float imageScale)
    {
        using CanvasDrawingSession ds = _imageSource.CreateDrawingSession(Colors.Transparent);
        ds.DrawImage(image, -cropX * imageScale, -cropY * imageScale);
    }

    /// <summary>
    /// 显示错误信息
    /// </summary>
    /// <param name="hwnd"></param>
    /// <param name="ex"></param>
    public void CaptureError(nint hwnd, bool captureStarted, string? errorText = null)
    {
        _errorTextOverride = errorText;
        try
        {
            IsError = true;
            IsSuccess = false;
            _isCopy = false;
            if (captureStarted)
            {
                _finishedImageCount++;
            }
            _cancellationTokenSource?.Cancel();
            _cancellationTokenSource = new CancellationTokenSource();
            _openImageCancellationToken = _cancellationTokenSource.Token;
            TextBlock_ErrorText.Text = _errorTextOverride
                ?? Lang.ScreenCaptureInfoWindow_ScreenshotFailed;
            DisplayWindow(hwnd, false, _cancellationTokenSource.Token);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "CaptureError");
        }
    }

    private Visual _contentVisual;

    private async void DisplayWindow(
        nint hwnd,
        bool doNotClose = false,
        CancellationToken cancellationToken = default
    )
    {
        try
        {
            float dpiScale = User32.GetDpiForWindow(hwnd) / 96f;
            int width = (int)(WindowWidth * dpiScale);
            int height = (int)(WindowHeight * dpiScale);

            if (!User32.GetClientRect(hwnd, out var clientRect))
            {
                return;
            }
            int clientWidth = clientRect.right - clientRect.left;
            int clientHeight = clientRect.bottom - clientRect.top;
            POINT clientTopLeft = new POINT { x = 0, y = 0 };
            if (!User32.ClientToScreen(hwnd, ref clientTopLeft))
            {
                return;
            }

            int targetX = clientTopLeft.x + clientWidth - width;
            int targetY = clientTopLeft.y + (int)(clientHeight * 0.25) - height / 2;

            HMONITOR monitor = User32.MonitorFromWindow(
                hwnd,
                User32.MonitorFlags.MONITOR_DEFAULTTONEAREST
            );
            User32.MONITORINFOEX monitorInfo = new()
            {
                cbSize = (uint)Marshal.SizeOf<User32.MONITORINFOEX>(),
            };
            User32.GetMonitorInfo(monitor, ref monitorInfo);
            var err = Kernel32.GetLastError();
            var rcMonitor = monitorInfo.rcMonitor;

            bool exceedsClient =
                targetX < clientTopLeft.x
                || targetX + width > clientTopLeft.x + clientWidth
                || targetY < clientTopLeft.y
                || targetY + height > clientTopLeft.y + clientHeight;

            bool exceedsScreen =
                targetX < rcMonitor.left
                || targetX + width > rcMonitor.right
                || targetY < rcMonitor.top
                || targetY + height > rcMonitor.bottom;

            bool fallbackToScreen =
                exceedsClient || exceedsScreen || User32.GetForegroundWindow() != hwnd;

            if (fallbackToScreen)
            {
                targetX = rcMonitor.right - width;
                targetY = rcMonitor.top + (int)(rcMonitor.Height * 0.25) - height / 2;
            }

            ApplyStatusVisual();

            ShowWindow(new RectInt32(targetX, targetY, width, height));
            if (doNotClose)
            {
                return;
            }
            await Task.Delay(AppConfig.InfoWindowDuration, cancellationToken);
            if (!cancellationToken.IsCancellationRequested)
            {
                await HideWindowAsync(cancellationToken);
            }
        }
        catch (TaskCanceledException) { }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to display screenshot info window.");
        }
    }

    private async void DisplayWindow(
        bool doNotClose = false,
        CancellationToken cancellationToken = default
    )
    {
        try
        {
            // 光标所在屏只在会话首帧采样一次（CaptureStart 后的首次显示），之后进度/成功更新复用缓存——
            // 否则浮窗在显示期间跟着鼠标跨屏来回跳
            if (!_hasCursorMonitorRect)
            {
                User32.GetCursorPos(out var pt);
                HMONITOR monitor = User32.MonitorFromPoint(
                    pt,
                    User32.MonitorFlags.MONITOR_DEFAULTTONEAREST
                );
                User32.MONITORINFOEX monitorInfo = new()
                {
                    cbSize = (uint)Marshal.SizeOf<User32.MONITORINFOEX>(),
                };
                User32.GetMonitorInfo(monitor, ref monitorInfo);
                _cursorMonitorRect = monitorInfo.rcMonitor;
                _cursorMonitorDpi = GetDpiForMonitor(monitor.DangerousGetHandle());
                _hasCursorMonitorRect = true;
            }
            var rc = _cursorMonitorRect;
            float dpiScale = _cursorMonitorDpi / 96f;
            int width = (int)(WindowWidth * dpiScale);
            int height = (int)(WindowHeight * dpiScale);

            int targetX = rc.right - width;
            int targetY = rc.top + (int)(rc.Height * 0.25) - height / 2;

            ApplyStatusVisual();

            ShowWindow(new RectInt32(targetX, targetY, width, height));
            if (doNotClose)
            {
                return;
            }
            await Task.Delay(AppConfig.InfoWindowDuration, cancellationToken);
            if (!cancellationToken.IsCancellationRequested)
            {
                await HideWindowAsync(cancellationToken);
            }
        }
        catch (TaskCanceledException) { }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to display screenshot info window.");
        }
    }

    private void ShowWindow(RectInt32 rect)
    {
        // 仅屏蔽显示，保留截图完成计数和自动关闭流程。
        if (!AppConfig.ShowScreenshotInfoWindow)
            return;
        // 跨 DPI 屏移动会触发 WM_DPICHANGED，系统默认按 DPI 比例调整窗口 rect（位置偏）。
        // 连续 MoveAndResize 两次：第一次触发 DPI 更新（被系统调整），第二次时 DPI 已匹配该屏，落到精确位置。
        AppWindow.MoveAndResize(rect);
        AppWindow.MoveAndResize(rect);
        AppWindow.Show(false);
        StartShowAnimation();
    }

    private async Task HideWindowAsync(CancellationToken cancellationToken)
    {
        if (_finishedImageCount < _captureImageCount)
        {
            return;
        }
        StartHideAnimation();
        await Task.Delay(600, cancellationToken);
        AppWindow?.Hide();
        ResetCounters();
    }

    /// <summary>
    /// 设置页关闭总开关时立即隐藏。未完成的任务不清计数——其完成回调仍会走
    /// DisplayWindow → HideWindowAsync，由那条路径统一清理。
    /// </summary>
    public void HideFromSetting()
    {
        AppWindow.Hide();
        if (_finishedImageCount >= _captureImageCount)
        {
            ResetCounters();
        }
    }

    private void ResetCounters()
    {
        _logger.LogInformation(
            "InfoWindow counters reset (was total={Total}, finished={Finished})",
            _captureImageCount,
            _finishedImageCount
        );
        _captureImageCount = 0;
        _finishedImageCount = 0;
        _lastFile = null;
        TextBlock_Repeat.Text = "";
        TextBlock_Repeat.Visibility = Visibility.Collapsed;
    }

    private Vector3KeyFrameAnimation _showAnimation;

    private Vector3KeyFrameAnimation _hideAnimation;

    private long _lastShowAnimationTs;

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

    private void StartHideAnimation()
    {
        _contentVisual ??= ElementCompositionPreview.GetElementVisual(RootGrid);
        if (_hideAnimation is null)
        {
            _hideAnimation = _contentVisual.Compositor.CreateVector3KeyFrameAnimation();
            _hideAnimation.InsertKeyFrame(1.0f, new Vector3(0, 0, 0));
            _hideAnimation.Duration = TimeSpan.FromSeconds(0.6);
        }
        _contentVisual.StartAnimation(nameof(_contentVisual.Offset), _hideAnimation);
    }

    private async void Button_OpenImage_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_isCopy && _canOpenClipboardImage)
            {
                // 仅复制模式：打开剪贴板里的图片（与剪贴板页点击当前剪贴板卡同一条链）
                var streamRef = await ClipboardHelper.GetClipboardImageAsync();
                if (streamRef is null)
                {
                    return;
                }
                var item = ScreenshotItem.FromCurrentClipboard(streamRef);
                _ = new ImageViewWindow().ShowWindowAsync(AppWindow.Id, item, null);
                if (_finishedImageCount == _captureImageCount)
                {
                    await HideWindowAsync(_openImageCancellationToken);
                }
                return;
            }
            if (string.IsNullOrWhiteSpace(_lastFile))
            {
                return;
            }
            var file = await StorageFile.GetFileFromPathAsync(_lastFile);
            await Launcher.LaunchFileAsync(file);
            if (_finishedImageCount == _captureImageCount)
            {
                await HideWindowAsync(_openImageCancellationToken);
            }
        }
        catch { }
    }

    private async void Button_OpenLog_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var file = await StorageFile.GetFileFromPathAsync(AppConfig.LogFile);
            if (file is not null)
            {
                var options = new FolderLauncherOptions();
                options.ItemsToSelect.Add(file);
                await Launcher.LaunchFolderAsync(await file.GetParentAsync(), options);
                if (_finishedImageCount == _captureImageCount)
                {
                    await HideWindowAsync(_openImageCancellationToken);
                }
            }
        }
        catch { }
    }
}
