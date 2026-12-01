using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Graphics.Canvas;
using NAudio.Wave;
using Starshot.Features.Screenshot;
using Windows.Foundation;
using Windows.Graphics;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;

namespace Starshot.Features.Recording;

/// <summary>
/// 屏幕视频录制器：WGC 抓帧 → FrameConverter 转成原始帧 → 管道喂给外部 ffmpeg 编码。
/// 帧按到达时间戳（wallclock）由 ffmpeg 自己补帧对齐时长，本类不重复写帧保持 A/V 同步。
/// 不依赖 AppConfig / XAML / Lang，可在控制台 harness 中直接驱动。
/// </summary>
internal sealed partial class ScreenRecorder : IAsyncDisposable
{
    private readonly RecordingOptions _options;
    private readonly ILogger _logger;

    private CanvasDevice? _device;
    private GraphicsCaptureItem? _item;
    private Direct3D11CaptureFramePool? _framePool;
    private GraphicsCaptureSession? _session;
    private FrameConverter? _converter;
    private Direct3D11CaptureFrame? _latest;
    private SizeInt32 _captureSize;
    private int _width;
    private int _height;

    private Process? _ffmpeg;
    private Stream? _stdin;
    private readonly List<string> _stderrTail = new();
    private readonly object _stderrLock = new();

    private Thread? _encoderThread;
    private volatile bool _stopping;
    private bool _started;
    private bool _hasFrame;
    private long _framesConverted;
    private long _framesWritten;
    private Task<RecordingResult>? _stopTask;
    private readonly object _stopLock = new();
    private readonly Stopwatch _elapsed = new();
    private readonly Stopwatch _avClock = new();
    private Exception? _fault;
    private int _faultRaised;

    // 音频（WASAPI loopback → 命名管道 → ffmpeg 第二路输入）
    private WasapiLoopbackCapture? _audioCapture;
    private BlockingCollection<byte[]>? _audioQueue;
    private NamedPipeServerStream? _audioPipe;
    private Task? _audioConnect;
    private CancellationTokenSource? _audioConnectCts;
    private Thread? _audioThread;
    private string? _audioFfmpegFormat;
    private int _audioRate;
    private int _audioChannels;
    private int _audioBytesPerSecond;
    private int _audioBlockAlign;

    public ScreenRecorder(RecordingOptions options, ILogger logger)
    {
        _options = options;
        _logger = logger;
    }

    /// <summary>
    /// 录制开始后从工作线程引发一次：ffmpeg 退出/设备丢失/显示器尺寸变化/捕获项关闭。
    /// 触发时录制器已开始停止流程。
    /// </summary>
    public event Action<Exception>? Faulted;

    public TimeSpan Elapsed => _elapsed.Elapsed;

    /// <summary>
    /// 编码线程实际转换的帧数（有效源帧率统计用）
    /// </summary>
    public long FramesConverted => Interlocked.Read(ref _framesConverted);

    /// <summary>
    /// 实际写入 ffmpeg 的帧数
    /// </summary>
    public long FramesWritten => Interlocked.Read(ref _framesWritten);

