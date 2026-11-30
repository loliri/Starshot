using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Effects;
using Microsoft.Graphics.Display;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Starshot.Features.Codec;
using Starshot.Helpers;
using Starward.Codec.ICC;
using Vanara.PInvoke;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Storage;

namespace Starshot.Features.Screenshot;

internal class ScreenCaptureService
{
    private static ScreenCaptureService? _instance;
    private static ScreenCaptureService Instance =>
        _instance ??= AppConfig.GetService<ScreenCaptureService>();

    private readonly ILogger<ScreenCaptureService> _logger;

    private ScreenCaptureInfoWindow? _infoWindow;
    private RegionCaptureWindow? _regionWindow;

    /// <summary>
    /// 全屏静默关闭（默认）时直接显示；
    /// 开=弹窗前查会话状态，D3D 独占全屏运行中不显示（浮窗会把游戏最小化到桌面），其余照常。
    /// 查询失败按可显示处理——检测不可用不误伤正常弹窗。
    /// </summary>
    internal static bool ShouldShowInfoWindow()
    {
        if (!AppConfig.MuteNotificationInFullscreen)
            return true;
        return Shell32.SHQueryUserNotificationState(out var state).Failed
            || state != Shell32.QUERY_USER_NOTIFICATION_STATE.QUNS_RUNNING_D3D_FULL_SCREEN;
    }

    private static SemaphoreSlim _encodeSlim = new(1);

    private static int _isCapturing;

    public ScreenCaptureService(ILogger<ScreenCaptureService> logger)
    {
        _logger = logger;
    }

    public static void Capture()
    {
        Instance.CaptureInternal();
    }

    /// <summary>
    /// 隐藏已有信息浮窗并清理计数（与自动关闭走同一套清理）。
    /// </summary>
    public static void HideInfoWindow() => _instance?._infoWindow?.HideFromSetting();

    /// <summary>
    /// 设置页切换「信息浮窗对屏幕捕获隐身」后，让已存在的浮窗立即应用新状态
    /// </summary>
    public static void RefreshInfoWindowCaptureAffinity()
    {
        Instance._infoWindow?.ApplyCaptureAffinity();
    }

    /// <summary>
    /// 获取窗口所在桌面的高级色彩信息
    /// </summary>
    public static DisplayInformation GetDisplayInformationFromWindowHandle(nint hwnd)
    {
        HMONITOR monitor = User32.MonitorFromWindow(
            hwnd,
            User32.MonitorFlags.MONITOR_DEFAULTTONEAREST
        );
        return DisplayInformation.CreateForDisplayId(new((ulong)monitor.DangerousGetHandle()));
    }

    // 逻辑直接取自 ScreenshotSetting.TestCaptureAsync（设置页测试截图按钮），
    // 仅替换：窗口句柄来源（前台窗口）、配置项来源（AppConfig）、输出目录（进程名子目录），并去掉 UI 部分。
    private async void CaptureInternal()
    {
        if (Interlocked.CompareExchange(ref _isCapturing, 1, 0) != 0)
            return;
        bool guardReleased = false;
        nint hwnd = (nint)User32.GetForegroundWindow();
        if (hwnd == IntPtr.Zero)
        {
            Interlocked.Exchange(ref _isCapturing, 0);
            return;
        }
        string processName = GetProcessNameFromWindowHandle(hwnd);
        string processExeName = GetProcessExeNameFromWindowHandle(hwnd);
        bool captureStarted = false;
        try
        {
            HMONITOR monitor;
            if (
                (CaptureMonitorSource)AppConfig.ScreenshotCaptureMonitorSource
                is CaptureMonitorSource.Cursor
            )
            {
                User32.GetCursorPos(out var pt);
                monitor = User32.MonitorFromPoint(pt, User32.MonitorFlags.MONITOR_DEFAULTTONEAREST);
            }
            else
            {
                monitor = User32.MonitorFromWindow(
                    hwnd,
                    User32.MonitorFlags.MONITOR_DEFAULTTONEAREST
                );
            }
            Microsoft.UI.DisplayId displayId = new((ulong)monitor.DangerousGetHandle());
            using DisplayInformation displayInfo = DisplayInformation.CreateForDisplayId(displayId);
            DisplayAdvancedColorInfo colorInfo = displayInfo.GetAdvancedColorInfo();
            // 格式按显示器模式分支（内容真假此时未知，WGC 也无接口预查）：SDR 显示器整条合成就是
            // 8bit sRGB，RGBA8 无损直拷；HDR 显示器一律 float——SDR 内容经 DWM 合成也被拉到
            // [0, SDRWhiteLevel/80] 值域（最高 6 倍），走 8bit 通道会被系统截掉，必须 float 抓后自己映射
            DirectXPixelFormat pixelFormat =
                colorInfo.CurrentAdvancedColorKind is DisplayAdvancedColorKind.HighDynamicRange
                    ? DirectXPixelFormat.R16G16B16A16Float
                    : DirectXPixelFormat.R8G8B8A8UIntNormalized;
            using Direct3D11CaptureFrame frame = await ScreenCaptureHelper.CaptureMonitorAsync(
                monitor.DangerousGetHandle(),
                pixelFormat
            );
            DateTimeOffset frameTime = DateTimeOffset.Now;
            using CanvasBitmap canvasBitmap = CanvasBitmap.CreateFromDirect3D11Surface(
                CanvasDevice.GetSharedDevice(),
                frame.Surface,
                96
            );

            float maxCLL = -1;
            float maxFALL = -1;
            float sdrWhiteLevel = 80;
            bool hdr = canvasBitmap.Format is DirectXPixelFormat.R16G16B16A16Float;
            if (hdr)
            {
                (maxCLL, maxFALL) = GetContentLightLevels(canvasBitmap);
                sdrWhiteLevel = (float)colorInfo.SdrWhiteLevelInNits;
            }

            if (ShouldShowInfoWindow())
            {
                _infoWindow ??= new ScreenCaptureInfoWindow();
                _infoWindow.CaptureStart(displayId, canvasBitmap, maxCLL);
            }
            captureStarted = true;

            string windowTitle = "";
            try
            {
                int titleLen = User32.GetWindowTextLength(hwnd);
                if (titleLen > 0)
                {
                    var titleSb = new StringBuilder(titleLen + 1);
                    User32.GetWindowText(hwnd, titleSb, titleLen + 1);
                    windowTitle = titleSb.ToString();
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed to get window title for hwnd {Hwnd}", hwnd);
            }

            // 守卫只挡"抓帧"；编码慢且已由 _encodeSlim 单独串行，这里放守卫让下一次按下能立刻进
            Interlocked.Exchange(ref _isCapturing, 0);
            guardReleased = true;

            await SaveCaptureAsync(
                canvasBitmap,
                processName,
                processExeName,
                windowTitle,
                frameTime,
                displayInfo,
                maxCLL,
                maxFALL,
                sdrWhiteLevel,
                displayId
            );
            _logger.LogInformation("Screenshot saved");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "An error occurred while capturing the screen.");
            if (ShouldShowInfoWindow())
            {
                _infoWindow ??= new ScreenCaptureInfoWindow();
                _infoWindow.CaptureError(hwnd, captureStarted);
            }
        }
        finally
        {
            if (!guardReleased)
            {
                Interlocked.Exchange(ref _isCapturing, 0);
            }
        }
    }

