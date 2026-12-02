using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.Extensions.Logging;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Effects;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.Graphics.Display;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Starshot.Features.Codec;
using Starshot.Features.Setting;
using Starshot.Frameworks;
using Starshot.Helpers;
using Starshot.Language;
using Starward.Codec.ICC;
using Vanara.PInvoke;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.Graphics;
using Windows.Graphics.DirectX;
using Windows.Storage;
using Windows.Storage.Streams;
using Windows.System;
using Windows.UI;

namespace Starshot.Features.Screenshot;

[INotifyPropertyChanged]
public sealed partial class ImageViewWindow : Window
{
    public IntPtr WindowHandle { get; private init; }

    public double UIScale =>
        Content.XamlRoot?.RasterizationScale ?? User32.GetDpiForWindow(WindowHandle) / 96.0;

    private const float MAX_ZOOM_FACTOR = 5f;

    private readonly ILogger<ImageViewWindow> _logger = AppConfig.GetLogger<ImageViewWindow>();

    /// <summary>
    /// 最近一次正常态（非最大化/最小化/全屏）的位置大小，物理像素
    /// </summary>
    private RectInt32 _placement;

    /// <summary>
    /// 窗口几何是否已初始化：无记录时留到显示时按父窗口所在屏居中 1200×676
    /// </summary>
    private bool _hasPlacement;

    private bool _placementMaximized;

    /// <summary>
    /// 恢复几何期间为 true：WM_GETMINMAXINFO 不限制最小尺寸（见 WindowSubclassProc 内注释）
    /// </summary>
    private bool _restoringPlacement;

    /// <summary>
    /// 待首次激活后再摆一次的几何（跨缩放比显示器时修正尺寸），物理像素
    /// </summary>
    private RectInt32? _pendingPlacement;

    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _placementTimer;

    /// <summary>
    /// 已进入关闭流程：不再响应 Changed，避免窗口销毁期间重启定时器
    /// </summary>
    private bool _closing;

    /// <summary>
    /// 进入全屏前是否最大化：退出全屏会换成新 presenter，需按此恢复
    /// </summary>
    private bool _maximizedBeforeFullScreen;

    public ImageViewWindow()
    {
        InitializeComponent();
        SystemBackdrop = new MicaBackdrop();
        WindowHandle = (IntPtr)AppWindow.Id.Value;
        // 不继承 WindowEx：subclass 自行挂载，须在 RestorePlacement 之前
        // （ApplyPlacement 触发的 WM_GETMINMAXINFO 要走恢复期屏蔽，见 WindowSubclassProc）
        _windowSubclassProc = new(WindowSubclassProc);
        ComCtl32.SetWindowSubclass(WindowHandle, _windowSubclassProc, 1001, IntPtr.Zero);
        InitializeWindow();
        RestorePlacement();
        InitializeResource();
        Activated += ImageViewWindow_Activated;
        AppWindow.Changed += AppWindow_Changed;
        AppWindow.Closing += AppWindow_Closing;
        WeakReferenceMessenger.Default.Register<LanguageChangedMessage>(this, (_, _) =>
            this.Bindings.Update()
        );
    }

    private void InitializeWindow()
    {
        AppWindow.TitleBar.ExtendsContentIntoTitleBar = true;
        AppWindow.TitleBar.IconShowOptions = IconShowOptions.ShowIconAndSystemMenu;
        AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        AdaptTitleBarButtonColorToActuallTheme();
        SetIcon();
        ScrollViewer_Image.SetArePointerWheelEventsIgnored(true);
        ApplyMinimumSize(UIScale);
    }

    /// <summary>
    /// 最小尺寸，单位实际大小。经典 4K 显示器 1.5 倍缩放为 1000x600。
    /// </summary>
    private const int MinWidthLogical = 667;

    private const int MinHeightLogical = 400;