    public void Start()
    {
        if (_started)
        {
            throw new InvalidOperationException("Recorder already started");
        }
        _started = true;
        _device = CanvasDevice.GetSharedDevice();
        _item = ScreenCaptureHelper.CreateGraphicsCaptureItemForMonitor(_options.Monitor);
        _captureSize = _item.Size;

        Rect region = _options.Region is { } r
            ? new Rect(r.X, r.Y, r.Width, r.Height)
            : new Rect(0, 0, _captureSize.Width, _captureSize.Height);
        double x0 = Math.Clamp(region.X, 0, _captureSize.Width);
        double y0 = Math.Clamp(region.Y, 0, _captureSize.Height);
        double x1 = Math.Clamp(region.Right, x0, _captureSize.Width);
        double y1 = Math.Clamp(region.Bottom, y0, _captureSize.Height);
        int srcW = (int)(x1 - x0);
        int srcH = (int)(y1 - y0);
        _width = srcW & ~1;
        _height = srcH & ~1;
        if (_width < 16 || _height < 16)
        {
            throw new InvalidOperationException($"Recording area too small: {_width}x{_height}");
        }
        _converter = new FrameConverter(
            _width,
            _height,
            new Rect(x0, y0, srcW, srcH),
            _options.Hdr,
            _device
        );

        _framePool = Direct3D11CaptureFramePool.CreateFreeThreaded(
            _device,
            _options.Hdr
                ? DirectXPixelFormat.R16G16B16A16Float
                : DirectXPixelFormat.R8G8B8A8UIntNormalized,
            3,
            _item.Size
        );
        _framePool.FrameArrived += FramePool_FrameArrived;
        _session = _framePool.CreateCaptureSession(_item);
        if (ScreenCaptureHelper.IsIncludeSecondaryWindowsPresent)
        {
            _session.IncludeSecondaryWindows = true;
        }
        if (ScreenCaptureHelper.IsIsBorderRequiredPresent)
        {
            _session.IsBorderRequired = false;
        }
        if (ScreenCaptureHelper.IsIsCursorCaptureEnabledPresent)
        {
            _session.IsCursorCaptureEnabled = _options.CaptureCursor;
        }
        _item.Closed += Item_Closed;

        string? audioPipePath = null;
        if (_options.CaptureAudio)
        {
            audioPipePath = SetupAudio();
        }
        _ffmpeg = StartFfmpeg(audioPipePath);
        _stdin = _ffmpeg.StandardInput.BaseStream;

        _session.StartCapture();
        _elapsed.Start();

        _encoderThread = new Thread(EncoderLoop)
        {
            IsBackground = true,
            Name = "ScreenRecorder-Encoder",
        };
        _encoderThread.Start();
        if (_audioPipe is not null)
        {
            _audioThread = new Thread(AudioLoop)
            {
                IsBackground = true,
                Name = "ScreenRecorder-Audio",
            };
            _audioThread.Start();
        }
        _logger.LogInformation(
            "Recording started: {File} ({W}x{H}@{Fps}fps, {Encoder}, HDR={Hdr}, audio={Audio})",
            _options.OutputFile,
            _width,
            _height,
            _options.Fps,
            _options.Encoder,
            _options.Hdr,
            _audioPipe is not null
        );
    }

    /// <summary>
    /// 幂等停止：信号线程退出 → 尾帧写一次 → 关 stdin/管道 → 等 ffmpeg 收尾（30s 超时强杀）。
    /// </summary>
    public Task<RecordingResult> StopAsync()
    {
        lock (_stopLock)
        {
            _stopTask ??= Task.Run(DoStop);
            return _stopTask;
        }
    }

    private void Fault(Exception ex)
    {
        _fault ??= ex;
        _logger.LogError(ex, "Recording faulted");
        if (Interlocked.Exchange(ref _faultRaised, 1) != 0)
        {
            return;
        }
        _ = StopAsync();
        try
        {
            Faulted?.Invoke(ex);
        }
        catch { }
    }

    private void FramePool_FrameArrived(Direct3D11CaptureFramePool sender, object? args)
    {
        try
        {
            Direct3D11CaptureFrame? frame = sender.TryGetNextFrame();
            if (frame is null)
            {
                return;
            }
            if (
                frame.ContentSize.Width != _captureSize.Width
                || frame.ContentSize.Height != _captureSize.Height
            )
            {
                frame.Dispose();
                Fault(new InvalidOperationException("Monitor size changed during recording"));
                return;
            }
            Interlocked.Exchange(ref _latest, frame)?.Dispose();
        }
        catch (Exception ex)
        {
            Fault(ex);
        }
    }

    private void Item_Closed(GraphicsCaptureItem sender, object? args)
    {
        Fault(new InvalidOperationException("Capture item closed"));
    }

    // ---------- ffmpeg ----------

