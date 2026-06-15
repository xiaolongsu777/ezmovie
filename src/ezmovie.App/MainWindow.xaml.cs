using ezmovie.Core.Enums;
using ezmovie.Core.Models;
using ezmovie.Core.Services;
using ezmovie.Infrastructure.Audio;
using ezmovie.Infrastructure.Capture;
using ezmovie.Infrastructure.Encoding;
using ezmovie.Infrastructure.Networking;
using ezmovie.Infrastructure.Settings;
using ezmovie.Infrastructure.Streaming;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace ezmovie.App;

public sealed partial class MainWindow : Window
{
    private const int SwHide = 0;
    private const int SwShow = 5;

    private sealed record LocalizedOption<T>(string Label, T Value);

    private readonly IAudioService _audioService;
    private readonly ICaptureService _captureService;
    private readonly IEncoderService _encoderService;
    private readonly FfmpegLocator _ffmpegLocator;
    private readonly IRecordingSessionService _recordingSessionService;
    private readonly IScreenshotService _screenshotService;
    private readonly ISettingsService _settingsService;
    private readonly IStreamingService _streamingService;
    private readonly IStreamingSessionService _streamingSessionService;
    private readonly DispatcherTimer _elapsedTimer;

    private AppSettings _settings = new();
    private IReadOnlyList<AudioDeviceInfo> _microphones = [];
    private IReadOnlyList<AudioDeviceInfo> _renderDevices = [];
    private IReadOnlyList<CaptureTargetDefinition> _availableTargets = [];
    private DateTimeOffset? _captureStartedAt;
    private bool _isCaptureRunning;
    private bool _isSyncingSettingsControls;
    private bool _isUiReady;
    private string? _localPreviewAddress;
    private int _toastSequence;

    public MainWindow()
    {
        InitializeComponent();

        var appDataPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ezmovie",
            "settings.json");

        _audioService = new AudioService();
        _captureService = new CaptureService();
        _encoderService = new FfmpegCommandBuilder();
        _ffmpegLocator = new FfmpegLocator();
        _recordingSessionService = new FfmpegRecordingSessionService(_ffmpegLocator);
        _screenshotService = new ScreenshotService();
        _settingsService = new JsonSettingsService(appDataPath);
        _streamingService = new TcpHttpStreamingService(new LanAddressResolver(), new StreamCodeService());
        _streamingSessionService = new FfmpegStreamingSessionService(_ffmpegLocator, _streamingService);

