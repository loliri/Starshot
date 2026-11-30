using System;
using System.IO;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Starshot.Features.Recording;
using Starshot.Frameworks;
using Starshot.Helpers;
using Starshot.Language;

namespace Starshot.Features.Setting;

public sealed partial class RecordingSetting : PageBase
{
    private static readonly int[] FpsValues = { 15, 24, 30, 48, 60, 90, 120, 144, 240 };

    private readonly ILogger<RecordingSetting> _logger =
        AppConfig.GetLogger<RecordingSetting>();

    /// <summary>
    /// 录屏质量：0 中 / 1 高 / 2 极高
    /// </summary>
    public int RecordQuality
    {
        get;
        set
        {
            if (SetProperty(ref field, value))
            {
                AppConfig.RecordQuality = value;
            }
        }
    } = AppConfig.RecordQuality;

    /// <summary>
    /// 录制系统声音（WASAPI loopback）
    /// </summary>
    public bool RecordSystemAudio
    {
        get;
        set
        {
            if (SetProperty(ref field, value))
            {
                AppConfig.RecordSystemAudio = value;
            }
        }
    } = AppConfig.RecordSystemAudio;

    /// <summary>
    /// 录制时捕获鼠标指针
    /// </summary>
    public bool RecordCursor
    {
        get;
        set
        {
            if (SetProperty(ref field, value))
            {
                AppConfig.RecordCursor = value;
            }
        }
    } = AppConfig.RecordCursor;

    public RecordingSetting()
    {
        InitializeComponent();
        foreach (int fps in FpsValues)
        {
            ComboBox_Fps.Items.Add(new ComboBoxItem { Content = $"{fps} FPS", Tag = fps });
        }
        // 存储值不在列表里时选最近的一档
        int stored = AppConfig.RecordFrameRate;
        int nearest = 0;
        int nearestDist = int.MaxValue;
        for (int i = 0; i < FpsValues.Length; i++)
        {
            int dist = Math.Abs(FpsValues[i] - stored);
            if (dist < nearestDist)
            {
                nearest = i;
                nearestDist = dist;
            }
        }
        ComboBox_Fps.SelectedIndex = nearest;
        ComboBox_Encoder.SelectedIndex = Math.Clamp(AppConfig.RecordEncoder, 0, 4);
        RefreshFfmpegPath();
    }

    private void ComboBox_Fps_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ComboBox_Fps.SelectedItem is ComboBoxItem { Tag: int fps })
        {
            AppConfig.RecordFrameRate = fps;
        }
    }

    private void ComboBox_Encoder_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        int index = ComboBox_Encoder.SelectedIndex;
        if (index >= 0)
        {
            AppConfig.RecordEncoder = index;
        }
    }

    private void RefreshFfmpegPath()
    {
        string? configured = AppConfig.FFmpegPath;
        if (!string.IsNullOrWhiteSpace(configured))
        {
            TextBlock_FfmpegPath.Text = configured;
            return;
        }
        string? detected = FfmpegLocator.Find(null);
        TextBlock_FfmpegPath.Text =
            detected is null
                ? Lang.Record_FfmpegNotFound
                : string.Format(Lang.Record_FfmpegAutoDetected, detected);
    }

    private async void Button_BrowseFfmpeg_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string? path = await FileDialogHelper.PickSingleFileAsync(
                this.XamlRoot,
                ("ffmpeg", ".exe")
            );
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                return;
            }
            AppConfig.FFmpegPath = path;
            RefreshFfmpegPath();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Pick ffmpeg path");
        }
    }

    private void Button_ResetFfmpeg_Click(object sender, RoutedEventArgs e)
    {
        AppConfig.FFmpegPath = null;
        RefreshFfmpegPath();
    }
}
