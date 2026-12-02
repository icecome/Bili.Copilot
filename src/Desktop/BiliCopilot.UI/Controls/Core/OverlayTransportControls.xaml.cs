// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Toolkits;
using BiliCopilot.UI.ViewModels.Core;
using Richasy.MpvKernel.Core.Enums;

namespace BiliCopilot.UI.Controls.Core;

public sealed partial class OverlayTransportControls : PlayerControlBase
{
    public static readonly DependencyProperty LeftElementProperty =
        DependencyProperty.Register(nameof(LeftElement), typeof(object), typeof(OverlayTransportControls), new PropertyMetadata(default));

    public static readonly DependencyProperty ProgressBarVisibleProperty =
        DependencyProperty.Register(nameof(ProgressBarVisible), typeof(bool), typeof(OverlayTransportControls), new PropertyMetadata(true));

    public static readonly DependencyProperty IsSkipButtonsVisibleProperty =
        DependencyProperty.Register(nameof(IsSkipButtonsVisible), typeof(bool), typeof(OverlayTransportControls), new PropertyMetadata(true));

    private readonly List<double> _speedChangeList = [];
    private readonly List<double> _progressChangeList = [];
    private readonly DispatcherTimer _speedChangeTimer;
    private readonly DispatcherTimer _progressChangeTimer;
    private bool _isFirstChangeVolume = true;

    public OverlayTransportControls()
    {
        InitializeComponent();
        _speedChangeTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(0.5) };
        _progressChangeTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(0.5) };
        _speedChangeTimer.Tick += OnSpeedChangeTick;
        _progressChangeTimer.Tick += OnProgressChangeTick;
    }

    public object LeftElement
    {
        get => (object)GetValue(LeftElementProperty);
        set => SetValue(LeftElementProperty, value);
    }

    public bool ProgressBarVisible
    {
        get => (bool)GetValue(ProgressBarVisibleProperty);
        set => SetValue(ProgressBarVisibleProperty, value);
    }

    public bool IsSkipButtonsVisible
    {
        get => (bool)GetValue(IsSkipButtonsVisibleProperty);
        set => SetValue(IsSkipButtonsVisibleProperty, value);
    }

    protected override void OnControlLoaded()
    {
        BalanceLeftRightWidth();
    }

    protected override void OnViewModelChanged(PlayerViewModel? oldValue, PlayerViewModel? newValue)
    {
        if (oldValue != null)
        {
            oldValue.ProgressChanged -= OnViewModelProgressChanged;
        }

        if (newValue != null)
        {
            newValue.ProgressChanged += OnViewModelProgressChanged;
        }
    }

    protected override void OnControlUnloaded()
    {
        _speedChangeTimer?.Stop();
        _progressChangeTimer?.Stop();

        if (_speedChangeTimer != null)
        {
            _speedChangeTimer.Tick -= OnSpeedChangeTick;
        }

        if (_progressChangeTimer != null)
        {
            _progressChangeTimer.Tick -= OnProgressChangeTick;
        }

        ViewModel.ProgressChanged -= OnViewModelProgressChanged;
        SubtitleRepeater?.ItemsSource = null;
    }

