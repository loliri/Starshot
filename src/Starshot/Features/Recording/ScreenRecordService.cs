using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Graphics.Display;
using Microsoft.UI.Dispatching;
using Starshot.Features.Screenshot;
using Vanara.PInvoke;
using Windows.Graphics;

namespace Starshot.Features.Recording;

internal class ScreenRecordService
{
    private const int StateIdle = 0;
    private const int StateStarting = 1;
    private const int StateRecording = 2;
    private const int StateStopping = 3;

    private static int _state;

    private static ScreenRecordService? _instance;
    private static ScreenRecordService Instance =>
        _instance ??= AppConfig.GetService<ScreenRecordService>();

    private readonly ILogger<ScreenRecordService> _logger;

    private ScreenRecorder? _recorder;
    private RecordingIndicatorWindow? _indicator;
    private DispatcherQueue? _dispatcherQueue;

    public ScreenRecordService(ILogger<ScreenRecordService> logger)
    {
        _logger = logger;
    }

    public static bool IsRecording => Volatile.Read(ref _state) == StateRecording;

    /// <summary>
    /// 录制状态变化（Idle/Starting/Recording/Stopping 迁移），在 UI 线程引发
    /// </summary>
    public static event Action? StateChanged;

    private static void RaiseStateChanged() => StateChanged?.Invoke();

    public static void ToggleMonitor()
    {
        Instance.ToggleInternal(region: false);
    }

    public static void ToggleRegion()
    {
        Instance.ToggleInternal(region: true);
    }

    /// <summary>
    /// 指示浮窗点击停止用：录制中才有效，其他状态忽略
    /// </summary>
    public static void Stop()
    {
        _ = Instance.StopRecordingInternal();
    }

    private async void ToggleInternal(bool region)
    {
        _dispatcherQueue ??= DispatcherQueue.GetForCurrentThread();
        int state = Volatile.Read(ref _state);
        if (state == StateRecording)
        {
            await StopRecordingInternal();
            return;
        }
        if (state != StateIdle)
        {
            return;
        }
        if (Interlocked.CompareExchange(ref _state, StateStarting, StateIdle) != StateIdle)
        {
            return;
        }
        RaiseStateChanged();
        ScreenRecorder? recorder = null;
        try
        {
            nint hwnd = (nint)User32.GetForegroundWindow();
            string processName = ScreenCaptureService.GetProcessNameFromWindowHandle(hwnd);
            string processExeName = ScreenCaptureService.GetProcessExeNameFromWindowHandle(hwnd);
            string windowTitle = GetWindowTitle(hwnd);

            nint monitor;
            RectInt32? regionRect = null;
            uint outW;
            uint outH;
            if (region)
            {
                var selection = await ScreenCaptureService.SelectRegionAsync();
                if (selection is null)
                {
                    Interlocked.Exchange(ref _state, StateIdle);
                    RaiseStateChanged();
                    return;
                }
                monitor = selection.Value.Monitor;
                regionRect = selection.Value.Rect;
                outW = (uint)selection.Value.Rect.Width;
                outH = (uint)selection.Value.Rect.Height;
            }
            else
            {
                HMONITOR hmon;
                if (
                    (CaptureMonitorSource)AppConfig.ScreenshotCaptureMonitorSource
                    is CaptureMonitorSource.Cursor
                )
                {
                    User32.GetCursorPos(out var pt);
                    hmon = User32.MonitorFromPoint(
                        pt,
                        User32.MonitorFlags.MONITOR_DEFAULTTONEAREST
                    );
                }
                else
                {
                    hmon = User32.MonitorFromWindow(
                        hwnd,
                        User32.MonitorFlags.MONITOR_DEFAULTTONEAREST
                    );
                }
                monitor = hmon.DangerousGetHandle();
                var monInfo = new User32.MONITORINFOEX
                {
                    cbSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf<User32.MONITORINFOEX>(),
                };
                User32.GetMonitorInfo(hmon, ref monInfo);
                outW = (uint)monInfo.rcMonitor.Width;
                outH = (uint)monInfo.rcMonitor.Height;
            }

            bool hdr = false;
            if (!ScreenCaptureHelper.IsWin10)
            {
                using var displayInfo = DisplayInformation.CreateForDisplayId(
                    new Microsoft.UI.DisplayId((ulong)monitor)
                );
                hdr =
                    displayInfo.GetAdvancedColorInfo().CurrentAdvancedColorKind
                    is DisplayAdvancedColorKind.HighDynamicRange;
            }

            string? ffmpeg = FfmpegLocator.Find(AppConfig.FFmpegPath);
            if (ffmpeg is null)
            {
                ShowError(Lang.Record_FfmpegNotFound, monitor);
                Interlocked.Exchange(ref _state, StateIdle);
                RaiseStateChanged();
                return;
            }
            VideoEncoderKind requested = (VideoEncoderKind)Math.Clamp(
                AppConfig.RecordEncoder,
                0,
                4
            );
            VideoEncoderKind? encoder = await FfmpegLocator.ResolveEncoderAsync(
                ffmpeg,
                requested,
                hdr
            );
            if (encoder is null)
            {
                ShowError(Lang.Record_EncoderUnavailable, monitor);
                Interlocked.Exchange(ref _state, StateIdle);
                RaiseStateChanged();
                return;
            }
            int fps = Math.Clamp(AppConfig.RecordFrameRate, 1, 240);

            DateTimeOffset now = DateTimeOffset.Now;
            string folder = ScreenCaptureService.ResolveOutputFolder(
                processName,
                processExeName,
                windowTitle,
                now,
                outW,
                outH
            );
            string fileName =
                ScreenCaptureService.BuildFileName(
                    processName,
                    processExeName,
                    windowTitle,
                    now,
                    outW,
                    outH,
                    regionRect is not null ? AppConfig.RegionScreenshotFileNamePattern : null
                ) + ".mp4";
            string filePath = ScreenCaptureService.EnsureUniquePath(
                Path.Combine(folder, fileName)
            );

            var options = new RecordingOptions(
                monitor,
                regionRect,
                hdr,
                fps,
                ffmpeg,
                encoder.Value,
                AppConfig.RecordQuality,
                AppConfig.RecordSystemAudio,
                AppConfig.RecordCursor,
                filePath
            );
            recorder = new ScreenRecorder(options, AppConfig.GetLogger<ScreenRecorder>());
            recorder.Faulted += Recorder_Faulted;
            recorder.Start();
            _recorder = recorder;
            Interlocked.Exchange(ref _state, StateRecording);
            RaiseStateChanged();
            if (ScreenCaptureService.ShouldShowInfoWindow())
            {
                _indicator ??= new RecordingIndicatorWindow();
                _indicator.ShowRecording(monitor, recorder, hdr, fps);
            }
            _logger.LogInformation(
                "Recording started: {File} ({W}x{H}@{Fps}fps, {Encoder}, HDR={Hdr}, region={Region})",
                filePath,
                outW,
                outH,
                fps,
                encoder.Value,
                hdr,
                regionRect
            );
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to start recording");
            if (recorder is not null)
            {
                try
                {
                    await recorder.DisposeAsync();
                }
                catch { }
            }
            ShowError(ex.Message, 0);
            Interlocked.Exchange(ref _state, StateIdle);
            RaiseStateChanged();
        }
    }

