using System;
using System.Runtime.InteropServices.WindowsRuntime;
using ComputeSharp.D2D1.WinUI;
using Microsoft.Graphics.Canvas;
using Windows.Foundation;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;

namespace Starshot.Features.Recording;

/// <summary>
/// Direct3D11CaptureFrame → 可复用 byte[]（喂 ffmpeg stdin 的原始帧）。
/// 持有一块固定的 R8G8B8A8 render target 与一个 byte[]，每帧零分配。
/// HDR：PixelShaderEffect 打包成 x2bgr10le；SDR：直接 RGBA（rgb0）。
/// </summary>
internal sealed class FrameConverter : IDisposable
{
    private readonly CanvasDevice _device;
    private readonly CanvasRenderTarget _renderTarget;
    private readonly byte[] _buffer;
    private readonly Rect _sourceRect;
    private readonly bool _hdr;

    public int Width { get; }
    public int Height { get; }

    public FrameConverter(
        int width,
        int height,
        Rect sourceRect,
        bool hdr,
        CanvasDevice? device = null
    )
    {
        _device = device ?? CanvasDevice.GetSharedDevice();
        Width = width;
        Height = height;
        _sourceRect = sourceRect;
        _hdr = hdr;
        _renderTarget = new CanvasRenderTarget(
            _device,
            width,
            height,
            96,
            DirectXPixelFormat.R8G8B8A8UIntNormalized,
            CanvasAlphaMode.Premultiplied
        );
        _buffer = new byte[width * height * 4];
    }

    public byte[] Buffer => _buffer;

    /// <summary>
    /// 把帧转换进内部 buffer 并返回它。frame 不由本方法释放（归调用方）。
    /// </summary>
    public byte[] Convert(Direct3D11CaptureFrame frame)
    {
        using CanvasBitmap bitmap = CanvasBitmap.CreateFromDirect3D11Surface(
            _device,
            frame.Surface,
            96
        );
        return Convert(bitmap);
    }

    /// <summary>
    /// 把 CanvasBitmap 转换进内部 buffer 并返回它（测试入口）。bitmap 不由本方法释放。
    /// </summary>
    internal byte[] Convert(CanvasBitmap bitmap)
    {
        using (CanvasDrawingSession ds = _renderTarget.CreateDrawingSession())
        {
            if (_hdr)
            {
                using var effect = new PixelShaderEffect<ScRgbToPq10PackShader>();
                effect.Sources[0] = bitmap;
                ds.DrawImage(
                    effect,
                    0,
                    0,
                    _sourceRect,
                    1f,
                    CanvasImageInterpolation.NearestNeighbor,
                    CanvasComposite.Copy
                );
            }
            else
            {
                ds.DrawImage(
                    bitmap,
                    0,
                    0,
                    _sourceRect,
                    1f,
                    CanvasImageInterpolation.NearestNeighbor,
                    CanvasComposite.Copy
                );
            }
        }
        _renderTarget.GetPixelBytes(_buffer.AsBuffer());
        return _buffer;
    }

    public void Dispose()
    {
        _renderTarget.Dispose();
    }
}
