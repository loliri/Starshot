using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Starshot.Features.Recording;

internal static class FfmpegLocator
{
    private static readonly ConcurrentDictionary<
        (string Ffmpeg, VideoEncoderKind Kind, bool Hdr),
        Task<bool>
    > _probeCache = new();

    private static readonly VideoEncoderKind[] _autoOrder =
    [
        VideoEncoderKind.Nvenc,
        VideoEncoderKind.Amf,
        VideoEncoderKind.Qsv,
        VideoEncoderKind.Software,
    ];

    /// <summary>
    /// 定位 ffmpeg：用户配置路径 → 应用目录下的 ffmpeg.exe → PATH 搜索（先进程环境，再注册表里当前的用户/系统 Path，
    /// 进程继承到的 PATH 可能过期或缺少用户部分）。找不到返回 null。
    /// </summary>
    public static string? Find(string? configuredPath)
    {
        if (
            !string.IsNullOrWhiteSpace(configuredPath)
            && Path.IsPathRooted(configuredPath)
            && File.Exists(configuredPath)
        )
        {
            return Path.GetFullPath(configuredPath);
        }
        try
        {
            string local = Path.Combine(AppContext.BaseDirectory, "ffmpeg.exe");
            if (File.Exists(local))
            {
                return local;
            }
        }
        catch { }
        return SearchPath(Environment.GetEnvironmentVariable("PATH"))
            ?? SearchPath(GetRegistryPath(EnvironmentVariableTarget.User))
            ?? SearchPath(GetRegistryPath(EnvironmentVariableTarget.Machine));
    }

    private static string? GetRegistryPath(EnvironmentVariableTarget target)
    {
        try
        {
            string? value = Environment.GetEnvironmentVariable("Path", target);
            return value is null ? null : Environment.ExpandEnvironmentVariables(value);
        }
        catch
        {
            return null;
        }
    }

    private static string? SearchPath(string? pathValue)
    {
        if (string.IsNullOrEmpty(pathValue))
        {
            return null;
        }
        foreach (string dir in pathValue.Split(Path.PathSeparator))
        {
            string trimmed = dir.Trim();
            if (trimmed.Length == 0)
            {
                continue;
            }
            try
            {
                string candidate = Path.Combine(trimmed, "ffmpeg.exe");
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
            catch { }
        }
        return null;
    }

    /// <summary>
    /// 解析可用编码器：Auto 按 Nvenc→Amf→Qsv→Software 顺序探测取第一个通过的；
    /// 显式指定则探测该编码器，失败返回 null。探测结果按 (ffmpeg, kind, hdr) 缓存。
    /// </summary>
    public static async Task<VideoEncoderKind?> ResolveEncoderAsync(
        string ffmpeg,
        VideoEncoderKind requested,
        bool hdr
    )
    {
        if (requested is not VideoEncoderKind.Auto)
        {
            return await ProbeAsync(ffmpeg, requested, hdr).ConfigureAwait(false)
                ? requested
                : null;
        }
        foreach (VideoEncoderKind kind in _autoOrder)
        {
            if (await ProbeAsync(ffmpeg, kind, hdr).ConfigureAwait(false))
            {
                return kind;
            }
        }
        return null;
    }

    /// <summary>
    /// 喂给 ffmpeg rawvideo 输入的像素格式（FrameConverter 输出的内存布局）
    /// </summary>
    internal static string GetInputPixelFormat(bool hdr) => hdr ? "x2bgr10le" : "rgb0";

    /// <summary>
    /// 编码器输入的像素格式：硬件 HDR 走 p010le，软件 HDR 走 yuv420p10le；SDR 对应 nv12/yuv420p
    /// </summary>
    internal static string GetOutputPixelFormat(VideoEncoderKind kind, bool hdr) =>
        hdr
            ? kind is VideoEncoderKind.Software
                ? "yuv420p10le"
                : "p010le"
            : kind is VideoEncoderKind.Software
                ? "yuv420p"
                : "nv12";

    /// <summary>
    /// 视频编码器参数（录制与编码器探测共用同一份，保证探测结果就是实际录制能力）。
    /// quality：0 中 / 1 高 / 2 极高。HDR 一律 HEVC，SDR 一律 H.264。
    /// </summary>
    internal static string[] GetVideoEncoderArgs(VideoEncoderKind kind, bool hdr, int quality)
    {
        int q = quality switch
        {
            0 => 28,
            2 => 18,
            _ => 23,
        };
        string qs = q.ToString();
        var args = new List<string>();
        switch (kind)
        {
            case VideoEncoderKind.Nvenc:
                args.AddRange([
                    "-c:v",
                    hdr ? "hevc_nvenc" : "h264_nvenc",
                    "-preset",
                    "p4",
                    "-rc",
                    "vbr",
                    "-cq",
                    qs,
                    "-b:v",
                    "0",
                ]);
                if (hdr)
                {
                    args.AddRange(["-profile:v", "main10"]);
                }
                break;
            case VideoEncoderKind.Amf:
                args.AddRange([
                    "-c:v",
                    hdr ? "hevc_amf" : "h264_amf",
                    "-rc",
                    "cqp",
                    "-qp_i",
                    qs,
                    "-qp_p",
                    qs,
                ]);
                break;
            case VideoEncoderKind.Qsv:
                args.AddRange(["-c:v", hdr ? "hevc_qsv" : "h264_qsv", "-global_quality", qs]);
                if (hdr)
                {
                    args.AddRange(["-profile:v", "main10"]);
                }
                break;
            default:
                if (hdr)
                {
                    args.AddRange(["-c:v", "libx265", "-preset", "ultrafast", "-crf", qs]);
                }
                else
                {
                    args.AddRange(["-c:v", "libx264", "-preset", "veryfast", "-crf", qs]);
                }
                break;
        }
        if (hdr)
        {
            args.AddRange(["-tag:v", "hvc1"]);
        }
        return [.. args];
    }

    private static Task<bool> ProbeAsync(string ffmpeg, VideoEncoderKind kind, bool hdr)
    {
        return _probeCache.GetOrAdd((ffmpeg, kind, hdr), key =>
            ProbeCore(key.Ffmpeg, key.Kind, key.Hdr)
        );
    }

    // 用 lavfi 黑帧源试编码 2 帧：探测该编码器在当前机器上是否真的可用（驱动/硬件不存在则失败）。
    private static async Task<bool> ProbeCore(string ffmpeg, VideoEncoderKind kind, bool hdr)
    {
        try
        {
            var psi = new ProcessStartInfo(ffmpeg)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
            };
            var al = psi.ArgumentList;
            al.Add("-hide_banner");
            al.Add("-loglevel");
            al.Add("error");
            al.Add("-f");
            al.Add("lavfi");
            al.Add("-i");
            al.Add("color=c=black:s=1280x720:r=30");
            al.Add("-frames:v");
            al.Add("2");
            al.Add("-vf");
            al.Add($"format={GetOutputPixelFormat(kind, hdr)}");
            foreach (string a in GetVideoEncoderArgs(kind, hdr, 1))
            {
                al.Add(a);
            }
            al.Add("-f");
            al.Add("null");
            al.Add("-");
            using var process = Process.Start(psi)!;
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try
            {
                await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try
                {
                    process.Kill(true);
                }
                catch { }
                return false;
            }
            return process.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }
}