    private void Recorder_Faulted(Exception ex)
    {
        var queue = _dispatcherQueue;
        if (queue is null || queue.HasThreadAccess)
        {
            _ = StopRecordingInternal();
        }
        else
        {
            queue.TryEnqueue(() => _ = StopRecordingInternal());
        }
    }

    private async Task StopRecordingInternal()
    {
        ScreenRecorder? recorder = _recorder;
        if (
            Interlocked.CompareExchange(ref _state, StateStopping, StateRecording)
                != StateRecording
            || recorder is null
        )
        {
            return;
        }
        RaiseStateChanged();
        _recorder = null;
        _indicator?.ShowSaving();
        RecordingResult? result = null;
        try
        {
            result = await recorder.StopAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to stop recording");
        }
        finally
        {
            try
            {
                await recorder.DisposeAsync();
            }
            catch { }
            Interlocked.Exchange(ref _state, StateIdle);
            RaiseStateChanged();
        }
        if (result is null)
        {
            _indicator?.ShowError(Lang.Record_Failed);
        }
        else if (result.Success)
        {
            _logger.LogInformation(
                "Recording saved: {File} ({Duration}, {W}x{H})",
                result.File,
                result.Duration,
                result.Width,
                result.Height
            );
            _indicator?.ShowSaved(result.File);
        }
        else
        {
            _logger.LogError("Recording failed: {Error}", result.Error);
            _indicator?.ShowError(result.Error ?? Lang.Record_Failed);
        }
    }

    private void ShowError(string message, nint monitor)
    {
        if (!ScreenCaptureService.ShouldShowInfoWindow())
        {
            return;
        }
        _indicator ??= new RecordingIndicatorWindow();
        _indicator.ShowError(message, monitor);
    }

    private string GetWindowTitle(nint hwnd)
    {
        try
        {
            int len = User32.GetWindowTextLength(hwnd);
            if (len > 0)
            {
                var sb = new StringBuilder(len + 1);
                User32.GetWindowText(hwnd, sb, len + 1);
                return sb.ToString();
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to get window title for hwnd {Hwnd}", hwnd);
        }
        return "";
    }
}