#pragma warning disable CA1822
    private FluentIcons.Common.Symbol GetPlayPauseSymbol(MpvPlayerState state)
        => state == MpvPlayerState.Playing ? FluentIcons.Common.Symbol.Pause : FluentIcons.Common.Symbol.Play;

    private FluentIcons.Common.Symbol GetCompactOverlaySymbol(bool isCompactOverlay)
        => isCompactOverlay ? FluentIcons.Common.Symbol.ContractDownLeft : FluentIcons.Common.Symbol.ContractUpRight;

    private FluentIcons.Common.Symbol GetFullScreenSymbol(bool isFullScreen)
        => isFullScreen ? FluentIcons.Common.Symbol.FullScreenMinimize : FluentIcons.Common.Symbol.FullScreenMaximize;

    private bool IsPlayPauseEnabled(MpvPlayerState state)
        => state is MpvPlayerState.Playing or MpvPlayerState.Paused or MpvPlayerState.End;

    private string GetPlayPauseTip(bool isPlaying)
        => isPlaying ? ResourceToolkit.GetLocalizedString(Models.Constants.StringNames.Pause) : ResourceToolkit.GetLocalizedString(Models.Constants.StringNames.Play);

    private bool IsLoading(MpvPlayerState state, bool isLoading)
        => state is MpvPlayerState.Seeking or MpvPlayerState.Buffering || isLoading;

    private string GetTimeText(double seconds)
        => TimeSpan.FromSeconds(seconds).ToString(@"hh\:mm\:ss");

    private string GetSpeedText(double speed)
        => $"{ResourceToolkit.GetLocalizedString(Models.Constants.StringNames.PlaybackRate)}: {Math.Round(speed, 2)}x";

    private string GetCompactOverlayTip(bool isCompactOverlay)
        => isCompactOverlay ? ResourceToolkit.GetLocalizedString(Models.Constants.StringNames.ExitCompactOverlay) : ResourceToolkit.GetLocalizedString(Models.Constants.StringNames.EnterCompactOverlay);

    private string GetFullScreenTip(bool isFullScreen)
        => isFullScreen ? ResourceToolkit.GetLocalizedString(Models.Constants.StringNames.ExitFullScreen) : ResourceToolkit.GetLocalizedString(Models.Constants.StringNames.EnterFullScreen);

    private void OnViewModelProgressChanged(object? sender, double e)
    {
        if (_progressChangeList.Count > 0)
        {
            return;
        }

        if (ProgressSlider.Maximum != ViewModel.Player.Duration)
        {
            ProgressSlider.Maximum = ViewModel.Player.Duration;
        }

        if (ProgressSlider.Value != e && !double.IsNaN(e) && !double.IsInfinity(e))
        {
            ProgressSlider.Value = e;
        }
    }

    private async void OnPlayPauseButtonClick(object sender, RoutedEventArgs e)
    {
        // async void：任何未捕获异常都会直接终止进程。切集/关闭窗口时 mpv 客户端
        // 可能已被释放，此时 PauseAsync 会抛 ObjectDisposedException。
        try
        {
            if (ViewModel?.Player is null || ViewModel.Client is null)
            {
                return;
            }

            if (ViewModel.Player.PlaybackState is MpvPlayerState.Playing)
            {
                await ViewModel.RunClientCommandAsync(c => c.PauseAsync(), "Pause (transport control)");
            }
            else if (ViewModel.Player.PlaybackState is MpvPlayerState.Paused)
            {
                await ViewModel.RunClientCommandAsync(c => c.ResumeAsync(), "Resume (transport control)");
            }
            else if (ViewModel.Player.PlaybackState is MpvPlayerState.End)
            {
                await ViewModel.RunPlayerReplayAsync();
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Play/pause failed: {ex.Message}");
        }
    }

    private void OnProgressValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        var v = e.NewValue;
        if (ProgressSlider.Maximum != ViewModel.Player.Duration || !ViewModel.Player.IsPlaybackInitialized)
        {
            return;
        }

        if (Math.Abs(v - ViewModel.Player.Position) < 1.5)
        {
            return;
        }

        ChangingTimeBlock.Text = GetTimeText(v);
        ChangingTimeBlock.Visibility = Visibility.Visible;
        CommonPositionContainer.Visibility = Visibility.Collapsed;
        _progressChangeList.Add(v);
        _progressChangeTimer.Stop();
        _progressChangeTimer.Start();
    }

    private async void OnVolumeValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        try
        {
            var newValue = e.NewValue;
            if (ViewModel?.Client is null || ViewModel.Player?.IsPlaybackInitialized != true)
            {
                return;
            }

            if (_isFirstChangeVolume && (ViewModel.Player.Volume > 100 && newValue == 100))
            {
                await Task.Delay(400);
                ViewModel.Player.RaisePropertyChanged(nameof(ViewModel.Player.Volume));
                _isFirstChangeVolume = false;
                return;
            }

            if (Math.Abs(newValue - ViewModel.Player.Volume) < 1)
            {
                return;
            }

            await ViewModel.ChangeVolumeAsync(newValue);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Change volume failed: {ex.Message}");
        }
    }

    private void OnSpeedValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        var newValue = e.NewValue;
        CheckSpeedButtonState();
        if (ViewModel?.Client is null || ViewModel.Player?.IsPlaybackInitialized != true)
        {
            return;
        }

        if (Math.Abs(newValue - ViewModel.Player.PlaybackRate) < 0.03)
        {
            return;
        }

        _speedChangeList.Add(newValue);
        _speedChangeTimer.Stop();
        _speedChangeTimer.Start();
    }

    private void OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        var width = e.NewSize.Width;
        var miniWidth = ViewModel.IsDanmakuControlVisible ? 900 : 760;
        if (width < miniWidth)
        {
            VisualStateManager.GoToState(this, nameof(NarrowState), false);
        }
        else if (width < 1100)
        {
            VisualStateManager.GoToState(this, nameof(MediumState), false);
        }
        else if (width < 1280)
        {
            VisualStateManager.GoToState(this, nameof(BelowWideState), false);
        }
        else
        {
            VisualStateManager.GoToState(this, nameof(WideState), false);
        }

        BalanceLeftRightWidth();
    }

    private void BalanceLeftRightWidth()
    {
        var width = Math.Min(LeftHolderGrid.ActualWidth, RightPanel.ActualWidth);
        if (width == 0 && RightPanel.ActualWidth > 0)
        {
            width = RightPanel.ActualWidth;
        }

        if (width < 300 && LeftHolderGrid.ActualWidth > 300)
        {
            width = 300;
        }

        LeftPresenter.Width = width;
    }

    private async void OnSpeedChangeTick(object? sender, object e)
    {
        try
        {
            var lastSpeed = _speedChangeList.LastOrDefault();
            _speedChangeList.Clear();
            if (ViewModel?.Player is null || ViewModel.Client is null)
            {
                return;
            }

            if (Math.Abs(lastSpeed - ViewModel.Player.PlaybackRate) > 0.1)
            {
                await ViewModel.RunClientCommandAsync(c => c.SetSpeedAsync(lastSpeed), "Restore speed (transport control)");
                CheckSpeedButtonState();
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Speed change failed: {ex.Message}");
        }
        finally
        {
            _speedChangeList.Clear();
            _speedChangeTimer.Stop();
        }
    }

    private async void OnProgressChangeTick(object? sender, object e)
    {
        try
        {
            var lastProgress = _progressChangeList.LastOrDefault();
            _progressChangeList.Clear();
            if (ViewModel?.Player is null)
            {
                return;
            }

            if (Math.Abs(lastProgress - ViewModel.Player.Position) >= 1.5)
            {
                if (ViewModel.IsNextTipShown)
                {
                    ViewModel.HideNextTipCommand.Execute(default);
                }

                if (ViewModel.Player.PlaybackState is MpvPlayerState.End)
                {
                    await ViewModel.RunPlayerReplayAsync(lastProgress);
                }
                else if (ViewModel.Client is not null)
                {
                    await ViewModel.RunClientCommandAsync(c => c.SetCurrentPositionAsync(lastProgress), "Seek (transport control)");
                }
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Seek failed: {ex.Message}");
        }
        finally
        {
            _progressChangeList.Clear();
            _progressChangeTimer.Stop();
            ChangingTimeBlock.Text = string.Empty;
            ChangingTimeBlock.Visibility = Visibility.Collapsed;
            CommonPositionContainer.Visibility = Visibility.Visible;
        }
    }

    private void OnSubtitleFlyoutOpened(object sender, object e)
    {
        ViewModel.IsPopupVisible = true;
    }

    private void OnDisplayFlyoutClosed(object sender, object e)
    {
        ViewModel.IsPopupVisible = false;
        ViewModel.Danmaku.ResetStyle();
    }

    private void OnRightPanelSizeChanged(object sender, SizeChangedEventArgs e)
        => BalanceLeftRightWidth();

    private async void CheckSpeedButtonState()
    {
        if (ViewModel is null)
        {
            return;
        }

        try
        {
            await Task.Delay(300);
            var speed = ViewModel.Player?.PlaybackRate ?? 0;
            HalfSpeedButton.IsChecked = false;
            DefaultSpeedButton.IsChecked = false;
            OneTwoFiveSpeedButton.IsChecked = false;
            OneHalfSpeedButton.IsChecked = false;
            DoubleSpeedButton.IsChecked = false;
            TripleSpeedButton.IsChecked = false;
            if (Math.Abs(speed - 0.5) < 0.01)
            {
                HalfSpeedButton.IsChecked = true;
            }
            else if (Math.Abs(speed - 1) < 0.01)
            {
                DefaultSpeedButton.IsChecked = true;
            }
            else if (Math.Abs(speed - 1.25) < 0.01)
            {
                OneTwoFiveSpeedButton.IsChecked = true;
            }
            else if (Math.Abs(speed - 1.5) < 0.01)
            {
                OneHalfSpeedButton.IsChecked = true;
            }
            else if (Math.Abs(speed - 2) < 0.01)
            {
                DoubleSpeedButton.IsChecked = true;
            }
            else if (Math.Abs(speed - 3) < 0.01)
            {
                TripleSpeedButton.IsChecked = true;
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Check speed button state failed: {ex.Message}");
        }
    }

    private async void OnQuickSpeedButtonClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var speed = Convert.ToDouble((sender as FrameworkElement)?.Tag);
            _speedChangeList.Clear();
            _speedChangeTimer.Stop();
            if (ViewModel?.Player is null || ViewModel.Client is null)
            {
                return;
            }

            if (Math.Abs(speed - ViewModel.Player.PlaybackRate) > 0.1)
            {
                await ViewModel.RunClientCommandAsync(c => c.SetSpeedAsync(speed), "Set speed (transport control)");
            }
            else
            {
                CheckSpeedButtonState();
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Quick speed failed: {ex.Message}");
        }
    }

    private void OnFlyoutClosed(object sender, object e)
    {
        ViewModel.IsPopupVisible = false;
    }

    private void OnDisplayFlyoutOpened(object sender, object e)
    {
        ViewModel.IsPopupVisible = true;
    }

    private void OnDanmakuOptionsButtonClick(object sender, RoutedEventArgs e)
    {
        ViewModel.IsDanmakuOptionsVisible = !ViewModel.IsDanmakuOptionsVisible;
    }

    private void OnDanmakuOptionsClosed(TeachingTip sender, TeachingTipClosedEventArgs args)
    {
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (ViewModel.Window?.IsClosed != false)
            {
                return;
            }

            ViewModel.Danmaku.ResetStyle();
        });
    }
#pragma warning restore CA1822
}