    private void ApplyMinimumSize(double scale)
    {
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.PreferredMinimumWidth = (int)(MinWidthLogical * scale);
            presenter.PreferredMinimumHeight = (int)(MinHeightLogical * scale);
        }
    }

    /// <summary>
    /// 恢复期间不限制最小尺寸：窗口在创建时可能还挂在另一块缩放不同的屏上，
    /// 此时 presenter 最小尺寸按那块屏算，会把跨屏恢复的小尺寸窗口强行撑大
    /// （与 MainWindow 的 WM_GETMINMAXINFO 处理同构）。
    /// 本窗口不继承 WindowEx，subclass 由构造函数自行挂载。
    /// </summary>
    private readonly ComCtl32.SUBCLASSPROC _windowSubclassProc;

    private IntPtr WindowSubclassProc(
        HWND hWnd,
        uint uMsg,
        IntPtr wParam,
        IntPtr lParam,
        nuint uIdSubclass,
        IntPtr dwRefData
    )
    {
        if (uMsg == (uint)User32.WindowMessage.WM_GETMINMAXINFO && _restoringPlacement)
        {
            return IntPtr.Zero;
        }
        return ComCtl32.DefSubclassProc(hWnd, uMsg, wParam, lParam);
    }

    private void RootGrid_Loaded(object sender, RoutedEventArgs e)
    {
        _lastUIScale = Content.XamlRoot.RasterizationScale;
        Content.XamlRoot.Changed += XamlRoot_Changed;
    }

    private void Grid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        try
        {
            double x = StackPanel_LeftTopCommands.ActualWidth * UIScale;
            double width =
                (
                    e.NewSize.Width
                    - 144
                    - StackPanel_LeftTopCommands.ActualWidth
                    - StackPanel_RightTopCommands.ActualWidth
                ) * UIScale;
            AppWindow.TitleBar.SetDragRectangles([
                new RectInt32((int)x, 0, (int)width, (int)(48 * UIScale)),
            ]);
        }
        catch { }
    }

    private void RootGrid_Unloaded(object sender, RoutedEventArgs e)
    {
        try
        {
            WeakReferenceMessenger.Default.UnregisterAll(this);
            _loadImageCts?.Cancel();
            _loadImageCts?.Dispose();
            CanvasSwapChainPanel_Image.SwapChain = null;
            CanvasSwapChainPanel_Image.RemoveFromVisualTree();
            CanvasSwapChainPanel_Image = null;
            _canvasSwapChain?.Dispose();
            _canvasSwapChain = null!;
            _sourceBitmap?.Dispose();
            _sourceBitmap = null!;
            _displayInformation?.AdvancedColorInfoChanged -=
                DisplayInformation_AdvancedColorInfoChanged;
            _displayInformation?.Dispose();
            _displayInformation = null!;
            ScreenshotCollection = null;
            CurrentScreenshot = null;

            RootGrid.Loaded -= RootGrid_Loaded;
            RootGrid.KeyDown -= RootGrid_KeyDown;
            RootGrid.Unloaded -= RootGrid_Unloaded;
            RootGrid.SizeChanged -= Grid_SizeChanged;
            ScrollViewer_Image.DoubleTapped -= ScrollViewer_Image_DoubleTapped;
            ScrollViewer_Image.PointerPressed -= ScrollViewer_Image_PointerPressed;
            ScrollViewer_Image.PointerMoved -= ScrollViewer_Image_PointerMoved;
            ScrollViewer_Image.PointerReleased -= ScrollViewer_Image_PointerReleased;
            ScrollViewer_Image.PointerWheelChanged -= ScrollViewer_Image_PointerWheelChanged;
            CompositionTarget.Rendering -= OnZoomTick;
            ScrollViewer_Image.DragOver -= ScrollViewer_Image_DragOver;
            ScrollViewer_Image.Drop -= ScrollViewer_Image_Drop;
            Slider_ZoomFactor.ManipulationDelta -= Slider_ZoomFactor_ManipulationDelta;
            GridView_ImageCollection.SelectionChanged -= GridView_ImageCollection_SelectionChanged;

            Button_EditImage.Click -= Button_EditImage_Click;
            MenuFlyoutItem_OpenNewFile.Click -= MenuFlyoutItem_OpenNewFile_Click;
            MenuFlyoutItem_OpenInExplorer.Click -= MenuFlyoutItem_OpenInExplorer_Click;
            MenuFlyoutItem_OpenWith.Click -= MenuFlyoutItem_OpenWith_Click;
            MenuFlyoutItem_OpenWithDefault.Click -= MenuFlyoutItem_OpenWithDefault_Click;
            MenuFlyoutItem_CopyFile.Click -= MenuFlyoutItem_CopyFile_Click;
            MenuFlyoutItem_CopyPath.Click -= MenuFlyoutItem_CopyPath_Click;
            MenuFlyoutItem_CopyImage.Click -= MenuFlyoutItem_CopyImage_Click;
            Button_DeleteImage.Click -= Button_DeleteImage_Click;
            Button_OpenFullScreen.Click -= Button_OpenFullScreen_Click;
            ToggleButton_AlwaysOnTop.Checked -= ToggleButton_AlwaysOnTop_Checked;
            ToggleButton_AlwaysOnTop.Unchecked -= ToggleButton_AlwaysOnTop_Unchecked;
            Button_PreviousImage.Click -= Button_PreviousImage_Click;
            Button_NextImage.Click -= Button_NextImage_Click;
            Button_Minimize.Click -= Button_Minimize_Click;
            Button_CloseFullScreen.Click -= Button_CloseFullScreen_Click;
            Button_CloseWindow.Click -= Button_CloseWindow_Click;
            Button_ZoomToFitFactor.Click -= Button_ZoomToFitFactor_Click;
            Button_ZoomOut.Click -= Button_ZoomOut_Click;
            Button_ZoomIn.Click -= Button_ZoomIn_Click;
            Button_CloseEditGrid.Click -= Button_CloseEditGrid_Click;
            Button_ExportImage.Click -= Button_ExportImage_Click;
            Button_OpenFiles.Click -= MenuFlyoutItem_OpenNewFile_Click;
        }
        catch { }
    }

    private void ResetState()
    {
        try
        {
            CurrentFilePath = "";
            CurrentFileName = "";
            CurrentPixelSizeText = "-";
            CurrentFileSizeText = "-";
            CurrentScreenshot = null;
            ScreenshotCollection = null;
            IsHDRImage = false;
            MaxCLL = 0;
            ImageInformationText = "-";
            CanvasSwapChainPanel_Image.Width = 1;
            CanvasSwapChainPanel_Image.Height = 1;
            ScrollViewer_Image.ZoomToFactor(1);
            _sourceBitmap?.Dispose();
            _sourceBitmap = null!;
            _canvasSwapChain.ResizeBuffers(1, 1);
            using var ds = _canvasSwapChain.CreateDrawingSession(Colors.Transparent);
            InfoBar_Tips.IsOpen = false;
            StackPanel_NoImage.Visibility = Visibility.Visible;
            StackPanel_DisplayImageError.Visibility = Visibility.Collapsed;
            ToggleButton_ShowGallery.IsChecked = false;
            ToggleButton_ShowGallery.IsEnabled = false;
            TextBlock_ImageIndex.Visibility = Visibility.Collapsed;
        }
        catch { }
    }

    #region Info


    public string CurrentFilePath { get; set; }

    public string CurrentFileName
    {
        get;
        set => SetProperty(ref field, value);
    }

    public string CurrentPixelSizeText
    {
        get;
        set => SetProperty(ref field, value);
    }

    public string CurrentFileSizeText
    {
        get;
        set => SetProperty(ref field, value);
    }

    public ScreenshotItem? CurrentScreenshot
    {
        get;
        set => SetProperty(ref field, value);
    }

    public ObservableCollection<ScreenshotItem>? ScreenshotCollection
    {
        get;
        set => SetProperty(ref field, value);
    }

    public bool IsHDRImage
    {
        get;
        set => SetProperty(ref field, value);
    }

    public float MaxCLL
    {
        get;
        set => SetProperty(ref field, value);
    }

    public float MaxFALL
    {
        get;
        set => SetProperty(ref field, value);
    }

    public string ImageInformationText
    {
        get;
        set => SetProperty(ref field, value);
    }

    public string MonitorInformationText
    {
        get;
        set => SetProperty(ref field, value);
    }

    private ColorPrimaries MonitorColorPrimaries
    {
        get => field ?? ColorPrimaries.BT709;
        set;
    }

    private void UpdateImageInformation(CanvasBitmap bitmap)
    {
        try
        {
            if (
                bitmap.Format
                is not DirectXPixelFormat.B8G8R8A8UIntNormalized
                    and not DirectXPixelFormat.R8G8B8A8UIntNormalized
            )
            {
                IsHDRImage = true;
                (MaxCLL, MaxFALL) = ScreenCaptureService.GetContentLightLevels(bitmap);
            }
            else
            {
                IsHDRImage = false;
                MaxCLL = 0;
            }
            ImageInformationText = $"""
                {Lang.GenshinHDRLuminanceSettingDialog_ColorSpace}: {(IsHDRImage ? "HDR" : "SDR")}
                {Lang.GenshinHDRLuminanceSettingDialog_MaxLuminance}: {(
                    IsHDRImage ? ($"{MaxCLL:F0} nits") : "-"
                )}
                """;
        }
        catch { }
    }

    private void UpdateMonitorInformation(DisplayInformation displayInformation)
    {
        try
        {
            var info = displayInformation.GetAdvancedColorInfo();
            string kind = info.CurrentAdvancedColorKind switch
            {
                DisplayAdvancedColorKind.StandardDynamicRange => $"SDR",
                DisplayAdvancedColorKind.WideColorGamut => $"WCG",
                DisplayAdvancedColorKind.HighDynamicRange => $"HDR",
                _ => "",
            };
            MonitorInformationText = $"""
                {Lang.GenshinHDRLuminanceSettingDialog_ColorSpace}: {kind}
                {Lang.GenshinHDRLuminanceSettingDialog_PeakLuminance}: {info.MaxLuminanceInNits} nits
                {Lang.GenshinHDRLuminanceSettingDialog_MaxFullScreenLuminance}: {info.MaxAverageFullFrameLuminanceInNits} nits
                {Lang.GenshinHDRLuminanceSettingDialog_SDRWhiteLuminance}: {info.SdrWhiteLevelInNits} nits
                """;
        }
        catch { }
    }

    private void UpdateMonitorColorPrimaries(DisplayInformation displayInformation)
    {
        try
        {
            var stream = displayInformation.GetColorProfile();
            if (stream is not null)
            {
                byte[] bytes = new byte[stream.Size];
                stream.AsStream().ReadExactly(bytes);
                MonitorColorPrimaries = ICCHelper.GetColorPrimariesFromIccData(bytes);
            }
            else
            {
                var info = displayInformation.GetAdvancedColorInfo();
                MonitorColorPrimaries = info.CurrentAdvancedColorKind switch
                {
                    DisplayAdvancedColorKind.WideColorGamut => ColorPrimaries.BT709,
                    DisplayAdvancedColorKind.HighDynamicRange => ColorPrimaries.BT709,
                    DisplayAdvancedColorKind.StandardDynamicRange => new ColorPrimaries
                    {
                        Red = Unsafe.BitCast<Point, Vector2>(info.RedPrimary),
                        Green = Unsafe.BitCast<Point, Vector2>(info.GreenPrimary),
                        Blue = Unsafe.BitCast<Point, Vector2>(info.BluePrimary),
                        White = Unsafe.BitCast<Point, Vector2>(info.WhitePoint),
                    },
                    _ => null!,
                };
            }
        }
        catch
        {
            MonitorColorPrimaries = ColorPrimaries.BT709;
        }
    }

    #endregion


    #region Zoom


    private bool _canImageMoved;

    private Point _imageMoveOldPosition;

    // OCR 文本框式拖选：锚点词索引 + 活动端词索引（_ocrLines 展平后的线性索引，-1 = 无选区）。
    // 按下点命中哪个词即锚定，拖到哪个词活动端就跟到哪，两点之间连续词全选中（输入框选区语义）
    private int _ocrSelAnchor = -1;
    private int _ocrSelActive = -1;

    private void ScrollViewer_Image_PointerPressed(
        object sender,
        Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e
    )
    {
        // OCR 模式：文字区按下 = 锚定该词开始拖选；灰色区按下 = 平移画布（与非 OCR 模式同路径）
        if (_ocrActive)
        {
            ScrollViewer_Image.CapturePointer(e.Pointer);
            var p = e.GetCurrentPoint(CanvasSwapChainPanel_Image).Position;
            int wordIdx = OcrWordIndexAt(
                new Windows.Foundation.Point(p.X * UIScale, p.Y * UIScale)
            );
            if (wordIdx >= 0)
            {
                _ocrSelAnchor = wordIdx;
                _ocrSelActive = wordIdx;
                _canImageMoved = false;
                DrawImage();
                return;
            }
            _ocrSelAnchor = -1;
            _ocrSelActive = -1;
            _canImageMoved = true;
            _imageMoveOldPosition = e.GetCurrentPoint(ScrollViewer_Image).Position;
            return;
        }
        _canImageMoved = true;
        ScrollViewer_Image.CapturePointer(e.Pointer);
        _imageMoveOldPosition = e.GetCurrentPoint(ScrollViewer_Image).Position;
    }

    private void ScrollViewer_Image_PointerMoved(
        object sender,
        Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e
    )
    {
        // OCR 模式悬停光标：文字区 I-beam（拖选），灰色区小手（拖画布）
        if (_ocrActive)
        {
            var hover = e.GetCurrentPoint(CanvasSwapChainPanel_Image).Position;
            SetOcrCursor(
                OcrWordIndexAt(new Windows.Foundation.Point(hover.X * UIScale, hover.Y * UIScale))
                    >= 0
            );
            if (_ocrSelAnchor >= 0)
            {
                var point = e.GetCurrentPoint(CanvasSwapChainPanel_Image);
                if (point.Properties.IsLeftButtonPressed)
                {
                    var p = point.Position;
                    int idx = OcrWordIndexAt(
                        new Windows.Foundation.Point(p.X * UIScale, p.Y * UIScale)
                    );
                    if (idx >= 0 && idx != _ocrSelActive)
                    {
                        _ocrSelActive = idx;
                        DrawImage();
                    }
                }
                return;
            }
        }
        if (_canImageMoved)
        {
            var point = e.GetCurrentPoint(ScrollViewer_Image);
            if (point.Properties.IsLeftButtonPressed)
            {
                var deltaX = point.Position.X - _imageMoveOldPosition.X;
                var deltaY = point.Position.Y - _imageMoveOldPosition.Y;
                _imageMoveOldPosition = point.Position;
                ScrollViewer_Image.ChangeView(
                    ScrollViewer_Image.HorizontalOffset - deltaX,
                    ScrollViewer_Image.VerticalOffset - deltaY,
                    null,
                    true
                );
            }
        }
    }

    private void ScrollViewer_Image_PointerReleased(
        object sender,
        Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e
    )
    {
        ScrollViewer_Image.ReleasePointerCapture(e.Pointer);
        // OCR 拖选松开：选区保留（高亮不动），复制只走 Ctrl+C
        if (_ocrActive)
        {
            return;
        }
        _canImageMoved = false;
    }

    /// <summary>
    /// 词级命中：点落在哪个词的矩形内返回展平索引；命中行但落在词间隙时取该行内 x 最近 的词（输入框
    /// 按在字符间隙也算该字符的语义）；不在任何行内返回 -1。行判定外扩 15px 与遮罩轮廓一致。
    /// </summary>
    private int OcrWordIndexAt(Windows.Foundation.Point px)
    {
        const double pad = 15;
        int flat = 0;
        foreach (var line in _ocrLines)
        {
            int wordsInLine = line.Words.Count;
            if (
                px.X >= line.Rect.Left - pad
                && px.X <= line.Rect.Right + pad
                && px.Y >= line.Rect.Top - pad
                && px.Y <= line.Rect.Bottom + pad
            )
            {
                // 词内直接命中
                for (int i = 0; i < wordsInLine; i++)
                {
                    var r = line.Words[i].Rect;
                    if (px.X >= r.Left && px.X <= r.Right && px.Y >= r.Top && px.Y <= r.Bottom)
                    {
                        return flat + i;
                    }
                }
                // 词间隙：取 x 最近 的词
                int nearest = 0;
                double bestDist = double.MaxValue;
                for (int i = 0; i < wordsInLine; i++)
                {
                    var r = line.Words[i].Rect;
                    double cx = r.Left + r.Width / 2;
                    double dist = Math.Abs(cx - px.X);
                    if (dist < bestDist)
                    {
                        bestDist = dist;
                        nearest = i;
                    }
                }
                return flat + nearest;
            }
            flat += wordsInLine;
        }
        return -1;
    }

    /// <summary>
    /// 展平索引 → 选中文本：from/to 之间的连续词按行内 x 序、行间 y 序拼接，行间换行。
    /// </summary>
    /// <summary>
    /// 选区扁平索引区间 → 各行命中范围（拖选复制与高亮绘制的同一套投影，
    /// 改选区语义只动这里）。
    /// </summary>
    private IEnumerable<(OcrLine Line, List<OcrWord> Words, int Begin, int End)> EnumSelectedRanges(
        int lo,
        int hi
    )
    {
        int flat = 0;
        foreach (var line in _ocrLines)
        {
            var words = line.Words.OrderBy(w => w.Rect.Left).ToList();
            int n = words.Count;
            if (n > 0 && !(hi < flat || lo >= flat + n))
            {
                yield return (line, words, Math.Max(lo - flat, 0), Math.Min(hi - flat, n - 1));
            }
            flat += n;
        }
    }

    private string? GetSelectedText(int from, int to)
    {
        int lo = Math.Min(from, to);
        int hi = Math.Max(from, to);
        var picked = new List<string>();
        foreach (var (_, words, begin, end) in EnumSelectedRanges(lo, hi))
        {
            var part = words.Skip(begin).Take(end - begin + 1).Select(w => w.Text).ToList();
            if (part.Count > 0)
            {
                picked.Add(OcrHelper.JoinWords(part));
            }
        }
        return picked.Count > 0 ? string.Join(Environment.NewLine, picked) : null;
    }

    private InputCursor? _ocrCursorIbeam;
    private InputCursor? _ocrCursorHand;

    // UIElement.ProtectedCursor 在 WinAppSDK 1.8 投影里仍是 protected（CS0122 实锤），只能反射设置；
    // MethodInfo 静态缓存，PointerMoved 高频悬停不做重复元数据查找
    private static readonly System.Reflection.MethodInfo? _setProtectedCursor =
        typeof(UIElement).GetMethod(
            "set_ProtectedCursor",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance
        );

    private void SetOcrCursor(bool onText)
    {
        // 灰区四向箭头 = 平移画布（InputSystemCursorShape 没有五指 grab，Hand 是链接手不合适）
        var cursor = onText
            ? _ocrCursorIbeam ??= InputSystemCursor.Create(InputSystemCursorShape.IBeam)
            : _ocrCursorHand ??= InputSystemCursor.Create(InputSystemCursorShape.SizeAll);
        try
        {
            _setProtectedCursor?.Invoke(Content, new object[] { cursor });
        }
        catch { }
    }

    private void ResetOcrCursor()
    {
        try
        {
            _setProtectedCursor?.Invoke(Content, new object?[] { null });
        }
        catch { }
    }

    private void ScrollViewer_Image_DoubleTapped(
        object sender,
        Microsoft.UI.Xaml.Input.DoubleTappedRoutedEventArgs e
    )
    {
        try
        {
            float oldFactor = ScrollViewer_Image.ZoomFactor;
            float? fitFactor = GetFitZoomFactor();
            float? newFactor = null;
            if (fitFactor.HasValue && fitFactor < 1)
            {
                newFactor = oldFactor switch
                {
                    < 0.4f => oldFactor * 2,
                    < 0.9999f => 1,
                    _ => fitFactor,
                };
            }
            else if (fitFactor.HasValue && fitFactor >= 1)
            {
                newFactor = oldFactor switch
                {
                    > 0.9999f and < 1.0001f => fitFactor,
                    _ => 1,
                };
            }
            if (newFactor.HasValue)
            {
                Zoom(newFactor.Value, e.GetPosition(ScrollViewer_Image));
            }
        }
        catch { }
    }

    private void ScrollViewer_Image_PointerWheelChanged(
        object sender,
        Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e
    )
    {
        if (e.KeyModifiers.HasFlag(VirtualKeyModifiers.Control))
            return;
        try
        {
            var pointer = e.GetCurrentPoint(ScrollViewer_Image);
            int delta = pointer.Properties.MouseWheelDelta;
            Point cursorViewportPoint = pointer.Position;

            double currentFactor = ScrollViewer_Image.ZoomFactor;
            // 连续滚轮累积：新 target 乘前 target（不乘当前显示值），×1.1 步进不变
            double baseTarget = _isZoomAnimating ? _zoomTargetFactor : currentFactor;
            _zoomTargetFactor = Math.Clamp(
                baseTarget * (delta > 0 ? 1.1 : 1.0 / 1.1),
                ScrollViewer_Image.MinZoomFactor,
                MAX_ZOOM_FACTOR
            );
            _zoomStartFactor = currentFactor;
            _zoomContentPoint = new Point(
                (ScrollViewer_Image.HorizontalOffset + cursorViewportPoint.X) / currentFactor,
                (ScrollViewer_Image.VerticalOffset + cursorViewportPoint.Y) / currentFactor
            );
            _zoomCursorViewportPoint = cursorViewportPoint;
            _zoomAnimStart = DateTime.UtcNow;

            if (!_isZoomAnimating)
            {
                _isZoomAnimating = true;
                CompositionTarget.Rendering += OnZoomTick;
            }
            e.Handled = true;
        }
        catch { }
    }

    private void OnZoomTick(object? sender, object e)
    {
        double t =
            (DateTime.UtcNow - _zoomAnimStart).TotalMilliseconds
            / _zoomAnimDuration.TotalMilliseconds;
        bool done = t >= 1.0;
        double eased = 1 - Math.Pow(1 - Math.Clamp(t, 0, 1), 3); // ease-out cubic

        double factor = _zoomStartFactor + (_zoomTargetFactor - _zoomStartFactor) * eased;
        double h = _zoomContentPoint.X * factor - _zoomCursorViewportPoint.X;
        double v = _zoomContentPoint.Y * factor - _zoomCursorViewportPoint.Y;
        ScrollViewer_Image.ChangeView(h, v, (float)factor, disableAnimation: true);

        if (done)
        {
            _isZoomAnimating = false;
            CompositionTarget.Rendering -= OnZoomTick;
        }
    }

    private void Slider_ZoomFactor_ManipulationDelta(
        object sender,
        Microsoft.UI.Xaml.Input.ManipulationDeltaRoutedEventArgs e
    )
    {
        Zoom(Slider_ZoomFactor.Value, null);
    }

    private void Button_ZoomToFitFactor_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            float? fitFactor = GetFitZoomFactor();
            if (fitFactor.HasValue)
            {
                if (MathF.Abs(fitFactor.Value - ScrollViewer_Image.ZoomFactor) < 0.0001f)
                {
                    Zoom(1);
                }
                else
                {
                    Zoom(fitFactor.Value);
                }
            }
        }
        catch { }
    }

    private void Button_ZoomOut_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            float oldFactor = ScrollViewer_Image.ZoomFactor;
            float newFactor = oldFactor switch
            {
                > 2.0001f => oldFactor - 0.2501f,
                _ => oldFactor - 0.1001f,
            };
            newFactor = newFactor switch
            {
                > 2.0001f => MathF.Ceiling(newFactor * 4) / 4,
                _ => MathF.Ceiling(newFactor * 10) / 10,
            };
            Zoom(newFactor, null);
        }
        catch { }
    }

    private void Button_ZoomIn_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            float oldFactor = ScrollViewer_Image.ZoomFactor;
            float newFactor = oldFactor switch
            {
                < 1.9999f => oldFactor + 0.1001f,
                _ => oldFactor + 0.2501f,
            };
            newFactor = newFactor switch
            {
                < 2f => MathF.Floor(newFactor * 10) / 10,
                _ => MathF.Floor(newFactor * 4) / 4,
            };
            Zoom(newFactor, null);
        }
        catch { }
    }

    private float? GetFitZoomFactor()
    {
        double scrollWidth = ScrollViewer_Image.ActualWidth;
        double scrollHeight = ScrollViewer_Image.ActualHeight;
        double imageWidth = CanvasSwapChainPanel_Image.Width;
        double imageHeight = CanvasSwapChainPanel_Image.Height;
        if (scrollWidth == 0 || scrollHeight == 0 || imageWidth == 0 || imageHeight == 0)
        {
            return null;
        }
        return (float)Math.Min(scrollWidth / imageWidth, scrollHeight / imageHeight);
    }

    private void ResetZoomFactor()
    {
        try
        {
            ScrollViewer_Image.UpdateLayout();
            float? fitFactor = GetFitZoomFactor();
            if (fitFactor.HasValue)
            {
                ScrollViewer_Image.ZoomToFactor(MathF.Min(fitFactor.Value, 1));
            }
        }
        catch { }
    }

    private void Zoom(double factor, Point? centerPoint = null)
    {
        try
        {
            double new_factor = Math.Clamp(factor, 0.1, MAX_ZOOM_FACTOR);
            double old_factor = ScrollViewer_Image.ZoomFactor;
            if (new_factor == old_factor)
            {
                return;
            }
            double offset_x = ScrollViewer_Image.HorizontalOffset;
            double offset_y = ScrollViewer_Image.VerticalOffset;
            double viewport_width = ScrollViewer_Image.ViewportWidth;
            double viewport_height = ScrollViewer_Image.ViewportHeight;
            double extent_width = ScrollViewer_Image.ExtentWidth;
            double extent_height = ScrollViewer_Image.ExtentHeight;

            double fictor_scale = new_factor / old_factor;
            double fit_factor = GetFitZoomFactor() ?? 1;
            if (new_factor <= fit_factor)
            {
                ScrollViewer_Image.ChangeView(0, 0, (float)new_factor);
                return;
            }

            Rect image_rect = new Rect(
                extent_width < viewport_width ? ((viewport_width - extent_width) / 2) : -offset_x,
                extent_height < viewport_height
                    ? ((viewport_height - extent_height) / 2)
                    : -offset_y,
                extent_width,
                extent_height
            );

            if (!centerPoint.HasValue || !image_rect.Contains(centerPoint.Value))
            {
                centerPoint = new Point(viewport_width / 2, viewport_height / 2);
            }

            Rect image_rect_new = new Rect();
            image_rect_new.X =
                (image_rect.X - centerPoint.Value.X) * fictor_scale + centerPoint.Value.X;
            image_rect_new.Y =
                (image_rect.Y - centerPoint.Value.Y) * fictor_scale + centerPoint.Value.Y;
            image_rect_new.Width = image_rect.Width * fictor_scale;
            image_rect_new.Height = image_rect.Height * fictor_scale;

            double offset_x_new = -image_rect_new.X;
            double offset_y_new = -image_rect_new.Y;
            ScrollViewer_Image.ChangeView(offset_x_new, offset_y_new, (float)new_factor);
        }
        catch { }
    }

    #endregion


    #region Image


    private DisplayInformation _displayInformation;

    private CanvasSwapChain _canvasSwapChain;

    private CanvasBitmap _sourceBitmap;

    private CancellationTokenSource _loadImageCts;

    private double _lastUIScale;

    // 滚轮缩放自定义动画：ChangeView 动画时长系统固定无法延长，
    // 自己每帧 lerp（CompositionTarget.Rendering）+ ChangeView(disableAnimation:true)
    private bool _isZoomAnimating;
    private double _zoomStartFactor,
        _zoomTargetFactor;
    private Point _zoomContentPoint;
    private Point _zoomCursorViewportPoint;
    private DateTime _zoomAnimStart;
    private readonly TimeSpan _zoomAnimDuration = TimeSpan.FromMilliseconds(300);

    private ColorPrimaries ImageColorPrimaries
    {
        get => field ?? ColorPrimaries.BT709;
        set;
    }

    private void InitializeResource()
    {
        _displayInformation = DisplayInformation.CreateForWindowId(AppWindow.Id);
        _displayInformation.AdvancedColorInfoChanged += DisplayInformation_AdvancedColorInfoChanged;
        UpdateMonitorInformation(_displayInformation);
        UpdateMonitorColorPrimaries(_displayInformation);
        _canvasSwapChain = new CanvasSwapChain(
            CanvasDevice.GetSharedDevice(),
            1,
            1,
            96,
            DirectXPixelFormat.R16G16B16A16Float,
            6,
            CanvasAlphaMode.Premultiplied
        );
        CanvasSwapChainPanel_Image.SwapChain = _canvasSwapChain;
    }

    private void XamlRoot_Changed(XamlRoot sender, XamlRootChangedEventArgs args)
    {
        if (_lastUIScale != sender.RasterizationScale)
        {
            // 换到不同 DPI 的屏幕时要按新缩放重新应用最小尺寸（presenter 不会自动换算）
            ApplyMinimumSize(sender.RasterizationScale);
            DrawImage();
            _lastUIScale = sender.RasterizationScale;
        }
    }

    private void DisplayInformation_AdvancedColorInfoChanged(DisplayInformation sender, object args)
    {
        UpdateMonitorInformation(sender);
        UpdateMonitorColorPrimaries(sender);
        DrawImage();
    }

    private void GridView_ImageCollection_SelectionChanged(
        object sender,
        SelectionChangedEventArgs e
    )
    {
        if (e.AddedItems.FirstOrDefault() is ScreenshotItem item && item != CurrentScreenshot)
        {
            CurrentScreenshot = item;
            _ = LoadImageAsync(item.FilePath);
        }
    }

    private void Button_PreviousImage_Click(object sender, RoutedEventArgs e)
    {
        LoadPreviewImage();
    }

    private void Button_NextImage_Click(object sender, RoutedEventArgs e)
    {
        LoadNextImage();
    }

    private async Task LoadImageAsync(string filePath)
    {
        try
        {
            if (File.Exists(filePath))
            {
                ProgressBar_ImageLoading.Visibility = Visibility.Visible;
                _loadImageCts?.Cancel();
                _loadImageCts = new();
                CancellationToken token = _loadImageCts.Token;
                CanvasBitmap? bitmap = null;
                CurrentFilePath = filePath;
                CurrentFileName = Path.GetFileName(filePath);
                var imageInfo = await ImageLoader.LoadImageAsync(filePath, token);
                ImageColorPrimaries = imageInfo.ColorPrimaries ?? ColorPrimaries.BT709;
                bitmap = imageInfo.CanvasBitmap;
                if (token.IsCancellationRequested)
                {
                    bitmap.Dispose();
                    return;
                }
                _sourceBitmap?.Dispose();
                _sourceBitmap = bitmap;
                ExitOcrMode();
                CurrentFileSizeText = GetSizeText(new FileInfo(filePath).Length);
                CurrentPixelSizeText =
                    $"{_sourceBitmap.SizeInPixels.Width} x {_sourceBitmap.SizeInPixels.Height}";
                UpdateImageInformation(_sourceBitmap);
                DrawImage(true);
                ResetZoomFactor();
                CanvasSwapChainPanel_Image.Visibility = Visibility.Visible;
                StackPanel_NoImage.Visibility = Visibility.Collapsed;
                StackPanel_DisplayImageError.Visibility = Visibility.Collapsed;
                ProgressBar_ImageLoading.Visibility = Visibility.Collapsed;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            CurrentFileSizeText = "-";
            CurrentPixelSizeText = "-";
            CanvasSwapChainPanel_Image.Visibility = Visibility.Collapsed;
            StackPanel_NoImage.Visibility = Visibility.Collapsed;
            StackPanel_DisplayImageError.Visibility = Visibility.Visible;
            ProgressBar_ImageLoading.Visibility = Visibility.Collapsed;
            TextBlock_DisplayImageError.Text = ex.Message;
            _logger.LogError(ex, "Failed to load image: {FilePath}", filePath);
        }
    }

    private async Task LoadImageAsync(IStorageFile file)
    {
        try
        {
            ProgressBar_ImageLoading.Visibility = Visibility.Visible;
            _loadImageCts?.Cancel();
            _loadImageCts = new();
            CancellationToken token = _loadImageCts.Token;
            CanvasBitmap? bitmap = null;
            CurrentFilePath = file.Path;
            CurrentFileName = file.Name;
            var imageInfo = await ImageLoader.LoadImageAsync(file.Path, token);
            ImageColorPrimaries = imageInfo.ColorPrimaries ?? ColorPrimaries.BT709;
            bitmap = imageInfo.CanvasBitmap;
            if (token.IsCancellationRequested)
            {
                bitmap.Dispose();
                return;
            }
            _sourceBitmap?.Dispose();
            _sourceBitmap = bitmap;
            CurrentFileSizeText = GetSizeText((long)(await file.GetBasicPropertiesAsync()).Size);
            CurrentPixelSizeText =
                $"{_sourceBitmap.SizeInPixels.Width} x {_sourceBitmap.SizeInPixels.Height}";
            UpdateImageInformation(_sourceBitmap);
            DrawImage(true);
            ResetZoomFactor();
            CanvasSwapChainPanel_Image.Visibility = Visibility.Visible;
            StackPanel_NoImage.Visibility = Visibility.Collapsed;
            StackPanel_DisplayImageError.Visibility = Visibility.Collapsed;
            ProgressBar_ImageLoading.Visibility = Visibility.Collapsed;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            CurrentFileSizeText = "-";
            CurrentPixelSizeText = "-";
            CanvasSwapChainPanel_Image.Visibility = Visibility.Collapsed;
            StackPanel_NoImage.Visibility = Visibility.Collapsed;
            StackPanel_DisplayImageError.Visibility = Visibility.Visible;
            ProgressBar_ImageLoading.Visibility = Visibility.Collapsed;
            TextBlock_DisplayImageError.Text = ex.Message;
            _logger.LogError(ex, "Failed to load image");
        }
    }

    /// <summary>
    /// 加载内存中的 CanvasBitmap（无文件路径，如剪贴板图片）。文件相关操作
    /// （打开/删除/在资源管理器打开/复制文件/复制路径）不可用——CurrentFilePath 为空，
    /// 操作 handler 的 File.Exists 检查会提示"文件不存在"。复制图像走 SetBitmapDib（内存，仅 BGRA）。
    /// </summary>
    public void LoadBitmap(CanvasBitmap bitmap, string? displayName = null)
    {
        _loadImageCts?.Cancel();
        _loadImageCts = new();
        CurrentFilePath = "";
        CurrentFileName = displayName ?? "";
        ImageColorPrimaries = ColorPrimaries.BT709;
        _sourceBitmap?.Dispose();
        _sourceBitmap = bitmap;
        CurrentFileSizeText = "-";
        CurrentPixelSizeText =
            $"{_sourceBitmap.SizeInPixels.Width} x {_sourceBitmap.SizeInPixels.Height}";
        UpdateImageInformation(_sourceBitmap);
        DrawImage(true);
        ResetZoomFactor();
        CanvasSwapChainPanel_Image.Visibility = Visibility.Visible;
        StackPanel_NoImage.Visibility = Visibility.Collapsed;
        StackPanel_DisplayImageError.Visibility = Visibility.Collapsed;
    }

    /// <summary>
    /// 按 item 加载：文件走 FilePath（LoadImageAsync），剪贴板历史项走 ClipboardStream（解码→LoadBitmap）。
    /// 让上一张/下一张导航对剪贴板项也生效。
    /// </summary>
    private async Task LoadItemAsync(ScreenshotItem item)
    {
        if (item.ClipboardStream is { } streamRef)
        {
            try
            {
                using var stream = await streamRef.OpenReadAsync();
                var bitmap = await CanvasBitmap.LoadAsync(CanvasDevice.GetSharedDevice(), stream);
                LoadBitmap(bitmap, Lang.Common_Clipboard);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "LoadItemAsync (clipboard)");
            }
        }
        else
        {
            await LoadImageAsync(item.FilePath);
        }
    }

    private static string GetSizeText(long size)
    {
        const double MB = 1 << 20;
        if (size < (1 << 20))
        {
            return $"{size / 1024.0:F2} KB";
        }
        else
        {
            return $"{size / MB:F2} MB";
        }
    }

    private void DrawImage(bool throwError = false)
    {
        try
        {
            if (_sourceBitmap is null || _canvasSwapChain is null)
            {
                return;
            }
            double uiScale = UIScale;
            double width = _sourceBitmap.SizeInPixels.Width / uiScale;
            double height = _sourceBitmap.SizeInPixels.Height / uiScale;
            uint dpi = User32.GetDpiForWindow(WindowHandle);
            if (
                width != _canvasSwapChain.Size.Width
                || height != _canvasSwapChain.Size.Height
                || dpi != _canvasSwapChain.Dpi
            )
            {
                _canvasSwapChain.ResizeBuffers(
                    (float)width,
                    (float)height,
                    User32.GetDpiForWindow(WindowHandle)
                );
                CanvasSwapChainPanel_Image.Width = width;
                CanvasSwapChainPanel_Image.Height = height;
            }
            using (var ds = _canvasSwapChain.CreateDrawingSession(Colors.Transparent))
            {
                ds.Units = CanvasUnits.Pixels;
                ICanvasImage output = GetDrawOutput(out _);
                ds.DrawImage(output);
                // OCR 聚光灯（对齐 Windows 照片应用）：非文字区 = 整图几何逐行 Exclude 圆角文字矩形
                // （外扩 15px、圆角 10px），layer 限制遮罩只画在非文字区——文字透出、轮廓即圆角边界，
                // 不碰 swapchain 的 alpha（直接 DestinationOut 会削 alpha 透出黑底）。
                // 遮罩色 rgb(79,79,79) @ alpha 0xA0：实测照片应用两个采样点同时拟合（白 255→145，深 17→56）
                if (_ocrActive && _ocrLines.Count > 0)
                {
                    double w = _sourceBitmap.SizeInPixels.Width;
                    double h = _sourceBitmap.SizeInPixels.Height;
                    var maskColor = Windows.UI.Color.FromArgb(0xA0, 0x4F, 0x4F, 0x4F);
                    using var area = CanvasGeometry.CreateRectangle(
                        _canvasSwapChain.Device,
                        0,
                        0,
                        (float)w,
                        (float)h
                    );
                    var areaRef = area;
                    foreach (var line in _ocrLines)
                    {
                        using var hole = CanvasGeometry.CreateRoundedRectangle(
                            _canvasSwapChain.Device,
                            (float)(line.Rect.Left - 15),
                            (float)(line.Rect.Top - 15),
                            (float)(line.Rect.Width + 30),
                            (float)(line.Rect.Height + 30),
                            10,
                            10
                        );
                        var next = areaRef.CombineWith(
                            hole,
                            System.Numerics.Matrix3x2.Identity,
                            CanvasGeometryCombine.Exclude
                        );
                        if (!ReferenceEquals(areaRef, area))
                            areaRef.Dispose();
                        areaRef = next;
                    }
                    using (ds.CreateLayer(1f, areaRef))
                    {
                        ds.FillRectangle(new Windows.Foundation.Rect(0, 0, w, h), maskColor);
                    }
                    if (!ReferenceEquals(areaRef, area))
                        areaRef.Dispose();
                    // 拖选高亮（输入框选区语义）：锚点→活动端之间连续词加高亮底
                    if (_ocrSelAnchor >= 0 && _ocrSelActive >= 0)
                    {
                        int lo = Math.Min(_ocrSelAnchor, _ocrSelActive);
                        int hi = Math.Max(_ocrSelAnchor, _ocrSelActive);
                        var hlColor = Windows.UI.Color.FromArgb(0x66, 0x58, 0xB4, 0xF0);
                        foreach (var (line, words, begin, end) in EnumSelectedRanges(lo, hi))
                        {
                            for (int i = begin; i <= end; i++)
                            {
                                // 词间空隙也铺上高亮（文本框选区是连续的，不留缝）；
                                // 高亮本身是方的（文字是方的，圆角只用于遮罩透出的区域界定）
                                double left =
                                    i == begin
                                        ? words[i].Rect.Left
                                        : (words[i - 1].Rect.Right + words[i].Rect.Left) / 2;
                                double right =
                                    i == end
                                        ? words[i].Rect.Right
                                        : (words[i].Rect.Right + words[i + 1].Rect.Left) / 2;
                                ds.FillRectangle(
                                    new Windows.Foundation.Rect(
                                        left,
                                        line.Rect.Top,
                                        right - left,
                                        line.Rect.Height
                                    ),
                                    hlColor
                                );
                            }
                        }
                    }
                }
            }
            _canvasSwapChain.Present();
        }
        catch
        {
            if (throwError)
            {
                throw;
            }
        }
    }

    private void LoadPreviewImage()
    {
        try
        {
            if (
                CurrentScreenshot is null
                || ScreenshotCollection is null
                || ScreenshotCollection.Count < 2
            )
            {
                return;
            }
            int index = ScreenshotCollection.IndexOf(CurrentScreenshot);
            if (index > 0)
            {
                CurrentScreenshot = ScreenshotCollection[index - 1];
                _ = LoadItemAsync(CurrentScreenshot);
            }
        }
        catch { }
    }

    private void LoadNextImage()
    {
        try
        {
            if (
                CurrentScreenshot is null
                || ScreenshotCollection is null
                || ScreenshotCollection.Count < 2
            )
            {
                return;
            }
            int index = ScreenshotCollection.IndexOf(CurrentScreenshot);
            if (index < ScreenshotCollection.Count - 1)
            {
                CurrentScreenshot = ScreenshotCollection[index + 1];
                _ = LoadItemAsync(CurrentScreenshot);
            }
        }
        catch { }
    }

    #endregion


    #region Effect


    /// <summary>
    /// Auto, SDR, HDR
    /// </summary>
    public int DisplayMode
    {
        get;
        set
        {
            if (SetProperty(ref field, value))
            {
                DrawImage();
            }
        }
    }

    public float SDRLuminance
    {
        get;
        set
        {
            if (SetProperty(ref field, value))
            {
                DrawImage();
            }
        }
    } = AppConfig.SdrWhiteLevel;

    public ICanvasImage GetDrawOutput(out int displayMode)
    {
        displayMode = 0;
        ICanvasImage output = _sourceBitmap;
        var colorInfo = _displayInformation.GetAdvancedColorInfo();
        bool monitorIsHDR =
            colorInfo.CurrentAdvancedColorKind is DisplayAdvancedColorKind.HighDynamicRange;
        float sdrWhiteLevel = (float)colorInfo.SdrWhiteLevelInNits;
        if (
            _sourceBitmap.Format
            is DirectXPixelFormat.B8G8R8A8UIntNormalized
                or DirectXPixelFormat.R8G8B8A8UIntNormalized
        )
        {
            // SDR 图像
            displayMode = 1;
            var gammaEffect = new SrgbGammaEffect
            {
                Source = _sourceBitmap,
                GammaMode = SrgbGammaMode.EOTF,
                BufferPrecision = CanvasBufferPrecision.Precision16Float,
            };
            output = new WhiteLevelAdjustmentEffect
            {
                Source = gammaEffect,
                InputWhiteLevel = sdrWhiteLevel,
                OutputWhiteLevel = 80,
                BufferPrecision = CanvasBufferPrecision.Precision16Float,
            };
        }
        else if (DisplayMode is 1 || (DisplayMode is 0 && !monitorIsHDR))
        {
            // SDR 显示模式
            displayMode = 1;
            var toneMapEffect = new HdrToneMapEffect
            {
                Source = _sourceBitmap,
                DisplayMode = HdrToneMapEffectDisplayMode.Hdr,
                InputMaxLuminance = MaxCLL,
                OutputMaxLuminance = SDRLuminance,
                BufferPrecision = CanvasBufferPrecision.Precision16Float,
            };
            output = new WhiteLevelAdjustmentEffect
            {
                Source = toneMapEffect,
                InputWhiteLevel = sdrWhiteLevel,
                OutputWhiteLevel = SDRLuminance,
                BufferPrecision = CanvasBufferPrecision.Precision16Float,
            };
        }
        else
        {
            displayMode = 2;
        }
        if (AppConfig.EnableScreenshotColorManagement)
        {
            output = new ColorMatrixEffect
            {
                Source = output,
                ColorMatrix = ToMatrix5x4(
                    ColorPrimaries.GetColorTransferMatrix(
                        ImageColorPrimaries,
                        MonitorColorPrimaries
                    )
                ),
                ClampOutput = false,
                BufferPrecision = CanvasBufferPrecision.Precision16Float,
            };
        }
        return output;
    }

    #endregion


    #region Window Placement

    // 与 MainWindow.xaml.cs(195-305) 同一套机制：物理像素记录 + 500ms 防抖 + 关闭时落盘。
    // 几何序列化/校正已抽到 WindowPlacement；改防抖策略或保存时机时两处需同步调整。

    /// <summary>
    /// 恢复上次关窗时的位置/大小/最大化状态。没有记录（首次打开）或记录损坏时留到
    /// <see cref="ShowWindowWithPlacement"/> 里按父窗口所在屏居中 1200×676，不再默认最大化。
    /// 记录是物理像素，不做 DIP 换算；跨不同缩放比的显示器时首次激活再摆一次。
    /// </summary>
    private void RestorePlacement()
    {
        if (
            !WindowPlacement.TryParse(
                AppConfig.ImageViewWindowPlacement,
                out RectInt32 rect,
                out bool maximized
            )
        )
        {
            // 无记录：几何留到 ShowWindowWithPlacement 按父窗口所在屏居中 1200×676 时初始化
            return;
        }
        _placement = WindowPlacement.EnsureVisible(rect);
        _placementMaximized = maximized;
        _hasPlacement = true;
        // 保持到首次激活：窗口先建在默认屏上，最小尺寸按那块屏算，会顶大跨屏恢复的小窗口
        _restoringPlacement = true;
        _pendingPlacement = _placement;
        ApplyPlacement(_placement);
    }

    /// <summary>摆到目标几何：先按当前 DPI 补足最小尺寸（避免 SetWindowPos 被 WM_GETMINMAXINFO 顶大后溢出屏幕），
    /// 再夹到最近显示器的工作区内。</summary>
    private void ApplyPlacement(RectInt32 rect)
    {
        if (rect.Width <= 0 || rect.Height <= 0)
        {
            return;
        }
        int minWidth = (int)(MinWidthLogical * UIScale);
        int minHeight = (int)(MinHeightLogical * UIScale);
        RectInt32 target = new(
            rect.X,
            rect.Y,
            Math.Max(rect.Width, minWidth),
            Math.Max(rect.Height, minHeight)
        );
        AppWindow.MoveAndResize(WindowPlacement.EnsureVisible(target));
    }

    /// <summary>
    /// 按记住的状态显示：上次是最大化则最大化打开，否则按记住的正常态矩形显示。
    /// </summary>
    private void ShowWindowWithPlacement(Microsoft.UI.WindowId parentWindowId)
    {
        if (!_hasPlacement)
        {
            DisplayArea area = DisplayArea.GetFromWindowId(
                parentWindowId,
                DisplayAreaFallback.Nearest
            );
            WindowPlacement.CenterInScreen(AppWindow, area, 1200, 676);
            _placement = new RectInt32(
                AppWindow.Position.X,
                AppWindow.Position.Y,
                AppWindow.Size.Width,
                AppWindow.Size.Height
            );
            _hasPlacement = true;
        }
        User32.ShowWindow(
            WindowHandle,
            _placementMaximized
                ? ShowWindowCommand.SW_SHOWMAXIMIZED
                : ShowWindowCommand.SW_SHOWNORMAL
        );
    }

    private void ImageViewWindow_Activated(object sender, WindowActivatedEventArgs e)
    {
        Activated -= ImageViewWindow_Activated;
        _restoringPlacement = false;
        if (_pendingPlacement is not RectInt32 pending)
        {
            return;
        }
        _pendingPlacement = null;
        // 最大化态已由 SW_SHOWMAXIMIZED 显示，此时 MoveAndResize 会破坏最大化状态，故不动窗口；
        // 正常态则在窗口落到目标显示器（DPI 已切换）后重摆一次，才能还原精确的物理尺寸
        if (!_placementMaximized)
        {
            ApplyPlacement(pending);
        }
    }

    private void AppWindow_Changed(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (
            _closing || (!args.DidPositionChange && !args.DidSizeChange && !args.DidPresenterChange)
        )
        {
            return;
        }
        // 拖动/缩放途中 Changed 触发很密，防抖 500ms，避免每帧写一次 config
        _placementTimer ??= CreatePlacementTimer();
        _placementTimer.Stop();
        _placementTimer.Start();
    }

    private Microsoft.UI.Dispatching.DispatcherQueueTimer CreatePlacementTimer()
    {
        Microsoft.UI.Dispatching.DispatcherQueueTimer timer = this.DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(500);
        timer.IsRepeating = false;
        timer.Tick += (_, _) => SavePlacement();
        return timer;
    }

    private void AppWindow_Closing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        PrepareClose();
    }

    /// <summary>
    /// 关闭收尾：停防抖、落盘几何。Closing 与程序化关闭共用，重复调用无副作用。
    /// </summary>
    private void PrepareClose()
    {
        _closing = true;
        _placementTimer?.Stop();
        SavePlacement();
    }

    /// <summary>
    /// 程序化关闭：WinAppSDK 下 Close() 不保证触发 AppWindow.Closing，
    /// 所以自定义关闭按钮 / Esc 走这里，先自行落盘再关。
    /// </summary>
    private void CloseWindow()
    {
        PrepareClose();
        Close();
    }

    /// <summary>
    /// 记录当前几何：最大化时保留进入最大化前的位置（此时 AppWindow.Position/Size 是最大化后的矩形），
    /// 最小化/全屏时不写（尺寸不可信）。只在值变化时落盘，SetValue 内部会跳过重复值。
    /// </summary>
    private void SavePlacement()
    {
        // 防抖定时器可能在窗口销毁后才 tick，此时 AppWindow 已失效；
        // 状态保存是辅助逻辑，抛异常不能影响关窗
        try
        {
            if (AppWindow.Presenter is not OverlappedPresenter presenter)
            {
                return;
            }
            switch (presenter.State)
            {
                case OverlappedPresenterState.Minimized:
                    return;
                case OverlappedPresenterState.Maximized:
                    _placementMaximized = true;
                    break;
                default:
                    _placement = new RectInt32(
                        AppWindow.Position.X,
                        AppWindow.Position.Y,
                        AppWindow.Size.Width,
                        AppWindow.Size.Height
                    );
                    _placementMaximized = false;
                    break;
            }
            AppConfig.ImageViewWindowPlacement = WindowPlacement.Format(
                _placement,
                _placementMaximized
            );
        }
        catch { }
    }

    #endregion


    #region Operation


    public async Task ShowWindowAsync(
        Microsoft.UI.WindowId windowId,
        ScreenshotItem screenshotItem,
        ObservableCollection<ScreenshotItem>? collection,
        bool autoOcr = false
    )
    {
        try
        {
            CurrentScreenshot = screenshotItem;
            ScreenshotCollection = collection;
            ShowWindowWithPlacement(windowId);
            await Task.Delay(1);
            await LoadItemAsync(screenshotItem);
            if (autoOcr)
            {
                await RunOcrAsync();
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to show image view window");
        }
    }

    public async Task ShowWindowAsync(
        Microsoft.UI.WindowId windowId,
        string file,
        bool showGallary,
        bool autoOcr = false
    )
    {
        try
        {
            if (showGallary)
            {
                string? folder = Path.GetDirectoryName(file);
                if (Directory.Exists(folder))
                {
                    var list = Directory
                        .GetFiles(folder)
                        .Where(ScreenshotHelper.IsSupportedExtension)
                        .Select(x => new ScreenshotItem(x))
                        .OrderByDescending(x => x.CreationTime)
                        .ToList();
                    ScreenshotCollection = new(list);
                }
            }
            if (
                ScreenshotCollection?.FirstOrDefault(x => x.FilePath == file) is ScreenshotItem item
            )
            {
                CurrentScreenshot = item;
            }
            else
            {
                CurrentScreenshot = new ScreenshotItem(file);
                ScreenshotCollection ??= new();
                ScreenshotCollection.Insert(0, CurrentScreenshot);
            }
            ShowWindowWithPlacement(windowId);
            await Task.Delay(1);
            await LoadImageAsync(CurrentScreenshot.FilePath);
            if (autoOcr)
            {
                await RunOcrAsync();
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to show image view window");
        }
    }

    public void ShowWindow(Microsoft.UI.WindowId windowId)
    {
        try
        {
            StackPanel_NoImage.Visibility = Visibility.Visible;
            ShowWindowWithPlacement(windowId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to show image view window");
        }
    }

    private void Button_EditImage_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Grid_EditImage.Visibility =
                Grid_EditImage.Visibility is Visibility.Visible
                    ? Visibility.Collapsed
                    : Visibility.Visible;
            ResetZoomFactor();
        }
        catch { }
    }

    private async void MenuFlyoutItem_OpenNewFile_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var files = await FileDialogHelper.PickMultipleFilesAsync(Content.XamlRoot);
            var items = files
                .Where(ScreenshotHelper.IsSupportedExtension)
                .Select(x => new ScreenshotItem(x))
                .ToList();
            if (items.Count == 0)
            {
                return;
            }
            ScreenshotCollection = new(items);
            CurrentScreenshot = items.First();
            await LoadImageAsync(CurrentScreenshot.FilePath);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to open new files");
        }
    }

    private async void MenuFlyoutItem_OpenInExplorer_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (File.Exists(CurrentFilePath))
            {
                var file = await StorageFile.GetFileFromPathAsync(CurrentFilePath);
                var options = new FolderLauncherOptions();
                options.ItemsToSelect.Add(file);
                await Launcher.LaunchFolderAsync(await file.GetParentAsync(), options);
            }
            else
            {
                ShowInfo(InfoBarSeverity.Warning, Lang.ImageViewWindow_FileDoesNotExist, "", 5000);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to open file in explorer");
        }
    }

    private async void MenuFlyoutItem_OpenWithDefault_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (File.Exists(CurrentFilePath))
            {
                var file = await StorageFile.GetFileFromPathAsync(CurrentFilePath);
                await Launcher.LaunchFileAsync(file);
            }
            else
            {
                ShowInfo(InfoBarSeverity.Warning, Lang.ImageViewWindow_FileDoesNotExist, "", 5000);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to open file with default application");
        }
    }

    private async void MenuFlyoutItem_OpenWith_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (File.Exists(CurrentFilePath))
            {
                var file = await StorageFile.GetFileFromPathAsync(CurrentFilePath);
                var options = new LauncherOptions { DisplayApplicationPicker = true };
                await Launcher.LaunchFileAsync(file, options);
            }
            else
            {
                ShowInfo(InfoBarSeverity.Warning, Lang.ImageViewWindow_FileDoesNotExist, "", 5000);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to open file with application picker");
        }
    }

    private async void MenuFlyoutItem_CopyFile_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (File.Exists(CurrentFilePath))
            {
                var file = await StorageFile.GetFileFromPathAsync(CurrentFilePath);
                ClipboardHelper.SetStorageItems(DataPackageOperation.Copy, file);
                ShowInfo(InfoBarSeverity.Success, Lang.ImageViewWindow_CopiedToClipboard, "", 2000);
            }
            else
            {
                ShowInfo(InfoBarSeverity.Warning, Lang.ImageViewWindow_FileDoesNotExist, "", 5000);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to copy file to clipboard");
        }
    }

    private void MenuFlyoutItem_CopyPath_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (File.Exists(CurrentFilePath))
            {
                ClipboardHelper.SetText(CurrentFilePath);
                ShowInfo(InfoBarSeverity.Success, Lang.ImageViewWindow_CopiedToClipboard, "", 2000);
            }
            else
            {
                ShowInfo(InfoBarSeverity.Warning, Lang.ImageViewWindow_FileDoesNotExist, "", 5000);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to copy file path to clipboard");
        }
    }

    private async void MenuFlyoutItem_CopyImage_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (File.Exists(CurrentFilePath))
            {
                var file = await StorageFile.GetFileFromPathAsync(CurrentFilePath);
                ClipboardHelper.SetBitmap(file);
                ShowInfo(InfoBarSeverity.Success, Lang.ImageViewWindow_CopiedToClipboard, "", 2000);
            }
            else if (
                _sourceBitmap is not null
                && _sourceBitmap.Format is DirectXPixelFormat.B8G8R8A8UIntNormalized
            )
            {
                // 内存对象（无文件）：直接从 _sourceBitmap 拷 BGRA 到剪贴板。
                // 回读与 CF_DIB 重试都是长阻塞，挪出 UI 线程（与图库复制同款做法）
                int w = (int)_sourceBitmap.SizeInPixels.Width;
                int h = (int)_sourceBitmap.SizeInPixels.Height;
                var bitmap = _sourceBitmap;
                bool copied = await Task.Run(() =>
                    ClipboardHelper.SetBitmapDib(w, h, bitmap.GetPixelBytes())
                );
                if (!copied)
                {
                    ShowInfo(InfoBarSeverity.Error, Lang.ImageViewWindow_CopyToClipboard, "", 5000);
                    return;
                }
                ShowInfo(InfoBarSeverity.Success, Lang.ImageViewWindow_CopiedToClipboard, "", 2000);
            }
            else
            {
                ShowInfo(InfoBarSeverity.Warning, Lang.ImageViewWindow_FileDoesNotExist, "", 5000);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to copy image to clipboard");
        }
    }

    private async void Button_DeleteImage_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (File.Exists(CurrentFilePath))
            {
                ScreenshotItem? next = null;
                if (CurrentScreenshot is not null && ScreenshotCollection is not null)
                {
                    int index = ScreenshotCollection.IndexOf(CurrentScreenshot);
                    if (index + 1 < ScreenshotCollection.Count)
                    {
                        next = ScreenshotCollection[index + 1];
                        ScreenshotCollection.Remove(CurrentScreenshot);
                    }
                    else
                    {
                        ScreenshotCollection.Remove(CurrentScreenshot);
                        next = ScreenshotCollection.LastOrDefault();
                    }
                }
                var file = await StorageFile.GetFileFromPathAsync(CurrentFilePath);
                await file.DeleteAsync();
                if (next is not null)
                {
                    CurrentScreenshot = next;
                    await LoadImageAsync(CurrentScreenshot.FilePath);
                }
                else
                {
                    ResetState();
                }
                Flyout_DeleteImage.Hide();
            }
        }
        catch (UnauthorizedAccessException ex)
        {
            ShowInfo(
                InfoBarSeverity.Warning,
                Lang.ImageViewWindow_UnableToDeleteTheFile,
                Lang.ImageViewWindow_InsufficientPermissionsOrTheFileIsInUse,
                5000
            );
            _logger.LogError(ex, "Failed to delete image file");
        }
        catch (Exception ex)
        {
            ShowInfo(
                InfoBarSeverity.Error,
                Lang.ImageViewWindow_FailedToDeleteImageFile,
                ex.Message,
                0
            );
            _logger.LogError(ex, "Failed to delete image file");
        }
    }

    private void Button_OpenFullScreen_Click(object sender, RoutedEventArgs e)
    {
        FullScreen();
    }

    private void ToggleButton_AlwaysOnTop_Checked(object sender, RoutedEventArgs e)
    {
        SetAlwaysOnTop(true);
    }

    private void ToggleButton_AlwaysOnTop_Unchecked(object sender, RoutedEventArgs e)
    {
        SetAlwaysOnTop(false);
    }

    /// <summary>
    /// 置顶开关。进出全屏会换成新 presenter，退出时需按开关状态重新应用。
    /// </summary>
    private void SetAlwaysOnTop(bool value)
    {
        try
        {
            if (AppWindow.Presenter is OverlappedPresenter presenter)
            {
                presenter.IsAlwaysOnTop = value;
            }
        }
        catch { }
    }

    private void Button_Minimize_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            User32.ShowWindow(WindowHandle, ShowWindowCommand.SW_MINIMIZE);
        }
        catch { }
    }

    private void Button_CloseFullScreen_Click(object sender, RoutedEventArgs e)
    {
        FullScreen();
    }

    private void Button_CloseWindow_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            CloseWindow();
        }
        catch { }
    }

    private void FullScreen()
    {
        try
        {
            if (AppWindow.Presenter is OverlappedPresenter overlappedPresenter)
            {
                _maximizedBeforeFullScreen =
                    overlappedPresenter.State is OverlappedPresenterState.Maximized;
                AppWindow.SetPresenter(AppWindowPresenterKind.FullScreen);
                RowDefinition_0.Height = new GridLength(0);
                RowDefinition_2.Height = new GridLength(0);
                RowDefinition_3.Height = new GridLength(0);
                ColumnDefinition_1.Width = new GridLength(0);
                StackPanel_FullScreenWindowCaption.Visibility = Visibility.Visible;
            }
            else
            {
                AppWindow.SetPresenter(AppWindowPresenterKind.Overlapped);
                // 换回 Overlapped 是新 presenter：先摆回记住的几何，再按进入全屏前的状态恢复最大化/置顶
                ApplyPlacement(_placement);
                if (
                    _maximizedBeforeFullScreen
                    && AppWindow.Presenter is OverlappedPresenter presenter
                )
                {
                    presenter.Maximize();
                }
                SetAlwaysOnTop(ToggleButton_AlwaysOnTop.IsChecked is true);
                RowDefinition_0.Height = new GridLength(48);
                RowDefinition_2.Height = new GridLength(0, GridUnitType.Auto);
                RowDefinition_3.Height = new GridLength(48);
                ColumnDefinition_1.Width = new GridLength(0, GridUnitType.Auto);
                StackPanel_FullScreenWindowCaption.Visibility = Visibility.Collapsed;
            }
        }
        catch { }
    }

    private void ScrollViewer_Image_DragOver(object sender, DragEventArgs e)
    {
        try
        {
            e.AcceptedOperation = DataPackageOperation.Copy;
        }
        catch { }
    }

    private async void ScrollViewer_Image_Drop(object sender, DragEventArgs e)
    {
        try
        {
            var items = await e.DataView.GetStorageItemsAsync();
            if (
                items.Count == 1
                && items[0] is StorageFile { Path: "" } image
                && ScreenshotHelper.IsSupportedExtension(image.FileType)
            )
            {
                // 从浏览器或其他应用拖入的非本地文件图片
                await LoadImageAsync(image);
                CurrentScreenshot = null;
                ScreenshotCollection = null;
                ToggleButton_ShowGallery.IsChecked = false;
                ToggleButton_ShowGallery.IsEnabled = false;
                TextBlock_ImageIndex.Visibility = Visibility.Collapsed;
                return;
            }

            var list = new List<string>();
            foreach (var item in items)
            {
                if (
                    item is StorageFile { Path: not "" } file
                    && ScreenshotHelper.IsSupportedExtension(file.FileType)
                )
                {
                    list.Add(file.Path);
                }
                else if (item is StorageFolder folder)
                {
                    var files = await folder.GetFilesAsync();
                    list.AddRange(
                        files
                            .Where(x => ScreenshotHelper.IsSupportedExtension(x.FileType))
                            .Select(x => x.Path)
                    );
                }
            }
            var screenshotItems = list.Select(x => new ScreenshotItem(x)).ToList();
            if (screenshotItems.Count == 0)
            {
                return;
            }
            ScreenshotCollection = new(screenshotItems);
            CurrentScreenshot = screenshotItems.First();
            await LoadImageAsync(CurrentScreenshot.FilePath);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Drop images");
        }
    }

    private void Button_CloseEditGrid_Click(object sender, RoutedEventArgs e)
    {
        Grid_EditImage.Visibility = Visibility.Collapsed;
        ResetZoomFactor();
    }

    private async void Button_ExportImage_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_sourceBitmap is null)
            {
                return;
            }
            var bitmap = _sourceBitmap;
            float maxCLL = MaxCLL,
                maxFALL = MaxFALL,
                outputNits = SDRLuminance;
            ColorPrimaries colorPrimaries = ImageColorPrimaries;
            string name = Path.GetFileNameWithoutExtension(CurrentFileName);
            ICanvasImage output = GetDrawOutput(out int displayMode);
            bool imageHdr =
                bitmap.Format
                is DirectXPixelFormat.R16G16B16A16Float
                    or DirectXPixelFormat.R32G32B32A32Float;
            bool displayHdr = displayMode is 2;
            using var ms = new MemoryStream();
            bool writeColorProfile = AppConfig.EnableScreenshotColorManagement;

            string? path;
            Task encodeTask;
            // hdr&sdr 分支的 SDR 渲染目标：switch 只创建 Task 不执行（提前 dispose 会赶在编码读位图前），
            // 统一在外层 await 之后释放，异常路径走 finally 同样释放
            CanvasRenderTarget? sdr8 = null;
            if (displayHdr)
            {
                // hdr image & hdr display
                path = await FileDialogHelper.OpenSaveFileDialogAsync(
                    Content.XamlRoot,
                    name,
                    ("AVIF", ".avif"),
                    ("JPEG XL", ".jxl")
                );
                if (string.IsNullOrWhiteSpace(path))
                {
                    return;
                }
                encodeTask = Path.GetExtension(path).ToLowerInvariant() switch
                {
                    ".avif" => ImageSaver.SaveAsAvifAsync(
                        bitmap,
                        ms,
                        colorPrimaries,
                        100,
                        null,
                        writeColorProfile,
                        MaxCLL,
                        MaxFALL
                    ),
                    ".jxl" => ImageSaver.SaveAsJxlAsync(
                        bitmap,
                        ms,
                        colorPrimaries,
                        0f,
                        null,
                        writeColorProfile
                    ),
                    _ => throw new ArgumentOutOfRangeException(
                        $"File extension '{Path.GetExtension(path)}' is not supported."
                    ),
                };
            }
            else if (!imageHdr)
            {
                // sdr image & sdr display
                path = await FileDialogHelper.OpenSaveFileDialogAsync(
                    Content.XamlRoot,
                    name,
                    ("PNG", ".png"),
                    ("AVIF", ".avif"),
                    ("JPEG XL", ".jxl")
                );
                if (string.IsNullOrWhiteSpace(path))
                {
                    return;
                }
                encodeTask = Path.GetExtension(path).ToLowerInvariant() switch
                {
                    ".png" => ImageSaver.SaveAsPngAsync(
                        bitmap,
                        ms,
                        colorPrimaries,
                        null,
                        writeColorProfile
                    ),
                    ".avif" => ImageSaver.SaveAsAvifAsync(
                        bitmap,
                        ms,
                        colorPrimaries,
                        100,
                        null,
                        writeColorProfile
                    ),
                    ".jxl" => ImageSaver.SaveAsJxlAsync(
                        bitmap,
                        ms,
                        colorPrimaries,
                        0f,
                        null,
                        writeColorProfile
                    ),
                    _ => throw new ArgumentOutOfRangeException(
                        $"File extension '{Path.GetExtension(path)}' is not supported."
                    ),
                };
            }
            else
            {
                // hdr image & sdr display：两组同扩展名（SDR/Ultra HDR 的 .jpg、SDR/HDR 的 .png），
                // WinRT picker 拿不到用户选了哪个 filter，走带序号的 Win32 对话框
                var picked = await FileDialogHelper.OpenSaveFileDialogWithFilterIndexAsync(
                    Content.XamlRoot,
                    name,
                    ("SDR JPEG", ".jpg"),
                    ("Ultra HDR JPEG", ".jpg"),
                    ("SDR PNG", ".png")
                );
                if (picked is null)
                {
                    return;
                }
                (path, int filterIndex) = picked.Value;
                // SDR JPEG / SDR PNG：渲染 SDR 显示管线（HdrToneMap + 白电平 + 色彩管理）到 8bit，所见即所得
                encodeTask = filterIndex switch
                {
                    0 => ImageSaver.SaveAsJpegAsync(
                        sdr8 = RenderToSdr8bit(output, bitmap),
                        ms,
                        100
                    ),
                    1 => ImageSaver.SaveAsUhdrAsync(bitmap, ms, maxCLL, outputNits),
                    2 => ImageSaver.SaveAsPngAsync(
                        sdr8 = RenderToSdr8bit(output, bitmap),
                        ms,
                        ColorPrimaries.BT709,
                        null,
                        false
                    ),
                    _ => throw new ArgumentOutOfRangeException(
                        $"Unknown filter index {filterIndex}."
                    ),
                };
            }
            try
            {
                await encodeTask;
            }
            finally
            {
                sdr8?.Dispose();
            }

            ms.Position = 0;
            using var fs = File.Create(path);
            await ms.CopyToAsync(fs);
            var file = await StorageFile.GetFileFromPathAsync(path);
            var folder = await file.GetParentAsync();
            var folderOptions = new FolderLauncherOptions();
            folderOptions.ItemsToSelect.Add(file);
            await Launcher.LaunchFolderAsync(folder, folderOptions);
        }
        catch (Exception ex)
        {
            ShowInfo(InfoBarSeverity.Error, Lang.ImageViewWindow_FailedToSaveImage, ex.Message, 0);
            _logger.LogError(ex, "Failed to export image");
        }
    }

    /// <summary>
    /// 把显示管线图像（SDR 模式的 tonemap 链）渲染到 8bit B8G8R8A8——所见即所得的 SDR 导出像素。
    /// 链输出是线性 scRGB，画进 8bit 前必须补 sRGB OETF（显示路径由 DWM 对 float swapchain 编码，
    /// 落盘文件没有这层），否则按 sRGB 解读严重偏暗——与 TonemapToSdr / Ultra HDR 基图同款处理。
    /// </summary>
    private static CanvasRenderTarget RenderToSdr8bit(ICanvasImage output, CanvasBitmap sizeSource)
    {
        var rt = new CanvasRenderTarget(
            CanvasDevice.GetSharedDevice(),
            sizeSource.SizeInPixels.Width,
            sizeSource.SizeInPixels.Height,
            96,
            DirectXPixelFormat.B8G8R8A8UIntNormalized,
            CanvasAlphaMode.Premultiplied
        );
        try
        {
            using var ds = rt.CreateDrawingSession();
            using var gamma = new SrgbGammaEffect
            {
                Source = output,
                GammaMode = SrgbGammaMode.OETF,
                BufferPrecision = CanvasBufferPrecision.Precision16Float,
            };
            ds.DrawImage(gamma);
            return rt;
        }
        catch
        {
            // 渲染段（设备丢失等）抛出时 rt 还没赋给外层 sdr8，就地释放防 GPU 表面靠 GC 延迟回收
            rt.Dispose();
            throw;
        }
    }

    #endregion


    #region Shortcut


    private void RootGrid_KeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        // OCR 模式 Ctrl+C：复制当前拖选选区（复制只走这里，无任何自动复制）
        // KeyRoutedEventArgs 无 KeyModifiers 属性（Pointer 系 args 才有），只能查键盘状态
        if (_ocrActive && e.Key is VirtualKey.C)
        {
            var ctrl = Microsoft
                .UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control)
                .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
            if (ctrl && _ocrSelAnchor >= 0 && _ocrSelActive >= 0)
            {
                var text = GetSelectedText(_ocrSelAnchor, _ocrSelActive);
                if (!string.IsNullOrEmpty(text))
                {
                    CopyTextToClipboard(text);
                    e.Handled = true;
                    return;
                }
            }
        }
        // OCR 模式 Ctrl+A：全选（输入框选区语义）
        if (_ocrActive && e.Key is VirtualKey.A)
        {
            var ctrl = Microsoft
                .UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control)
                .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
            int totalWords = _ocrLines.Sum(l => l.Words.Count);
            if (ctrl && totalWords > 0)
            {
                _ocrSelAnchor = 0;
                _ocrSelActive = totalWords - 1;
                DrawImage();
                e.Handled = true;
                return;
            }
        }
        // Ctrl+W：关窗（与标题栏 × 一致）
        if (e.Key is VirtualKey.W)
        {
            var ctrl = Microsoft
                .UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control)
                .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
            if (ctrl)
            {
                CloseWindow();
                e.Handled = true;
                return;
            }
        }
        if (e.Key is VirtualKey.Escape)
        {
            if (_ocrActive)
            {
                ExitOcrMode();
                e.Handled = true;
                return;
            }
            CloseWindow();
        }
        else if (e.Key is VirtualKey.Left or VirtualKey.Up)
        {
            LoadPreviewImage();
        }
        else if (e.Key is VirtualKey.Right or VirtualKey.Down)
        {
            LoadNextImage();
        }
        else if (e.Key is VirtualKey.F11)
        {
            FullScreen();
        }
    }

    #endregion


    #region OCR


    private bool _ocrActive;
    private List<OcrLine> _ocrLines = [];

    /// <summary>
    /// 识别文字：oneocr 引擎（照片应用同款，随安装包分发）+ swapchain 聚光灯遮罩
    /// （无 XAML overlay，不碰 ScrollViewer 布局）。再点按钮 / ESC / 切图退出；拖选后 Ctrl+C 复制。
    /// </summary>
    private async void Button_Ocr_Click(object sender, RoutedEventArgs e)
    {
        if (_ocrActive)
        {
            ExitOcrMode();
            return;
        }
        await RunOcrAsync();
    }

    /// <summary>
    /// 图库/剪贴板右键「识别文字」入口复用：打开查看器加载完直接进入 OCR。
    /// </summary>
    private async Task RunOcrAsync()
    {
        if (_sourceBitmap is null)
            return;

        // 选了 OneOCR 但文件未落地：首次使用引导配置（toast + 弹配置对话框）。
        // 不自动重跑：配置完用户再点一次即可，递归重试反而引入风险。
        if (AppConfig.OcrEngine == 0 && !OcrHelper.IsOneOcrReady)
        {
            ShowInfo(InfoBarSeverity.Informational, Lang.Ocr_NotConfigured, "", 3000);
            var dialog = new Starshot.Features.Setting.OcrEngineDialog
            {
                XamlRoot = Content.XamlRoot,
            };
            await dialog.ShowAsync();
            return;
        }

        Button_Ocr.IsEnabled = false;
        try
        {
            // GPU 取像素留在 UI 线程（CanvasDevice 非线程安全），纯 CPU 识别下线程池
            var prep = OcrHelper.PreparePixels(_sourceBitmap);
            var lines = await Task.Run(() =>
                OcrHelper.RecognizeAsync(prep.Pixels, prep.Width, prep.Height, prep.Scale)
            );
            // null = 双引擎都不可用（oneocr 缺文件 + 旧引擎无语言包）；空列表 = 识别了但没文字
            if (lines is null)
            {
                ShowInfo(InfoBarSeverity.Warning, Lang.Ocr_NoEngine, "", 5000);
                _ = await Launcher.LaunchUriAsync(new Uri("ms-settings:regionlanguage"));
                return;
            }
            if (lines.Count == 0)
            {
                ShowInfo(InfoBarSeverity.Informational, Lang.Ocr_NoneFound, "", 3000);
                return;
            }
            _ocrLines = lines;
            _ocrActive = true;
            DrawImage();
            // 文件在但 init 失败（模型/dll 损坏类深层问题）：不弹配置对话框，
            // toast 指路日志与重新获取；识别本身已降级系统引擎完成
            if (AppConfig.OcrEngine == 0 && OcrHelper.OneOcrInitFailed)
            {
                ShowInfo(InfoBarSeverity.Warning, Lang.Ocr_InitFailed, "", 5000);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "OCR recognize");
            ShowInfo(InfoBarSeverity.Error, Lang.Ocr_Failed, "", 5000);
        }
        finally
        {
            Button_Ocr.IsEnabled = true;
        }
    }

    private void ExitOcrMode()
    {
        _ocrActive = false;
        _ocrLines = [];
        _ocrSelAnchor = -1;
        _ocrSelActive = -1;
        ResetOcrCursor();
        DrawImage();
    }

    private void CopyTextToClipboard(string text)
    {
        try
        {
            ClipboardHelper.SetText(text);
            ShowInfo(InfoBarSeverity.Success, Lang.ImageViewWindow_CopiedToClipboard, "", 2000);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "OCR copy");
        }
    }

    #endregion


    #region InfoBar


    private CancellationTokenSource _infoBarCts;

    private async void ShowInfo(
        InfoBarSeverity severity,
        string title,
        string content,
        int hideDelay = 0
    )
    {
        try
        {
            _infoBarCts?.Cancel();
            _infoBarCts = new();
            CancellationToken token = _infoBarCts.Token;
            InfoBar_Tips.Severity = severity;
            InfoBar_Tips.Title = title;
            InfoBar_Tips.Content = content;
            InfoBar_Tips.IsOpen = true;
            if (hideDelay <= 0)
            {
                return;
            }
            await Task.Delay(hideDelay, CancellationToken.None);
            if (token.IsCancellationRequested)
            {
                return;
            }
            InfoBar_Tips.IsOpen = false;
        }
        catch { }
    }

    #endregion


    #region Others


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

    public static Visibility ObjectToVisibility(object obj)
    {
        return obj is null ? Visibility.Collapsed : Visibility.Visible;
    }

    public static Visibility ObjectToVisibilityReversed(bool? value)
    {
        return value is true ? Visibility.Collapsed : Visibility.Visible;
    }

    public static bool ObjectToBool(object obj)
    {
        return obj is not null;
    }

    public static string AddOne(int value)
    {
        return (value + 1).ToString();
    }

    #endregion


    private static Matrix5x4 ToMatrix5x4(Matrix4x4 matrix4x4)
    {
        return new Matrix5x4(
            matrix4x4.M11,
            matrix4x4.M12,
            matrix4x4.M13,
            matrix4x4.M14,
            matrix4x4.M21,
            matrix4x4.M22,
            matrix4x4.M23,
            matrix4x4.M24,
            matrix4x4.M31,
            matrix4x4.M32,
            matrix4x4.M33,
            matrix4x4.M34,
            matrix4x4.M41,
            matrix4x4.M42,
            matrix4x4.M43,
            matrix4x4.M44,
            0,
            0,
            0,
            0
        );
    }
}