    private Process StartFfmpeg(string? audioPipePath)
    {
        var psi = new ProcessStartInfo(_options.FfmpegPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardError = true,
        };
        var al = psi.ArgumentList;
        al.Add("-hide_banner");
        al.Add("-loglevel");
        al.Add("warning");
        al.Add("-y");
        al.Add("-f");
        al.Add("rawvideo");
        al.Add("-pix_fmt");
        al.Add(FfmpegLocator.GetInputPixelFormat(_options.Hdr));
        al.Add("-video_size");
        al.Add($"{_width}x{_height}");
        al.Add("-framerate");
        al.Add("1000");
        al.Add("-use_wallclock_as_timestamps");
        al.Add("1");
        al.Add("-thread_queue_size");
        al.Add("64");
        al.Add("-i");
        al.Add("pipe:0");
        bool audio = audioPipePath is not null;
        if (audio)
        {
            al.Add("-f");
            al.Add(_audioFfmpegFormat!);
            al.Add("-ar");
            al.Add(_audioRate.ToString());
            al.Add("-ac");
            al.Add(_audioChannels.ToString());
            al.Add("-thread_queue_size");
            al.Add("1024");
            al.Add("-i");
            al.Add(audioPipePath!);
        }
        al.Add("-map");
        al.Add("0:v:0");
        if (audio)
        {
            al.Add("-map");
            al.Add("1:a:0");
        }
        string matrix = _options.Hdr ? "bt2020" : "bt709";
        string trc = _options.Hdr ? "smpte2084" : "bt709";
        string colorspace = _options.Hdr ? "bt2020nc" : "bt709";
        string outPix = FfmpegLocator.GetOutputPixelFormat(_options.Encoder, _options.Hdr);
        al.Add("-vf");
        al.Add(
            $"scale=out_color_matrix={matrix}:out_range=tv,format={outPix},setparams=color_primaries={matrix}:color_trc={trc}:colorspace={colorspace}:range=tv"
        );
        al.Add("-fps_mode");
        al.Add("cfr");
        al.Add("-r");
        al.Add(_options.Fps.ToString());
        foreach (
            string a in FfmpegLocator.GetVideoEncoderArgs(
                _options.Encoder,
                _options.Hdr,
                _options.Quality
            )
        )
        {
            al.Add(a);
        }
        if (audio)
        {
            al.Add("-c:a");
            al.Add("aac");
            al.Add("-b:a");
            al.Add("192k");
        }
        al.Add(_options.OutputFile);

        var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        _logger.LogDebug("ffmpeg args: {Args}", string.Join(' ', psi.ArgumentList));
        process.Start();
        // stderr：逐行异步读走，既防 ffmpeg 因管道写满卡死，也留尾作错误文本
        _ = Task.Run(async () =>
        {
            try
            {
                string? line;
                while ((line = await process.StandardError.ReadLineAsync()) is not null)
                {
                    _logger.LogDebug("ffmpeg: {Line}", line);
                    lock (_stderrLock)
                    {
                        _stderrTail.Add(line);
                        if (_stderrTail.Count > 20)
                        {
                            _stderrTail.RemoveAt(0);
                        }
                    }
                }
            }
            catch { }
        });
        return process;
    }

    private string StderrTail()
    {
        lock (_stderrLock)
        {
            return string.Join(Environment.NewLine, _stderrTail);
        }
    }

    // ---------- 编码线程 ----------

    [LibraryImport("winmm.dll")]
    private static partial uint timeBeginPeriod(uint uPeriod);

    [LibraryImport("winmm.dll")]
    private static partial uint timeEndPeriod(uint uPeriod);

