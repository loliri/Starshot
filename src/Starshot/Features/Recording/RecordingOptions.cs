using System;
using Windows.Graphics;

namespace Starshot.Features.Recording;

internal sealed record RecordingOptions(
    nint Monitor,
    RectInt32? Region,
    bool Hdr,
    int Fps,
    string FfmpegPath,
    VideoEncoderKind Encoder,
    int Quality,
    bool CaptureAudio,
    bool CaptureCursor,
    string OutputFile
);

internal enum VideoEncoderKind
{
    Auto = 0,
    Nvenc = 1,
    Amf = 2,
    Qsv = 3,
    Software = 4,
}

internal sealed record RecordingResult(
    string File,
    bool Success,
    string? Error,
    TimeSpan Duration,
    int Width,
    int Height,
    bool Hdr
);