    // ==================== 区域截图 ====================

    public static void CaptureRegion()
    {
        Instance.CaptureRegionInternal();
    }

    /// <summary>
    /// 仅复制：区域选区 → 只进剪贴板，不存文件、不弹信息窗、无视"自动复制"开关
    /// </summary>
    public static void CaptureRegionCopyOnly()
    {
        Instance.CaptureRegionInternal(copyOnly: true);
    }

    /// <summary>
    /// 识别文字：区域选区 → OCR 全文进剪贴板，不存文件
    /// </summary>
    public static void CaptureRegionOcrCopy()
    {
        Instance.CaptureRegionInternal(ocrCopy: true);
    }

    /// <summary>
    /// 只选区不截图：弹同样的覆盖层，确认后返回选区中心所在显示器 + 选区（该显示器内、
    /// 显示器相对物理像素）。取消/失败返回 null；不存文件、不写剪贴板、不弹信息窗。
    /// </summary>
    public static Task<(nint Monitor, RectInt32 Rect)?> SelectRegionAsync()
    {
        var tcs = new TaskCompletionSource<(nint Monitor, RectInt32 Rect)?>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        Instance.CaptureRegionInternal(selectResult: tcs);
        return tcs.Task;
    }

    private enum OcrCopyResult
    {
        Copied,
        NoText,
        NoEngine,
        Failed,
    }

    /// <summary>
    /// 选区 OCR → 全文进剪贴板。sdrCrop 已是覆盖层 tonemap 好的 B8G8R8A8，
    /// UI 线程取像素（GPU 回读不跨线程），纯 CPU 识别下线程池。
    /// 状态提示由调用方走信息浮窗（此处只 log）。
    /// </summary>
    private async Task<OcrCopyResult> OcrCopyRegionAsync(CanvasRenderTarget? sdrCrop)
    {
        if (sdrCrop is null)
        {
            return OcrCopyResult.Failed;
        }
        try
        {
            var size = sdrCrop.SizeInPixels;
            byte[] pixels = sdrCrop.GetPixelBytes();
            var lines = await Task.Run(() =>
                OcrHelper.RecognizeAsync(pixels, (int)size.Width, (int)size.Height, 1.0)
            );
            if (lines is null)
            {
                _logger.LogWarning("Region OCR copy: no engine available");
                return OcrCopyResult.NoEngine;
            }
            if (lines.Count == 0)
            {
                _logger.LogInformation("Region OCR copy: no text found");
                return OcrCopyResult.NoText;
            }
            string text = string.Join(Environment.NewLine, lines.Select(l => l.Text));
            ClipboardHelper.SetText(text);
            _logger.LogInformation("Region OCR copy: {Count} lines copied", lines.Count);
            return OcrCopyResult.Copied;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Region OCR copy failed");
            return OcrCopyResult.Failed;
        }
    }