    private void EncoderLoop()
    {
        timeBeginPeriod(1);
        try
        {
            long intervalTicks = (long)(Stopwatch.Frequency / (double)_options.Fps);
            var clock = Stopwatch.StartNew();
            long nextTick = clock.ElapsedTicks;
            long lastWrite = 0;
            while (true)
            {
                while (true)
                {
                    long now = clock.ElapsedTicks;
                    long wait = nextTick - now;
                    if (wait <= 0)
                    {
                        break;
                    }
                    double waitMs = wait * 1000.0 / Stopwatch.Frequency;
                    if (waitMs > 3)
                    {
                        Thread.Sleep((int)(waitMs - 2));
                    }
                    else
                    {
                        Thread.SpinWait(64);
                    }
                    if (_stopping)
                    {
                        break;
                    }
                }
                if (_stopping)
                {
                    break;
                }
                long tickNow = clock.ElapsedTicks;
                Direct3D11CaptureFrame? frame = Interlocked.Exchange(ref _latest, null);
                bool converted = false;
                if (frame is not null)
                {
                    try
                    {
                        _converter!.Convert(frame);
                        Interlocked.Increment(ref _framesConverted);
                        _hasFrame = true;
                        converted = true;
                    }
                    catch (Exception ex)
                    {
                        frame.Dispose();
                        Fault(ex);
                        return;
                    }
                    frame.Dispose();
                }
                if (_hasFrame)
                {
                    double sinceWriteMs = (tickNow - lastWrite) * 1000.0 / Stopwatch.Frequency;
                    if (converted || lastWrite == 0 || sinceWriteMs >= 250)
                    {
                        try
                        {
                            _stdin!.Write(_converter!.Buffer, 0, _converter.Buffer.Length);
                            _stdin.Flush();
                        }
                        catch (Exception ex)
                        {
                            Fault(FfmpegWriteException(ex));
                            return;
                        }
                        Interlocked.Increment(ref _framesWritten);
                        if (lastWrite == 0)
                        {
                            _avClock.Start();
                        }
                        lastWrite = tickNow;
                    }
                }
                nextTick += intervalTicks;
                // 错过排期就从当前时刻重新排，绝不追赶补写
                if (nextTick <= clock.ElapsedTicks)
                {
                    nextTick = clock.ElapsedTicks + intervalTicks;
                }
            }
            // 尾帧补写一次，覆盖最后一帧到停止之间的时长；随后关 stdin 让 ffmpeg 收尾
            try
            {
                if (_hasFrame && _stdin is not null)
                {
                    _stdin.Write(_converter!.Buffer, 0, _converter.Buffer.Length);
                    _stdin.Flush();
                }
            }
            catch { }
            try
            {
                _stdin?.Close();
            }
            catch { }
        }
        finally
        {
            timeEndPeriod(1);
        }
    }

    private Exception FfmpegWriteException(Exception ex)
    {
        string tail = StderrTail();
        return new IOException(
            string.IsNullOrWhiteSpace(tail)
                ? $"ffmpeg process terminated: {ex.Message}"
                : $"ffmpeg process terminated: {tail}",
            ex
        );
    }

    // ---------- 系统音频 ----------

    private static readonly Guid _subFormatPcm = new("00000001-0000-0010-8000-00aa00389b71");
    private static readonly Guid _subFormatIeeeFloat = new("00000003-0000-0010-8000-00aa00389b71");