        _elapsedTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(1)
        };
        _elapsedTimer.Tick += OnElapsedTimerTick;

        Title = "ezmovie";
        AppWindow.Resize(new Windows.Graphics.SizeInt32(900, 430));
        ExtendsContentIntoTitleBar = true;

        PopulateSelectors();
        Closed += OnClosed;
    }

    private async void OnRootLoaded(object sender, RoutedEventArgs e)
    {
        if (_isUiReady)
        {
            return;
        }

        _settings = await _settingsService.LoadAsync();
        await LoadDevicesAndTargetsAsync();
        ApplySettingsToUi();
        UpdateModeSpecificVisibility();
        _isUiReady = true;
        UpdateSegmentedHighlights(animated: false);
        await RefreshPreviewAsync();
    }

    private async void OnClosed(object sender, WindowEventArgs args)
    {
        _elapsedTimer.Stop();
        await _streamingSessionService.DisposeAsync();
        await _streamingService.DisposeAsync();
        await _recordingSessionService.DisposeAsync();
    }

    private void PopulateSelectors()
    {
        AudioModeCombo.ItemsSource = _audioService.GetSupportedModes()
            .Select(mode => new LocalizedOption<AudioMode>(GetAudioModeText(mode), mode))
            .ToList();
        QualityCombo.ItemsSource = Enum.GetValues<VideoQuality>()
            .Select(quality => new LocalizedOption<VideoQuality>(GetVideoQualityText(quality), quality))
            .ToList();
        FrameRateCombo.ItemsSource = Enum.GetValues<FrameRateMode>()
            .Select(frameRate => new LocalizedOption<FrameRateMode>(GetFrameRateText(frameRate), frameRate))
            .ToList();
        ImageFormatCombo.ItemsSource = Enum.GetValues<ImageFileFormat>()
            .Select(format => new LocalizedOption<ImageFileFormat>(GetImageFormatText(format), format))
            .ToList();
        StreamDelayCombo.ItemsSource = Enum.GetValues<StreamDelayMode>()
            .Select(delayMode => new LocalizedOption<StreamDelayMode>(GetStreamDelayText(delayMode), delayMode))
            .ToList();
        AudioModeFlyoutCombo.ItemsSource = AudioModeCombo.ItemsSource;
        ImageFormatFlyoutCombo.ItemsSource = ImageFormatCombo.ItemsSource;
        StreamDelayFlyoutCombo.ItemsSource = StreamDelayCombo.ItemsSource;
    }

    private void ApplySettingsToUi()
    {
        SetSelectedOption(AudioModeCombo, _settings.DefaultAudioMode);
        SetSelectedOption(QualityCombo, _settings.DefaultVideoQuality);
        SetSelectedOption(FrameRateCombo, _settings.DefaultFrameRateMode);
        SetSelectedOption(ImageFormatCombo, _settings.ScreenshotFormat);
        SetSelectedOption(StreamDelayCombo, _settings.DefaultStreamDelayMode);
        IncludeCursorCheckBox.IsChecked = _settings.IncludeCursor;
        SaveDirectoryText.Content = _settings.SaveDirectory;
        UpdateLocalPreviewAddress();
        SyncFlyoutControlsFromState();
        UpdatePrimaryActionButton();
        UpdateElapsedTime();
        SetStatus("就绪");
    }

    private static void SetSelectedOption<T>(ComboBox comboBox, T value)
    {
        comboBox.SelectedItem = comboBox.ItemsSource is IEnumerable<LocalizedOption<T>> options
            ? options.FirstOrDefault(option => EqualityComparer<T>.Default.Equals(option.Value, value))
            : null;
    }

    private void SyncFlyoutControlsFromState()
    {
        _isSyncingSettingsControls = true;

        try
        {
            SaveDirectoryFlyoutButton.Content = SaveDirectoryText.Content;
            LocalPreviewAddressFlyoutButton.Content = LocalPreviewAddressText.Content;
            LocalPreviewAddressFlyoutButton.IsEnabled = LocalPreviewAddressText.IsEnabled;
            CopyLocalPreviewFlyoutButton.IsEnabled = CopyLocalPreviewButton.IsEnabled;
            IncludeCursorFlyoutCheckBox.IsChecked = IncludeCursorCheckBox.IsChecked;
            AudioModeFlyoutCombo.SelectedItem = AudioModeCombo.SelectedItem;
            ImageFormatFlyoutCombo.SelectedItem = ImageFormatCombo.SelectedItem;
            StreamDelayFlyoutCombo.SelectedItem = StreamDelayCombo.SelectedItem;
        }
        finally
        {
            _isSyncingSettingsControls = false;
        }
    }

    private void SyncHiddenSettingsControlsFromFlyout()
    {
        IncludeCursorCheckBox.IsChecked = IncludeCursorFlyoutCheckBox.IsChecked ?? true;

        if (AudioModeFlyoutCombo.SelectedItem is not null)
        {
            AudioModeCombo.SelectedItem = AudioModeFlyoutCombo.SelectedItem;
        }

        if (ImageFormatFlyoutCombo.SelectedItem is not null)
        {
            ImageFormatCombo.SelectedItem = ImageFormatFlyoutCombo.SelectedItem;
        }

        if (StreamDelayFlyoutCombo.SelectedItem is not null)
        {
            StreamDelayCombo.SelectedItem = StreamDelayFlyoutCombo.SelectedItem;
        }
    }

    private void UpdateModeSpecificVisibility()
    {
        AudioOptionsPanel.Visibility = Visibility.Visible;
        ImageFormatOptionsPanel.Visibility = Visibility.Visible;
        StreamDelayOptionsPanel.Visibility = Visibility.Visible;
        QualityOptionsPanel.Visibility = Visibility.Visible;
        FrameRateOptionsPanel.Visibility = Visibility.Visible;
        FrameRateOptionsPanel.Opacity = 1;
        FrameRateOptionsPanel.IsHitTestVisible = true;

        UpdatePrimaryActionButton();
        UpdateElapsedTime();
    }

    private CaptureMode GetSelectedMode()
    {
        if (StreamingModeRadio.IsChecked == true)
        {
            return CaptureMode.Streaming;
        }

        if (RecordingModeRadio.IsChecked == true)
        {
            return CaptureMode.Recording;
        }

        return CaptureMode.Screenshot;
    }

    private CaptureTargetKind GetSelectedTargetKind()
    {
        if (WindowTargetRadio.IsChecked == true)
        {
            return CaptureTargetKind.Window;
        }

        if (RegionTargetRadio.IsChecked == true)
        {
            return CaptureTargetKind.Region;
        }

        return CaptureTargetKind.Display;
    }

    private async Task<CaptureTargetDefinition> ResolveTargetAsync()
    {
        if (GetSelectedTargetKind() == CaptureTargetKind.Region)
        {
            return (await _captureService.GetInteractiveRegionAsync()) ?? CreateManualRegionTarget("区域选择");
        }

        if (CaptureTargetCombo.SelectedItem is CaptureTargetDefinition selectedTarget)
        {
            return selectedTarget;
        }

        _availableTargets = await LoadTargetsForCurrentKindAsync();
        return _availableTargets.First();
    }

    private async Task RefreshPreviewAsync()
    {
        _settings = _settings with
        {
            DefaultAudioMode = AudioModeCombo.SelectedItem is LocalizedOption<AudioMode> audio ? audio.Value : _settings.DefaultAudioMode,
            DefaultVideoQuality = QualityCombo.SelectedItem is LocalizedOption<VideoQuality> quality ? quality.Value : _settings.DefaultVideoQuality,
            DefaultFrameRateMode = FrameRateCombo.SelectedItem is LocalizedOption<FrameRateMode> frameRate ? frameRate.Value : _settings.DefaultFrameRateMode,
            ScreenshotFormat = ImageFormatCombo.SelectedItem is LocalizedOption<ImageFileFormat> imageFormat ? imageFormat.Value : _settings.ScreenshotFormat,
            DefaultStreamDelayMode = StreamDelayCombo.SelectedItem is LocalizedOption<StreamDelayMode> delayMode ? delayMode.Value : _settings.DefaultStreamDelayMode,
            IncludeCursor = IncludeCursorCheckBox.IsChecked ?? true
        };

        SaveDirectoryText.Content = _settings.SaveDirectory;
        UpdateLocalPreviewAddress();
        SyncFlyoutControlsFromState();
        await _settingsService.SaveAsync(_settings);
    }

    private async Task LoadDevicesAndTargetsAsync()
    {
        _microphones = await _audioService.GetMicrophonesAsync();
        _renderDevices = await _audioService.GetRenderDevicesAsync();
        _availableTargets = await LoadTargetsForCurrentKindAsync();

        CaptureTargetCombo.ItemsSource = _availableTargets;
        CaptureTargetCombo.SelectedItem = _availableTargets.FirstOrDefault();
    }

    private async Task<IReadOnlyList<CaptureTargetDefinition>> LoadTargetsForCurrentKindAsync()
    {
        return GetSelectedTargetKind() switch
        {
            CaptureTargetKind.Display => await _captureService.GetAvailableDisplaysAsync(),
            CaptureTargetKind.Window => await _captureService.GetAvailableWindowsAsync(),
            CaptureTargetKind.Region => [CreateManualRegionTarget("手动选择区域")],
            _ => await _captureService.GetAvailableDisplaysAsync()
        };
    }

    private static CaptureTargetDefinition CreateManualRegionTarget(string displayName) =>
        new(
            CaptureTargetKind.Region,
            displayName,
            Region: new RectInt32(100, 100, 1280, 720),
            Bounds: new RectInt32(100, 100, 1280, 720));

    private async void OnSelectionChanged(object sender, object e)
    {
        if (!_isUiReady)
        {
            return;
        }

        if (ReferenceEquals(sender, ScreenshotModeRadio) ||
            ReferenceEquals(sender, RecordingModeRadio) ||
            ReferenceEquals(sender, StreamingModeRadio))
        {
            UpdateModeSpecificVisibility();
            UpdateSegmentedHighlights(animated: true);
        }

        if (ReferenceEquals(sender, DisplayTargetRadio) ||
            ReferenceEquals(sender, WindowTargetRadio) ||
            ReferenceEquals(sender, RegionTargetRadio))
        {
            _availableTargets = await LoadTargetsForCurrentKindAsync();
            CaptureTargetCombo.ItemsSource = _availableTargets;
            CaptureTargetCombo.SelectedItem = _availableTargets.FirstOrDefault();
            UpdateSegmentedHighlights(animated: true);
        }

        await RefreshPreviewAsync();
    }

    private void OnSettingsFlyoutOpened(object sender, object e)
    {
        SyncFlyoutControlsFromState();
    }

    private async void OnFlyoutSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_isUiReady || _isSyncingSettingsControls)
        {
            return;
        }

        SyncHiddenSettingsControlsFromFlyout();
        await RefreshPreviewAsync();
    }

    private async void OnFlyoutCursorChanged(object sender, RoutedEventArgs e)
    {
        if (!_isUiReady || _isSyncingSettingsControls)
        {
            return;
        }

        SyncHiddenSettingsControlsFromFlyout();
        await RefreshPreviewAsync();
    }

    private void UpdatePrimaryActionButton()
    {
        if (_isCaptureRunning)
        {
            PrimaryActionIcon.Glyph = "\uE71A";
            ToolTipService.SetToolTip(StartButton, "停止");
            return;
        }

        PrimaryActionIcon.Glyph = "\uE768";
        ToolTipService.SetToolTip(StartButton, GetSelectedMode() == CaptureMode.Screenshot ? "截图" : "开始");
    }

    private void UpdateElapsedTime()
    {
        if (!_isCaptureRunning || !_captureStartedAt.HasValue)
        {
            ElapsedTimeText.Text = "00:00";
            ElapsedTimeText.Visibility = Visibility.Collapsed;
            return;
        }

        var elapsed = DateTimeOffset.Now - _captureStartedAt.Value;
        ElapsedTimeText.Text = elapsed.TotalHours >= 1
            ? elapsed.ToString(@"hh\:mm\:ss")
            : elapsed.ToString(@"mm\:ss");
        ElapsedTimeText.Visibility = Visibility.Visible;
    }

    private void OnElapsedTimerTick(object? sender, object e)
    {
        UpdateElapsedTime();
    }

    private void BeginElapsedTimer()
    {
        _captureStartedAt = DateTimeOffset.Now;
        _elapsedTimer.Start();
        UpdateElapsedTime();
    }

    private void EndElapsedTimer()
    {
        _elapsedTimer.Stop();
        _captureStartedAt = null;
        UpdateElapsedTime();
    }

    private async Task ShowToastAsync(string message)
    {
        var sequence = ++_toastSequence;
        ToastText.Text = message;
        ToastHost.Opacity = 1;
        ToastHost.Visibility = Visibility.Visible;

        await Task.Delay(1800);
        if (sequence != _toastSequence)
        {
            return;
        }

        var storyboard = new Storyboard();
        var fadeAnimation = new DoubleAnimation
        {
            To = 0,
            Duration = new Duration(TimeSpan.FromMilliseconds(500))
        };

        Storyboard.SetTarget(fadeAnimation, ToastHost);
        Storyboard.SetTargetProperty(fadeAnimation, "Opacity");
        storyboard.Children.Add(fadeAnimation);
        storyboard.Begin();

        await Task.Delay(520);
        if (sequence != _toastSequence)
        {
            return;
        }

        ToastHost.Visibility = Visibility.Collapsed;
        ToastHost.Opacity = 0;
    }

    private void OnSegmentedGroupSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_isUiReady)
        {
            return;
        }

        UpdateSegmentedHighlights(animated: false);
    }

    private async void OnRefreshTargetsClicked(object sender, RoutedEventArgs e)
    {
        if (!_isUiReady)
        {
            return;
        }

        await LoadDevicesAndTargetsAsync();
        await RefreshPreviewAsync();
    }

    private async void OnChooseFolderClicked(object sender, RoutedEventArgs e)
    {
        var picker = new FolderPicker();
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
        picker.FileTypeFilter.Add("*");

        var folder = await picker.PickSingleFolderAsync();
        if (folder is null)
        {
            return;
        }

        _settings = _settings with
        {
            SaveDirectory = folder.Path
        };

        await RefreshPreviewAsync();
    }

    private void OnOpenLocalPreviewClicked(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_localPreviewAddress))
        {
            SetStatus("本地预览地址尚未启用");
            return;
        }

        Process.Start(new ProcessStartInfo
        {
            FileName = _localPreviewAddress,
            UseShellExecute = true
        });
    }

    private async void OnCopyLocalPreviewClicked(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_localPreviewAddress))
        {
            SetStatus("当前没有可复制的本地预览地址");
            return;
        }

        var package = new DataPackage();
        package.SetText(_localPreviewAddress);
        Clipboard.SetContent(package);
        await ShowToastAsync("本地预览地址已复制");
    }

    private void OnOpenSaveDirectoryClicked(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_settings.SaveDirectory) || !Directory.Exists(_settings.SaveDirectory))
        {
            SetStatus("保存位置不存在，无法打开", isError: true);
            return;
        }

        Process.Start(new ProcessStartInfo
        {
            FileName = "explorer.exe",
            Arguments = _settings.SaveDirectory,
            UseShellExecute = true
        });
    }

    private async void OnStartClicked(object sender, RoutedEventArgs e)
    {
        if (_isCaptureRunning)
        {
            await StopActiveSessionAsync();
            return;
        }

        var mode = GetSelectedMode();
        var target = await ResolveTargetForExecutionAsync();
        if (target is null)
        {
            SetStatus("已取消区域选择");
            return;
        }

        if (mode == CaptureMode.Streaming)
        {
            try
            {
                var streamingOptions = new StreamingOptions(
                    _settings.DefaultAudioMode,
                    _settings.DefaultVideoQuality,
                    _settings.DefaultFrameRateMode,
                    _settings.IncludeCursor,
                    _settings.DefaultStreamDelayMode);

                var session = await _streamingService.StartAsync(streamingOptions);
                await _streamingSessionService.StartAsync(target, streamingOptions, session);

                _localPreviewAddress = $"http://127.0.0.1:{session.Port}/";
                UpdateLocalPreviewAddress();
                _isCaptureRunning = true;
                BeginElapsedTimer();
                UpdatePrimaryActionButton();
                SetStatus("推流中，可在本地预览页查看共享地址和直播码");
                _ = ShowToastAsync("推流已启动，请从本地预览页复制共享地址或直播码");
            }
            catch (Exception ex)
            {
                await _streamingSessionService.StopAsync();
                await _streamingService.StopAsync();
                _localPreviewAddress = null;
                UpdateLocalPreviewAddress();
                _isCaptureRunning = false;
                EndElapsedTimer();
                UpdatePrimaryActionButton();
                SetStatus($"推流启动失败：{ex.Message}", isError: true);
            }

            return;
        }

        if (mode == CaptureMode.Screenshot)
        {
            try
            {
                var screenshot = target.Kind == CaptureTargetKind.Window && target.WindowHandle != 0
                    ? await CaptureWindowScreenshotAsync(target)
                    : await _screenshotService.CaptureAsync(target, new ScreenshotOptions(
                        _settings.SaveDirectory,
                        _settings.ScreenshotFormat));

                SetStatus("截图完成");
                _ = ShowToastAsync($"截图已保存到 {Path.GetFileName(screenshot.FilePath)}");
            }
            catch (Exception ex)
            {
                SetStatus($"截图失败：{ex.Message}", isError: true);
            }

            return;
        }

        try
        {
            var session = await _recordingSessionService.StartAsync(target, new RecordingOptions(
                _settings.SaveDirectory,
                _settings.DefaultAudioMode,
                _settings.DefaultVideoQuality,
                _settings.DefaultFrameRateMode,
                _settings.IncludeCursor));

            _isCaptureRunning = true;
            BeginElapsedTimer();
            UpdatePrimaryActionButton();
            SetStatus("录制中");
            _ = ShowToastAsync($"录屏已开始：{Path.GetFileName(session.OutputPath)}");
        }
        catch (Exception ex)
        {
            _isCaptureRunning = false;
            EndElapsedTimer();
            UpdatePrimaryActionButton();
            SetStatus($"录制失败：{ex.Message}", isError: true);
        }
    }

    private async Task StopActiveSessionAsync()
    {
        await _streamingSessionService.StopAsync();
        await _streamingService.StopAsync();
        await _recordingSessionService.StopAsync();
        _localPreviewAddress = null;
        UpdateLocalPreviewAddress();
        _isCaptureRunning = false;
        EndElapsedTimer();
        UpdatePrimaryActionButton();
        SetStatus("已停止");
    }

    private async Task<ScreenshotResult> CaptureWindowScreenshotAsync(CaptureTargetDefinition target)
    {
        var appHwnd = WindowNative.GetWindowHandle(this);

        if (target.WindowHandle == appHwnd)
        {
            return await _screenshotService.CaptureAsync(target, new ScreenshotOptions(
                _settings.SaveDirectory,
                _settings.ScreenshotFormat));
        }

        ShowWindow(appHwnd, SwHide);

        try
        {
            _ = SetForegroundWindow(target.WindowHandle);
            await Task.Delay(180);

            return await _screenshotService.CaptureAsync(target, new ScreenshotOptions(
                _settings.SaveDirectory,
                _settings.ScreenshotFormat));
        }
        finally
        {
            ShowWindow(appHwnd, SwShow);
            Activate();
        }
    }

    private async Task<CaptureTargetDefinition?> ResolveTargetForExecutionAsync()
    {
        if (GetSelectedTargetKind() == CaptureTargetKind.Region)
        {
            return await _captureService.GetInteractiveRegionAsync();
        }

        return await ResolveTargetAsync();
    }

    private void SetStatus(string text, bool isSuccess = false, bool isError = false)
    {
        StatusText.Text = text;
        var brushKey = isError
            ? "AppDangerBrush"
            : isSuccess
                ? "AppSuccessBrush"
                : "AppTextPrimaryBrush";
        StatusText.Foreground = (Brush)Application.Current.Resources[brushKey];
    }

    private void UpdateLocalPreviewAddress()
    {
        var hasAddress = !string.IsNullOrWhiteSpace(_localPreviewAddress);
        LocalPreviewAddressText.Content = hasAddress ? _localPreviewAddress : "未启动";
        LocalPreviewAddressText.IsEnabled = hasAddress;
        CopyLocalPreviewButton.IsEnabled = hasAddress;
        if (_isUiReady)
        {
            SyncFlyoutControlsFromState();
        }
    }

    private void UpdateSegmentedHighlights(bool animated)
    {
        UpdateSegmentHighlight(
            ModeSegmentGrid,
            ModeSegmentHighlight,
            ModeSegmentHighlightTransform,
            GetModeSegmentIndex(),
            animated);

        UpdateSegmentHighlight(
            TargetSegmentGrid,
            TargetSegmentHighlight,
            TargetSegmentHighlightTransform,
            GetTargetSegmentIndex(),
            animated);
    }

    private int GetModeSegmentIndex()
    {
        if (RecordingModeRadio.IsChecked == true)
        {
            return 1;
        }

        if (StreamingModeRadio.IsChecked == true)
        {
            return 2;
        }

        return 0;
    }

    private int GetTargetSegmentIndex()
    {
        if (WindowTargetRadio.IsChecked == true)
        {
            return 1;
        }

        if (RegionTargetRadio.IsChecked == true)
        {
            return 2;
        }

        return 0;
    }

    private static void UpdateSegmentHighlight(
        Grid grid,
        Border highlight,
        TranslateTransform transform,
        int selectedIndex,
        bool animated)
    {
        if (grid.ActualWidth <= 0)
        {
            return;
        }

        const int segmentCount = 3;
        var segmentWidth = grid.ActualWidth / segmentCount;
        var targetX = segmentWidth * selectedIndex;

        highlight.Width = segmentWidth;

        if (!animated)
        {
            transform.X = targetX;
            return;
        }

        var storyboard = new Storyboard();
        var slideAnimation = new DoubleAnimation
        {
            To = targetX,
            Duration = new Duration(TimeSpan.FromMilliseconds(180)),
            EnableDependentAnimation = true
        };

        Storyboard.SetTarget(slideAnimation, transform);
        Storyboard.SetTargetProperty(slideAnimation, "X");
        storyboard.Children.Add(slideAnimation);
        storyboard.Begin();
    }

    private static string GetAudioModeText(AudioMode mode) => mode switch
    {
        AudioMode.None => "关闭",
        AudioMode.Microphone => "麦克风",
        AudioMode.System => "系统声音",
        AudioMode.Mixed => "麦克风 + 系统声音",
        _ => "未知"
    };

    private static string GetVideoQualityText(VideoQuality quality) => quality switch
    {
        VideoQuality.Standard => "标准",
        VideoQuality.High => "高质量",
        VideoQuality.NearLossless => "近无损",
        _ => "未知"
    };

    private static string GetFrameRateText(FrameRateMode frameRateMode) => frameRateMode switch
    {
        FrameRateMode.Fps30 => "30 FPS",
        FrameRateMode.Fps60 => "60 FPS",
        FrameRateMode.MatchDisplay => "跟随屏幕",
        _ => "未知"
    };

    private static string GetImageFormatText(ImageFileFormat format) => format switch
    {
        ImageFileFormat.Png => "PNG",
        ImageFileFormat.Jpg => "JPG",
        _ => "未知"
    };

    private static string GetStreamDelayText(StreamDelayMode mode) => mode switch
    {
        StreamDelayMode.ZeroLatency => "无延迟",
        StreamDelayMode.Delay5Seconds => "5 秒",
        StreamDelayMode.Delay10Seconds => "10 秒",
        _ => "未知"
    };

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(nint hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(nint hWnd, int nCmdShow);
}