    private async void CaptureRegionInternal(
        bool copyOnly = false,
        bool ocrCopy = false,
        TaskCompletionSource<(nint Monitor, RectInt32 Rect)?>? selectResult = null
    )
    {
        if (Interlocked.CompareExchange(ref _isCapturing, 1, 0) != 0)
        {
            selectResult?.TrySetResult(null);
            return;
        }
        bool guardReleased = false;
        _logger.LogInformation(
            copyOnly ? "Region copy-only triggered" : "Region capture triggered"
        );
        CanvasRenderTarget composite = null;
        CanvasRenderTarget cropped = null;
        CanvasRenderTarget sdrCrop = null; // 覆盖层裁出的 SDR 选区（剪贴板用）
        nint fgHwnd = 0; // try 内赋值，catch 里 CaptureError 要用
        bool captureStarted = false;
        try
        {
            // 虚拟屏幕边界（物理像素）
            int vx = User32.GetSystemMetrics((User32.SystemMetric)76);
            int vy = User32.GetSystemMetrics((User32.SystemMetric)77);
            int vw = User32.GetSystemMetrics((User32.SystemMetric)78);
            int vh = User32.GetSystemMetrics((User32.SystemMetric)79);
            if (vw <= 0 || vh <= 0)
                return;

            // 枚举所有显示器（for 循环，不用 foreach 避免 CsWinRT 枚举器 bug）
            var displays = DisplayArea.FindAll();
            _logger.LogInformation("Region capture: {count} displays found", displays.Count);
            if (displays.Count == 0)
                return;

            // 逐显示器记录 HDR 标志：float composite 里 SDR 屏白=1.0、HDR 屏白=SdrWhiteLevel/80，语义不同
            bool anyHDR = false;
            var isHdrDisplay = new bool[displays.Count];
            for (int i = 0; i < displays.Count; i++)
            {
                using var di = DisplayInformation.CreateForDisplayId(displays[i].DisplayId);
                if (
                    di.GetAdvancedColorInfo().CurrentAdvancedColorKind
                    is DisplayAdvancedColorKind.HighDynamicRange
                )
                {
                    isHdrDisplay[i] = true;
                    anyHDR = true;
                }
            }
            var pixelFormat = anyHDR
                ? DirectXPixelFormat.R16G16B16A16Float
                : DirectXPixelFormat.R8G8B8A8UIntNormalized;

            // SDR 白电平（HDR 屏的 SdrWhiteLevelInNits）：SDR 屏帧提亮 + 下游覆盖层/保存 tonemap 共用
            float sdrWhiteLevel = anyHDR ? AppConfig.GetSdrWhiteLevelFromDisplays(displays) : 80;

            // 并行捕获所有显示器（同时启动所有 GraphicsCaptureSession，等全部帧到达）
            var device = CanvasDevice.GetSharedDevice();
            var captureTasks = new Task<(
                int ox,
                int oy,
                CanvasBitmap bmp,
                bool isHDR,
                Direct3D11CaptureFrame frame
            )>[displays.Count];
            for (int i = 0; i < displays.Count; i++)
            {
                var d = displays[i];
                // 物理像素同量纲相减（OuterBounds 与 SM_*VIRTUALSCREEN 均为物理 px），
                // composite 与屏幕物理像素 1:1，各屏原生帧按此摆放
                var bounds = d.OuterBounds;
                int ox = bounds.X - vx;
                int oy = bounds.Y - vy;
                bool isHDR = isHdrDisplay[i];
                captureTasks[i] = Task.Run(async () =>
                {
                    // frame 不 using：CreateFromDirect3D11Surface 包同一块 D3D 纹理（非深拷贝），
                    // frame 提前 Dispose 会让 bmp 持有的 surface 引用计数不清零。frame 延迟到 bmp Dispose 后释放。
                    var frame = await ScreenCaptureHelper.CaptureMonitorAsync(
                        (nint)d.DisplayId.Value,
                        pixelFormat
                    );
                    var bmp = CanvasBitmap.CreateFromDirect3D11Surface(device, frame.Surface, 96);
                    return (ox, oy, bmp, isHDR, frame);
                });
            }
            (int ox, int oy, CanvasBitmap bmp, bool isHDR, Direct3D11CaptureFrame frame)[] results;
            try
            {
                results = await Task.WhenAll(captureTasks);
            }
            catch
            {
                // 任一屏失败（超时/无法创建 capture item）：回收其余已成功屏的 bmp+frame（显存无 GC 压力，不释放会持续累积）
                foreach (var t in captureTasks)
                {
                    if (t.Status == TaskStatus.RanToCompletion)
                    {
                        t.Result.bmp.Dispose();
                        t.Result.frame.Dispose();
                    }
                }
                throw;
            }

            // 合成到虚拟屏幕大小的 CanvasRenderTarget
            // float 路径下 SDR 屏白=1.0(80nits)、HDR 屏白=SdrWhiteLevel/80；SDR 屏帧先 ×(SdrWhiteLevel/80) 提亮，让 composite 统一为 scene-referred，下游才能共用同一个 sdrWhiteLevel
            composite = new CanvasRenderTarget(
                device,
                vw,
                vh,
                96,
                pixelFormat,
                CanvasAlphaMode.Premultiplied
            );
            for (int i = 0; i < results.Length; i++)
            {
                var r = results[i];
                using (var ds = composite.CreateDrawingSession())
                {
                    if (anyHDR && !r.isHDR && sdrWhiteLevel != 80)
                    {
                        var wle = new WhiteLevelAdjustmentEffect
                        {
                            Source = r.bmp,
                            InputWhiteLevel = sdrWhiteLevel,
                            OutputWhiteLevel = 80,
                            BufferPrecision = CanvasBufferPrecision.Precision16Float,
                        };
                        ds.DrawImage(wle, r.ox, r.oy);
                    }
                    else
                    {
                        ds.DrawImage(r.bmp, r.ox, r.oy);
                    }
                }
                r.bmp.Dispose();
                r.frame.Dispose();
            }

            fgHwnd = (nint)User32.GetForegroundWindow();

            _logger.LogInformation("Region capture: showing overlay window");
            // 弹覆盖层，等用户选区（用户真关过窗口则重建：单例只对活窗口有意义）
            if (_regionWindow is null || _regionWindow.IsDestroyed)
            {
                _regionWindow = new RegionCaptureWindow();
            }
            _regionWindow.SetCapture(composite, sdrWhiteLevel, vw, vh);

            bool confirmed = await _regionWindow.Completion.Task;

            if (
                !confirmed
                || _regionWindow.SelectionRect.Width < 2
                || _regionWindow.SelectionRect.Height < 2
            )
            {
                return; // 取消
            }

            // 覆盖层隐藏时已从 _displayBitmap（tonemap 好的 SDR）裁出选区
            sdrCrop = _regionWindow.SdrCrop;

            if (selectResult is not null)
            {
                // 只选区：物理选区在 composite 上 = 相对虚拟屏原点，+vx/vy 转虚拟桌面绝对坐标；
                // 显示器取选区中心那块，选区与显示器边界求交后转显示器相对坐标返回
                var selRect = _regionWindow.GetPhysicalSourceRect();
                int ax = (int)selRect.X + vx;
                int ay = (int)selRect.Y + vy;
                int aw = (int)selRect.Width;
                int ah = (int)selRect.Height;
                var centerPt = new POINT { x = ax + aw / 2, y = ay + ah / 2 };
                var selMon = User32.MonitorFromPoint(
                    centerPt,
                    User32.MonitorFlags.MONITOR_DEFAULTTONEAREST
                );
                User32.MONITORINFOEX selMonInfo = new()
                {
                    cbSize = (uint)Marshal.SizeOf<User32.MONITORINFOEX>(),
                };
                User32.GetMonitorInfo(selMon, ref selMonInfo);
                var rcMon = selMonInfo.rcMonitor;
                int ix = Math.Max(ax, rcMon.left);
                int iy = Math.Max(ay, rcMon.top);
                int ir = Math.Min(ax + aw, rcMon.right);
                int ib = Math.Min(ay + ah, rcMon.bottom);
                selectResult.TrySetResult(
                    ir - ix >= 2 && ib - iy >= 2
                        ? (
                            selMon.DangerousGetHandle(),
                            new RectInt32(
                                ix - rcMon.left,
                                iy - rcMon.top,
                                ir - ix,
                                ib - iy
                            )
                        )
                        : null
                );
                return;
            }

            if (copyOnly || ocrCopy)
            {
                OcrCopyResult ocrResult = OcrCopyResult.Copied;
                if (ocrCopy)
                {
                    ocrResult = await OcrCopyRegionAsync(sdrCrop);
                }
                else
                {
                    // 仅复制：不存文件、无视"自动复制"开关
                    await CopyCaptureToClipboardAsync(sdrCrop, force: true);
                }
                var mon = User32.MonitorFromWindow(
                    fgHwnd,
                    User32.MonitorFlags.MONITOR_DEFAULTTONEAREST
                );
                var dispId = new Microsoft.UI.DisplayId((ulong)mon.DangerousGetHandle());
                if (ShouldShowInfoWindow())
                {
                    _infoWindow ??= new ScreenCaptureInfoWindow();
                    if (ocrCopy)
                    {
                        // 状态全部走信息浮窗（热键触发时主窗口可能不可见）
                        switch (ocrResult)
                        {
                            case OcrCopyResult.NoEngine:
                                // 成因二义（oneocr 文件未获取 或 系统无 OCR 语言包），
                                // 两条出路都指：热键场景弹不了配置对话框，文案兼容引导
                                _infoWindow.CaptureError(
                                    fgHwnd,
                                    captureStarted: true,
                                    errorText: Lang.Ocr_EngineUnavailable
                                );
                                break;
                            case OcrCopyResult.Failed:
                                _infoWindow.CaptureError(
                                    fgHwnd,
                                    captureStarted: true,
                                    errorText: Lang.Ocr_Failed
                                );
                                break;
                            default:
                                // 成功 / 未识别到文字都显示选区图：主文案区分，
                                // 空结果走中性态（图标黄、右侧"未复制"）
                                _infoWindow.CaptureCopySuccess(
                                    dispId,
                                    sdrCrop,
                                    statusText: ocrResult is OcrCopyResult.NoText
                                        ? Lang.Ocr_NoneFound
                                        : Lang.Ocr_CopiedText,
                                    noCopy: ocrResult is OcrCopyResult.NoText
                                );
                                break;
                        }
                    }
                    else
                    {
                        _infoWindow.CaptureCopySuccess(
                            dispId,
                            sdrCrop,
                            canOpenClipboardImage: true
                        );
                    }
                }
                _logger.LogInformation(ocrCopy ? "Region OCR copy done" : "Region copy-only done");
                return;
            }

            // 裁剪 HDR 选区用于保存（用窗口提供的物理像素坐标）
            var srcRect = _regionWindow.GetPhysicalSourceRect();
            int cx = (int)srcRect.X;
            int cy = (int)srcRect.Y;
            int cw = (int)srcRect.Width;
            int ch = (int)srcRect.Height;
            cropped = new CanvasRenderTarget(
                device,
                cw,
                ch,
                96,
                pixelFormat,
                CanvasAlphaMode.Premultiplied
            );
            using (var ds = cropped.CreateDrawingSession())
            {
                ds.DrawImage(composite, 0, 0, new Windows.Foundation.Rect(cx, cy, cw, ch));
            }

            // ===== 走保存管线 =====
            DateTimeOffset frameTime = DateTimeOffset.Now;
            bool hdr = cropped.Format is DirectXPixelFormat.R16G16B16A16Float;
            float maxCLL = -1;
            float maxFALL = -1;
            if (hdr)
            {
                (maxCLL, maxFALL) = GetContentLightLevels(cropped);
            }

            string processName = GetProcessNameFromWindowHandle(fgHwnd);
            string processExeName = GetProcessExeNameFromWindowHandle(fgHwnd);
            string windowTitle = "";
            try
            {
                int len = User32.GetWindowTextLength(fgHwnd);
                if (len > 0)
                {
                    var sb = new System.Text.StringBuilder(len + 1);
                    User32.GetWindowText(fgHwnd, sb, len + 1);
                    windowTitle = sb.ToString();
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed to get foreground window title");
            }
            var fgMonitor = User32.MonitorFromWindow(
                fgHwnd,
                User32.MonitorFlags.MONITOR_DEFAULTTONEAREST
            );
            Microsoft.UI.DisplayId regionDisplayId = new((ulong)fgMonitor.DangerousGetHandle());
            using DisplayInformation regionDisplayInfo = DisplayInformation.CreateForDisplayId(
                regionDisplayId
            );

            if (ShouldShowInfoWindow())
            {
                _infoWindow ??= new ScreenCaptureInfoWindow();
                _infoWindow.CaptureStart(regionDisplayId, cropped, maxCLL);
            }
            captureStarted = true;

            // 守卫只挡"抓帧+选区"；编码慢且已由 _encodeSlim 单独串行，这里放守卫让下一次按下能立刻进
            Interlocked.Exchange(ref _isCapturing, 0);
            guardReleased = true;

            // 选好后并行：保存（完整 HDR，不内嵌剪贴板）+ 直接从覆盖层裁好的 SDR 选区复制
            await Task.WhenAll(
                SaveCaptureAsync(
                    cropped,
                    processName,
                    processExeName,
                    windowTitle,
                    frameTime,
                    regionDisplayInfo,
                    maxCLL,
                    maxFALL,
                    sdrWhiteLevel,
                    regionDisplayId,
                    true,
                    copyToClipboard: false
                ),
                CopyCaptureToClipboardAsync(sdrCrop)
            );
            _logger.LogInformation("Region screenshot saved");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Region capture failed");
            // 对齐全屏路径：不补 CaptureError 的话计数永差一，信息窗这个会话不再自动隐藏（卡「处理中」）
            if (ShouldShowInfoWindow())
            {
                _infoWindow ??= new ScreenCaptureInfoWindow();
                _infoWindow.CaptureError(fgHwnd, captureStarted);
            }
        }
        finally
        {
            cropped?.Dispose();
            sdrCrop?.Dispose();
            composite?.Dispose();
            selectResult?.TrySetResult(null);
            if (!guardReleased)
            {
                Interlocked.Exchange(ref _isCapturing, 0);
            }
        }
    }

    // ==================== 共用保存管线 ====================

    private async Task SaveCaptureAsync(
        CanvasBitmap bitmap,
        string processName,
        string processExeName,
        string windowTitle,
        DateTimeOffset frameTime,
        DisplayInformation displayInfo,
        float maxCLL,
        float maxFALL,
        float sdrWhiteLevel,
        Microsoft.UI.DisplayId displayId,
        bool isRegion = false,
        bool copyToClipboard = true
    )
    {
        bool hdr = bitmap.Format is DirectXPixelFormat.R16G16B16A16Float;

        // 内容级判定（第二级；格式已由显示器模式在捕获前定死）：HDR 显示器上 SDR 内容也是 float 帧
        // （值域 ≤ SDRWhiteLevel），MaxCLL 超过 SDRWhiteLevel 才是真 HDR；+5 容差防边界抖动
        bool contentIsHDR = hdr && maxCLL > sdrWhiteLevel + 5;
        bool deleteHDR = hdr && AppConfig.DeleteHDRIfSDRContent && !contentIsHDR;
        bool autoConvertSDR = hdr && AppConfig.AutoSaveUltraHDRJpeg && !deleteHDR;
        bool outputIsHDR = hdr && !deleteHDR; // 主文件是否走 HDR 编码

        int quality = AppConfig.ScreenCaptureEncodeQuality switch
        {
            0 => 80,
            1 => 90,
            2 => 100,
            _ => 90,
        };
        float distance = AppConfig.ScreenCaptureEncodeQuality switch
        {
            0 => 2,
            1 => 1,
            2 => 0,
            _ => 1,
        };

        byte[] xmpData = BuildXMPMetadata(frameTime);

        // colorPrimaries / writeColorProfile：HDR 强制 BT2020；deleteHDR 强制 BT709 不写 ICC（tonemap 后即 sRGB）；SDR 看色彩管理开关
        ColorPrimaries colorPrimaries;
        bool writeColorProfile;
        if (outputIsHDR)
        {
            colorPrimaries = ColorPrimaries.BT2020;
            writeColorProfile = true;
        }
        else if (deleteHDR || !AppConfig.EnableScreenshotColorManagement)
        {
            colorPrimaries = ColorPrimaries.BT709;
            writeColorProfile = false;
        }
        else
        {
            colorPrimaries = await GetColorPrimariesFromDisplayInformationAsync(displayInfo);
            writeColorProfile = true;
        }

        string screenshotFolder = ResolveOutputFolder(
            processName,
            processExeName,
            windowTitle,
            frameTime,
            bitmap.SizeInPixels.Width,
            bitmap.SizeInPixels.Height
        );

        // 扩展名：HDR 输出走 HDR 格式；SDR（含 deleteHDR）走 SDR 格式
        string extension = outputIsHDR
            ? (
                AppConfig.ScreenCaptureHDRFormat switch
                {
                    1 => "jxl",
                    2 => "png",
                    _ => "avif",
                }
            )
            : (
                AppConfig.ScreenCaptureSDRFormat switch
                {
                    1 => "avif",
                    2 => "jxl",
                    _ => "png",
                }
            );

        string filePath = Path.Combine(
            screenshotFolder,
            $"{BuildFileName(processName, processExeName, windowTitle, frameTime, bitmap.SizeInPixels.Width, bitmap.SizeInPixels.Height, isRegion ? AppConfig.RegionScreenshotFileNamePattern : null)}.{extension}"
        );
        // 重名不覆盖：追加 _2、_3 ...（autoConvertSDR 的 jpg 跟随主文件名 ChangeExtension，自动同序唯一）
        filePath = EnsureUniquePath(filePath);

        // 主文件编码：deleteHDR 走 tonemap→SDR（BT709，不写 ICC）；其余按 colorPrimaries 直存 bitmap
        using MemoryStream ms = new();
        await _encodeSlim.WaitAsync();
        try
        {
            if (deleteHDR)
            {
                using CanvasRenderTarget sdrBitmap = TonemapToSdr(bitmap, sdrWhiteLevel);
                if (extension is "png")
                    await ImageSaver.SaveAsPngAsync(
                        sdrBitmap,
                        ms,
                        ColorPrimaries.BT709,
                        xmpData,
                        false
                    );
                else if (extension is "avif")
                    await ImageSaver.SaveAsAvifAsync(
                        sdrBitmap,
                        ms,
                        ColorPrimaries.BT709,
                        quality,
                        xmpData,
                        false
                    );
                else
                    await ImageSaver.SaveAsJxlAsync(
                        sdrBitmap,
                        ms,
                        ColorPrimaries.BT709,
                        distance,
                        xmpData,
                        false
                    );
            }
            else if (extension is "png")
            {
                await ImageSaver.SaveAsPngAsync(
                    bitmap,
                    ms,
                    colorPrimaries,
                    xmpData,
                    writeColorProfile,
                    maxCLL,
                    maxFALL
                );
            }
            else if (extension is "avif")
            {
                await ImageSaver.SaveAsAvifAsync(
                    bitmap,
                    ms,
                    colorPrimaries,
                    quality,
                    xmpData,
                    writeColorProfile,
                    maxCLL,
                    maxFALL
                );
            }
            else if (extension is "jxl")
            {
                await ImageSaver.SaveAsJxlAsync(
                    bitmap,
                    ms,
                    colorPrimaries,
                    distance,
                    xmpData,
                    writeColorProfile
                );
            }
            else
            {
                throw new NotSupportedException($"Unsupported image format: {extension}");
            }
        }
        finally
        {
            _encodeSlim.Release();
        }

        using (var fs = File.Create(filePath))
        {
            ms.Seek(0, SeekOrigin.Begin);
            await ms.CopyToAsync(fs);
        }

        // autoConvertSDR：主文件 HDR 之外额外产 Ultra HDR JPEG（SDR 基图 + HDR gain map）
        string? sdrPath = null;
        if (autoConvertSDR)
        {
            sdrPath = Path.ChangeExtension(filePath, ".jpg");
            using var ms2 = new MemoryStream();
            await ImageSaver.SaveAsUhdrAsync(bitmap, ms2, maxCLL, sdrWhiteLevel);
            ms2.Position = 0;
            using var fs2 = File.Create(sdrPath);
            await ms2.CopyToAsync(fs2);
        }

        string finalFile = filePath;

        if (copyToClipboard && AppConfig.AutoCopyScreenshotToClipboard)
        {
            // 全屏截图：CF_HDROP 放文件。autoConvertSDR 放 Ultra HDR jpg，否则主文件
            string clipFile = autoConvertSDR ? sdrPath! : finalFile;
            ClipboardHelper.SetFiles(clipFile);
        }

        if (ShouldShowInfoWindow())
            _infoWindow?.CaptureSuccess(displayId, bitmap, finalFile, maxCLL);
    }

    /// <summary>
    /// 输出目录解析：截图目录（默认 用户目录\Screenshots）+ 可选子文件夹模板展开 + 建目录。
    /// 截图保存与录屏输出共用。
    /// </summary>
    internal static string ResolveOutputFolder(
        string processName,
        string processExeName,
        string windowTitle,
        DateTimeOffset time,
        uint width,
        uint height
    )
    {
        string? targetFolder = AppConfig.ScreenshotFolder;
        if (string.IsNullOrWhiteSpace(targetFolder))
        {
            targetFolder = Path.Join(AppConfig.UserDataFolder, "Screenshots");
        }
        string screenshotFolder = Path.GetFullPath(targetFolder);
        // 按文件夹分类截图：模板展开为子文件夹名（BuildFileName 自带非法字符清洗），建在截图目录下
        if (AppConfig.ScreenshotSubfolderEnabled)
        {
            string subfolder = BuildFileName(
                processName,
                processExeName,
                windowTitle,
                time,
                width,
                height,
                AppConfig.ScreenshotSubfolderPattern
            );
            if (!string.IsNullOrWhiteSpace(subfolder))
            {
                screenshotFolder = Path.Combine(screenshotFolder, subfolder);
            }
        }
        Directory.CreateDirectory(screenshotFolder);
        return screenshotFolder;
    }

    /// <summary>
    /// HDR（R16G16B16A16Float scRGB）→ SDR（R8G8B8A8）色调映射。
    /// WhiteLevelAdjustment(80→sdrWhiteLevel) + SrgbGamma(OETF)，与覆盖层显示用 tonemap 同逻辑。
    /// 批量转换 HDR→SDR 复用同一条线（防两套实现各改各的）。
    /// </summary>
    public static CanvasRenderTarget TonemapToSdr(CanvasBitmap hdrBitmap, float sdrWhiteLevel)
    {
        var device = CanvasDevice.GetSharedDevice();
        int w = (int)hdrBitmap.SizeInPixels.Width;
        int h = (int)hdrBitmap.SizeInPixels.Height;
        var sdr = new CanvasRenderTarget(
            device,
            w,
            h,
            96,
            DirectXPixelFormat.R8G8B8A8UIntNormalized,
            CanvasAlphaMode.Premultiplied
        );
        using (var ds = sdr.CreateDrawingSession())
        {
            var wle = new WhiteLevelAdjustmentEffect
            {
                Source = hdrBitmap,
                InputWhiteLevel = 80,
                OutputWhiteLevel = sdrWhiteLevel,
                BufferPrecision = CanvasBufferPrecision.Precision16Float,
            };
            var gamma = new SrgbGammaEffect
            {
                Source = wle,
                GammaMode = SrgbGammaMode.OETF,
                BufferPrecision = CanvasBufferPrecision.Precision16Float,
            };
            ds.DrawImage(gamma);
        }
        return sdr;
    }

    /// <summary>
    /// 直接从内存 SDR 位图复制到剪贴板（Win32 CF_DIB，不读文件、不经 WinRT DataPackage）。
    /// 输入需已是 SDR（区域截图用覆盖层裁好的 SdrCrop）。与保存流程平级、独立，可复用。
    /// 返回是否写入成功（跳过开关/位图为空/剪贴板占用均返回 false）。
    /// </summary>
    public static async Task<bool> CopyCaptureToClipboardAsync(
        CanvasBitmap? sdrBitmap,
        bool force = false
    )
    {
        if (sdrBitmap is null)
            return false;
        var log = AppConfig.GetLogger<ScreenCaptureService>();
        if (!force && !AppConfig.AutoCopyScreenshotToClipboard)
        {
            log.LogInformation("CopyCaptureToClipboardAsync: skipped (disabled)");
            return false;
        }
        bool ok = false;
        await Task.Run(() =>
        {
            try
            {
                // CF_DIB 要 BGRA；非 B8G8R8A8 的 SDR（如 R8G8B8A8）拷贝转换，不做 tonemap
                CanvasBitmap src = sdrBitmap;
                CanvasRenderTarget? converted = null;
                if (src.Format != DirectXPixelFormat.B8G8R8A8UIntNormalized)
                {
                    converted = ConvertToBgra(src);
                    src = converted;
                }
                try
                {
                    int w = (int)src.SizeInPixels.Width;
                    int h = (int)src.SizeInPixels.Height;
                    byte[] pixels = src.GetPixelBytes(); // BGRA top-down
                    log.LogInformation(
                        "CopyCaptureToClipboardAsync: DIB {W}x{H}, {Len} bytes",
                        w,
                        h,
                        pixels.Length
                    );
                    ok = ClipboardHelper.SetBitmapDib(w, h, pixels);
                    if (ok)
                    {
                        log.LogInformation("CopyCaptureToClipboardAsync: SetClipboardData done");
                    }
                    else
                    {
                        log.LogWarning(
                            "CopyCaptureToClipboardAsync: SetBitmapDib failed (clipboard busy)"
                        );
                    }
                }
                finally
                {
                    converted?.Dispose();
                }
            }
            catch (Exception ex)
            {
                log.LogError(ex, "Copy capture to clipboard failed");
            }
        });
        return ok;
    }

    /// <summary>
    /// SDR 位图 → B8G8R8A8（仅通道顺序转换，无 tonemap）
    /// </summary>
    private static CanvasRenderTarget ConvertToBgra(CanvasBitmap src)
    {
        uint w = src.SizeInPixels.Width;
        uint h = src.SizeInPixels.Height;
        var device = CanvasDevice.GetSharedDevice();
        var rt = new CanvasRenderTarget(
            device,
            w,
            h,
            96,
            DirectXPixelFormat.B8G8R8A8UIntNormalized,
            CanvasAlphaMode.Premultiplied
        );
        using (var ds = rt.CreateDrawingSession())
        {
            ds.DrawImage(src);
        }
        return rt;
    }

    internal static string GetProcessNameFromWindowHandle(nint hwnd)
    {
        try
        {
            User32.GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid != 0)
            {
                return Process.GetProcessById((int)pid).ProcessName;
            }
        }
        catch { }
        return "capture";
    }