    private string? SetupAudio()
    {
        try
        {
            _audioCapture = new WasapiLoopbackCapture();
            WaveFormat wf = _audioCapture.WaveFormat;
            string? format = MapWaveFormat(wf);
            if (format is null)
            {
                _logger.LogWarning(
                    "Audio capture format not supported ({Format}); recording without audio",
                    wf
                );
                _audioCapture.Dispose();
                _audioCapture = null;
                return null;
            }
            _audioFfmpegFormat = format;
            _audioRate = wf.SampleRate;
            _audioChannels = wf.Channels;
            _audioBytesPerSecond = wf.AverageBytesPerSecond;
            _audioBlockAlign = wf.BlockAlign;
            _audioQueue = new BlockingCollection<byte[]>();
            _audioCapture.DataAvailable += AudioCapture_DataAvailable;
            string pipeName = $"starshot-rec-audio-{Guid.NewGuid():N}";
            _audioPipe = new NamedPipeServerStream(
                pipeName,
                PipeDirection.Out,
                1,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous,
                0,
                1 << 20
            );
            // 必须在 ffmpeg 启动前挂起等待，ffmpeg 初始化输入时才会来连接
            _audioConnectCts = new CancellationTokenSource();
            _audioConnect = _audioPipe.WaitForConnectionAsync(_audioConnectCts.Token);
            _audioCapture.StartRecording();
            return @"\\.\pipe\" + pipeName;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Audio capture unavailable; recording without audio");
            try
            {
                _audioCapture?.Dispose();
            }
            catch { }
            _audioCapture = null;
            try
            {
                _audioPipe?.Dispose();
            }
            catch { }
            _audioPipe = null;
            _audioQueue = null;
            return null;
        }
    }

    private static string? MapWaveFormat(WaveFormat wf)
    {
        if (wf is WaveFormatExtensible extensible)
        {
            if (extensible.SubFormat == _subFormatIeeeFloat && wf.BitsPerSample == 32)
            {
                return "f32le";
            }
            if (extensible.SubFormat == _subFormatPcm && wf.BitsPerSample == 16)
            {
                return "s16le";
            }
            return null;
        }
        if (wf.Encoding == WaveFormatEncoding.IeeeFloat && wf.BitsPerSample == 32)
        {
            return "f32le";
        }
        if (wf.Encoding == WaveFormatEncoding.Pcm && wf.BitsPerSample == 16)
        {
            return "s16le";
        }
        return null;
    }

    private void AudioCapture_DataAvailable(object? sender, WaveInEventArgs e)
    {
        // 音频时间轴锚定在首个视频帧写出的瞬间；之前的样本丢弃
        if (!_avClock.IsRunning || e.BytesRecorded <= 0)
        {
            return;
        }
        var copy = new byte[e.BytesRecorded];
        Array.Copy(e.Buffer, copy, e.BytesRecorded);
        try
        {
            _audioQueue?.Add(copy);
        }
        catch { }
    }

    private void AudioLoop()
    {
        long written = 0;
        try
        {
            _audioConnect!.GetAwaiter().GetResult();
            var queue = _audioQueue!;
            byte[] silence = new byte[_audioBytesPerSecond / 4];
            // WASAPI loopback 在无声时不投递数据：缺口按墙钟补静音，维持音轨时长与画面对齐
            while (!queue.IsCompleted)
            {
                if (queue.TryTake(out var buf, 50))
                {
                    _audioPipe!.Write(buf, 0, buf.Length);
                    written += buf.Length;
                }
                written = FillSilence(written, false, silence);
            }
            while (queue.TryTake(out var buf))
            {
                _audioPipe!.Write(buf, 0, buf.Length);
                written += buf.Length;
            }
            FillSilence(written, true, silence);
            _audioPipe!.Flush();
            try
            {
                // 等 ffmpeg 读空尾包再关：直接 Dispose 会丢未读字节，音轨会比画面短
                _audioPipe.WaitForPipeDrain();
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                // ffmpeg 已死则收尾静默，不抛二次 fault
            }
            _audioPipe.Close();
        }
        catch (OperationCanceledException)
        {
            // ffmpeg 未连接音频输入前停止：取消等待，静默退出
        }
        catch (Exception ex)
        {
            Fault(FfmpegWriteException(ex));
        }
    }

    private long FillSilence(long written, bool final, byte[] silence)
    {
        try
        {
            long expected =
                (long)(_avClock.Elapsed.TotalSeconds * _audioBytesPerSecond)
                / _audioBlockAlign
                * _audioBlockAlign;
            long deficit = expected - written;
            long trigger = final ? 0 : (long)(_audioBytesPerSecond * 0.2);
            long headroom = final ? 0 : (long)(_audioBytesPerSecond * 0.05);
            if (deficit > trigger)
            {
                long toWrite = deficit - headroom;
                toWrite -= toWrite % _audioBlockAlign;
                while (toWrite > 0)
                {
                    int chunk = (int)Math.Min(toWrite, silence.Length);
                    _audioPipe!.Write(silence, 0, chunk);
                    written += chunk;
                    toWrite -= chunk;
                }
            }
        }
        catch (Exception ex)
        {
            Fault(FfmpegWriteException(ex));
        }
        return written;
    }

    // ---------- 停止/清理 ----------

    private RecordingResult DoStop()
    {
        _stopping = true;
        if (_item is not null)
        {
            _item.Closed -= Item_Closed;
        }
        try
        {
            _encoderThread?.Join(TimeSpan.FromSeconds(15));
        }
        catch { }
        try
        {
            _audioCapture?.StopRecording();
        }
        catch { }
        try
        {
            _audioQueue?.CompleteAdding();
        }
        catch { }
        try
        {
            // ffmpeg 若未连上音频管道，AudioLoop 还堵在 WaitForConnectionAsync：取消它再 join
            _audioConnectCts?.Cancel();
        }
        catch { }
        try
        {
            _audioThread?.Join(TimeSpan.FromSeconds(15));
        }
        catch { }
        try
        {
            _audioConnectCts?.Dispose();
        }
        catch { }
        try
        {
            _stdin?.Close();
        }
        catch { }
        try
        {
            _audioPipe?.Dispose();
        }
        catch { }

        int exitCode = -1;
        bool timedOut = false;
        if (_ffmpeg is not null)
        {
            try
            {
                if (!_ffmpeg.WaitForExit(30000))
                {
                    timedOut = true;
                    try
                    {
                        _ffmpeg.Kill(true);
                    }
                    catch { }
                }
                else
                {
                    exitCode = _ffmpeg.ExitCode;
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to wait for ffmpeg exit");
            }
        }

        string file = _options.OutputFile;
        bool fileOk = false;
        long fileLength = 0;
        try
        {
            var fi = new FileInfo(file);
            fileOk = fi.Exists && fi.Length > 0;
            fileLength = fi.Exists ? fi.Length : 0;
        }
        catch { }
        bool success = exitCode == 0 && fileOk;
        string? error = null;
        if (!success)
        {
            if (_fault is not null)
            {
                error = _fault.Message;
            }
            else if (timedOut)
            {
                error = "ffmpeg did not exit within 30 seconds";
            }
            else if (exitCode != 0)
            {
                string tail = StderrTail();
                error = string.IsNullOrWhiteSpace(tail)
                    ? $"ffmpeg exited with code {exitCode}"
                    : tail;
            }
            else
            {
                error = "Output file was not created";
            }
        }
        _logger.LogInformation(
            "Recording stopped: success={Success}, exit={Exit}, file={File} ({Length} bytes, frames converted={Converted} written={Written})",
            success,
            exitCode,
            file,
            fileLength,
            _framesConverted,
            _framesWritten
        );
        return new RecordingResult(
            file,
            success,
            error,
            _elapsed.Elapsed,
            _width,
            _height,
            _options.Hdr
        );
    }

    public async ValueTask DisposeAsync()
    {
        if (_started && _stopTask is null)
        {
            try
            {
                await StopAsync();
            }
            catch { }
        }
        if (_framePool is not null)
        {
            _framePool.FrameArrived -= FramePool_FrameArrived;
        }
        try
        {
            _framePool?.Dispose();
        }
        catch { }
        try
        {
            _session?.Dispose();
        }
        catch { }
        try
        {
            Interlocked.Exchange(ref _latest, null)?.Dispose();
        }
        catch { }
        try
        {
            _converter?.Dispose();
        }
        catch { }
        try
        {
            _audioCapture?.Dispose();
        }
        catch { }
        try
        {
            _audioPipe?.Dispose();
        }
        catch { }
        try
        {
            _ffmpeg?.Dispose();
        }
        catch { }
    }
}