    /// <summary>
    /// 进程可执行文件名（带扩展名，如 Game.exe）；取不到则回退到不含扩展名的进程名
    /// </summary>
    internal static string GetProcessExeNameFromWindowHandle(nint hwnd)
    {
        try
        {
            User32.GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid != 0)
            {
                using var proc = Process.GetProcessById((int)pid);
                string name = proc.ProcessName;
                try
                {
                    var fileName = proc.MainModule?.FileName;
                    if (!string.IsNullOrWhiteSpace(fileName))
                    {
                        name = Path.GetFileName(fileName);
                    }
                }
                catch { }
                return name;
            }
        }
        catch { }
        return "capture";
    }

    /// <summary>
    /// 重名不覆盖：filePath 已存在时追加 _2、_3 ... 直到唯一。
    /// </summary>
    internal static string EnsureUniquePath(string filePath)
    {
        if (!File.Exists(filePath))
            return filePath;
        string dir = Path.GetDirectoryName(filePath)!;
        string name = Path.GetFileNameWithoutExtension(filePath);
        string ext = Path.GetExtension(filePath);
        for (int i = 2; ; i++)
        {
            string candidate = Path.Combine(dir, $"{name}_{i}{ext}");
            if (!File.Exists(candidate))
                return candidate;
        }
    }

    public static string BuildFileName(
        string processName,
        string processPath,
        string title,
        DateTimeOffset time,
        uint width,
        uint height,
        string? pattern = null
    )
    {
        pattern ??= AppConfig.ScreenshotFileNamePattern;
        if (string.IsNullOrWhiteSpace(pattern))
        {
            pattern = "{process}_{time}";
        }
        // 窗口标题：去首尾空白 + 按设置截断（非法字符由后续 sanitize 统一替换为 _）
        title = title.Trim();
        int maxLen = AppConfig.ScreenshotFileNameTitleMaxLength;
        if (maxLen > 0 && title.Length > maxLen)
        {
            title = title[..maxLen];
        }
        var name = pattern
            .Replace("{process}", processName)
            .Replace("{processPath}", processPath)
            .Replace("{title}", title)
            .Replace("{timestamp}", time.ToUnixTimeSeconds().ToString())
            .Replace("{width}", width.ToString())
            .Replace("{height}", height.ToString())
            .Replace("{time}", time.ToString("yyyyMMdd_HHmmssff"))
            .Replace("{date}", time.ToString("yyyyMMdd"))
            .Replace("{year}", time.ToString("yyyy"))
            .Replace("{month}", time.ToString("MM"))
            .Replace("{day}", time.ToString("dd"))
            .Replace("{hour}", time.ToString("HH"))
            .Replace("{minute}", time.ToString("mm"))
            .Replace("{second}", time.ToString("ss"));
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(name.Length);
        foreach (char c in name)
        {
            sb.Append(Array.IndexOf(invalid, c) >= 0 ? '_' : c);
        }
        return sb.ToString();
    }

    public static async Task<ColorPrimaries> GetColorPrimariesFromDisplayInformationAsync(
        DisplayInformation displayInfo
    )
    {
        try
        {
            DisplayAdvancedColorInfo colorInfo = displayInfo.GetAdvancedColorInfo();
            if (
                colorInfo.CurrentAdvancedColorKind
                is DisplayAdvancedColorKind.HighDynamicRange
                    or DisplayAdvancedColorKind.WideColorGamut
            )
            {
                return ColorPrimaries.BT709;
            }
            var iccStream = await displayInfo.GetColorProfileAsync();
            if (iccStream is null)
            {
                return new ColorPrimaries
                {
                    Red = new Vector2((float)colorInfo.RedPrimary.X, (float)colorInfo.RedPrimary.Y),
                    Green = new Vector2(
                        (float)colorInfo.GreenPrimary.X,
                        (float)colorInfo.GreenPrimary.Y
                    ),
                    Blue = new Vector2(
                        (float)colorInfo.BluePrimary.X,
                        (float)colorInfo.BluePrimary.Y
                    ),
                    White = new Vector2(
                        (float)colorInfo.WhitePoint.X,
                        (float)colorInfo.WhitePoint.Y
                    ),
                };
            }
            else
            {
                byte[] iccData = new byte[iccStream.Size];
                await iccStream.AsStream().ReadExactlyAsync(iccData).ConfigureAwait(false);
                return ICCHelper.GetColorPrimariesFromIccData(iccData);
            }
        }
        catch
        {
            return ColorPrimaries.BT709;
        }
    }

    /// <summary>
    /// 探测主显示器能否正确解析色彩 primaries（色彩管理开关启用前校验，避免畸形数据喂给 lcms2 崩溃）。
    /// </summary>
    public static async Task<bool> CanEnableColorManagementAsync()
    {
        try
        {
            var mon = User32.MonitorFromWindow(
                IntPtr.Zero,
                User32.MonitorFlags.MONITOR_DEFAULTTOPRIMARY
            );
            using var di = DisplayInformation.CreateForDisplayId(
                new((ulong)mon.DangerousGetHandle())
            );
            var p = await GetColorPrimariesFromDisplayInformationAsync(di);
            return ArePrimariesValid(p);
        }
        catch
        {
            return false;
        }
    }

    private static bool ArePrimariesValid(ColorPrimaries p)
    {
        return Valid(p.Red) && Valid(p.Green) && Valid(p.Blue) && Valid(p.White);
        static bool Valid(Vector2 v) =>
            float.IsFinite(v.X)
            && float.IsFinite(v.Y)
            && v.X > 0f
            && v.X < 1f
            && v.Y > 0f
            && v.Y < 1f;
    }

    public static byte[] BuildXMPMetadata(DateTimeOffset time)
    {
        string value = $"""
            <x:xmpmeta xmlns:x="adobe:ns:meta/"><rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#"><rdf:Description xmlns:xmp="http://ns.adobe.com/xap/1.0/"><xmp:CreatorTool>Starshot</xmp:CreatorTool><xmp:CreateDate>{time:yyyy-MM-ddTHH:mm:sszzz}</xmp:CreateDate></rdf:Description></rdf:RDF></x:xmpmeta>
            """;
        return Encoding.UTF8.GetBytes(value);
    }

    /// <summary>
    /// clli 内容亮度双值：MaxCLL（内容最大亮度）+ MaxFALL（内容平均亮度）。
    /// GPU 缩放 + 亮度直方图（500 bins）一次读回，两个值都是直方图的 CPU 归约——零额外管线开销。
    /// </summary>
    public static (float MaxCLL, float MaxFALL) GetContentLightLevels(CanvasBitmap canvasBitmap)
    {
        float pixelScale = MathF.Min(
            0.5f,
            2048f / MathF.Max(canvasBitmap.SizeInPixels.Width, canvasBitmap.SizeInPixels.Height)
        );
        using var scaleEfect = new ScaleEffect
        {
            Source = canvasBitmap,
            Scale = new Vector2(pixelScale, pixelScale),
            BufferPrecision = CanvasBufferPrecision.Precision16Float,
        };
        using var colorEffect = new ColorMatrixEffect
        {
            Source = scaleEfect,
            ColorMatrix = new Matrix5x4(
                0.2126f / 125,
                0,
                0,
                0,
                0.7152f / 125,
                0,
                0,
                0,
                0.0722f / 125,
                0,
                0,
                0,
                0,
                0,
                0,
                1,
                0,
                0,
                0,
                0
            ),
            BufferPrecision = CanvasBufferPrecision.Precision16Float,
        };
        using var gammaEffect = new GammaTransferEffect
        {
            Source = colorEffect,
            RedExponent = 0.5f,
            GreenDisable = true,
            BlueDisable = true,
            AlphaDisable = true,
            BufferPrecision = CanvasBufferPrecision.Precision16Float,
        };
        using var histogramEffect = new HistogramEffect
        {
            Source = gammaEffect,
            NumBins = 500,
            ChannelSelect = HistogramEffectChannelSelector.R,
            BufferPrecision = CanvasBufferPrecision.Precision16Float,
        };
        using CanvasRenderTarget renderTarget = new(CanvasDevice.GetSharedDevice(), 1, 1, 96);
        using var ds = renderTarget.CreateDrawingSession();
        ds.DrawImage(histogramEffect);
        ds.Dispose();
        float[] histogram = new float[500];
        histogramEffect.GetHistogramOutput(histogram);
        // MaxCLL：累计频率到 0.01% 的最高 bin（滤孤立噪点像素）
        int maxBinIndex = 0;
        float cumulative = 0;
        for (int i = histogram.Length - 1; i >= 0; i--)
        {
            cumulative += histogram[i];
            if (cumulative >= 0.0001f)
            {
                maxBinIndex = i;
                break;
            }
        }
        float maxCLL = MathF.Pow((maxBinIndex + 0.5f) / histogram.Length, 2f) * 10000;
        // MaxFALL：全图像素平均亮度（bin 加权平均；与 gamma² 解码同式）
        double total = 0;
        double weighted = 0;
        for (int i = 0; i < histogram.Length; i++)
        {
            total += histogram[i];
            weighted += histogram[i] * MathF.Pow((i + 0.5f) / histogram.Length, 2f) * 10000;
        }
        float maxFALL = total > 0 ? (float)(weighted / total) : 0;
        return (maxCLL, maxFALL);
    }
}
