// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Models.Constants;
using BiliCopilot.UI.Toolkits;
using BiliCopilot.UI.ViewModels.Core;
using Microsoft.Extensions.Logging;
using Microsoft.UI;
using Richasy.BiliKernel.Models;
using Richasy.Danmaku;
using Richasy.Danmaku.Enums;
using Richasy.Danmaku.Legacy;
using Richasy.Danmaku.Models;
using System.ComponentModel;

namespace BiliCopilot.UI.Controls.Danmaku;

/// <summary>
/// 视频弹幕面板.
/// </summary>
public sealed partial class VideoDanmakuPanel : DanmakuControlBase
{
    private int _lastProgress;
    private bool _isDisposed;
    private DanmakuFrostMaster? _danmakuMaster;
    private DanmakuRenderer? _danmakuRenderer;

    public VideoDanmakuPanel() => InitializeComponent();

    /// <inheritdoc/>
    protected override void OnControlLoaded()
    {
        if (ViewModel is null)
        {
            return;
        }

        _isDisposed = false;
        ReloadRenderer();
        ResetDanmakuStyle();
    }

    private void ReloadRenderer()
    {
        // 重新加载时必须重建渲染器：卸载阶段已经 Close/Dispose 掉旧实例，
        // 旧代码只判断 null 不重建，会导致“关闭播放窗口再打开后弹幕消失”。
        var type = SettingsToolkit.ReadLocalSetting(Models.Constants.SettingNames.DanmakuRenderer, DanmakuRendererType.Win2D);
        if (type == DanmakuRendererType.DirectX)
        {
            if (_danmakuRenderer is null)
            {
                _danmakuRenderer = new DanmakuRenderer(RootGrid, this.Get<ILogger<DanmakuRenderer>>());
            }
        }
        else if (_danmakuMaster is null)
        {
            _danmakuMaster = new DanmakuFrostMaster(RootGrid);
        }
    }

    /// <summary>
    /// 主动释放渲染器.
    /// 播放窗口是 DesktopWindowXamlSource 托管的独立窗口，关闭时子控件不一定收到 Unloaded，
    /// 旧代码因此泄漏了 15 个 Win2D 渲染器（历史日志 392 次创建 / 377 次关闭），
    /// 每个都带一个后台线程和 CanvasControl，长时间使用会持续吃内存并最终卡死。
    /// </summary>
    public void Close()
    {
        if (_isDisposed)
        {
            return;
        }

        _isDisposed = true;
        DisposeRenderers();
    }

    /// <inheritdoc/>
    protected override void OnControlUnloaded()
    {
        if (ViewModel is not null)
        {
            ViewModel.RequestClearDanmaku -= OnRequestClearDanmaku;
            ViewModel.ProgressChanged -= OnProgressChanged;
            ViewModel.PauseDanmaku -= OnPauseDanmaku;
            ViewModel.ResumeDanmaku -= OnResumeDanmaku;
            ViewModel.RequestResetStyle -= OnRequestResetStyle;
            ViewModel.ExtraSpeedChanged -= OnExtraSpeedChanged;
            ViewModel.RequestRedrawDanmaku -= OnRedrawDanmaku;
            ViewModel.RequestAddSingleDanmaku -= OnRequestAddSingleDanmaku;
            ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        }

        Close();
    }

    private void DisposeRenderers()
    {
        // 渲染器内部持有 Win2D CanvasControl 与后台线程，
        // 必须在 UI 线程同步释放，且释放后置空，避免下次加载复用已关闭的实例。
        try
        {
            _danmakuMaster?.Close();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Close danmaku master failed: {ex.Message}");
        }
        finally
        {
            _danmakuMaster = null;
        }

        try
        {
            _danmakuRenderer?.Dispose();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Dispose danmaku renderer failed: {ex.Message}");
        }
        finally
        {
            _danmakuRenderer = null;
        }

        RootGrid?.Children.Clear();
    }

    /// <inheritdoc/>
    protected override void OnViewModelChanged(DanmakuRenderViewModel? oldValue, DanmakuRenderViewModel? newValue)
    {
        if (oldValue is not null)
        {
            oldValue.RequestClearDanmaku -= OnRequestClearDanmaku;
            oldValue.ProgressChanged -= OnProgressChanged;
            oldValue.PauseDanmaku -= OnPauseDanmaku;
            oldValue.ResumeDanmaku -= OnResumeDanmaku;
            oldValue.RequestResetStyle -= OnRequestResetStyle;
            oldValue.ExtraSpeedChanged -= OnExtraSpeedChanged;
            oldValue.RequestRedrawDanmaku -= OnRedrawDanmaku;
            oldValue.RequestAddSingleDanmaku -= OnRequestAddSingleDanmaku;
            oldValue.PropertyChanged -= OnViewModelPropertyChanged;
        }

        if (newValue is null)
        {
            return;
        }

        newValue.RequestClearDanmaku += OnRequestClearDanmaku;
        newValue.ProgressChanged += OnProgressChanged;
        newValue.PauseDanmaku += OnPauseDanmaku;
        newValue.ResumeDanmaku += OnResumeDanmaku;
        newValue.RequestResetStyle += OnRequestResetStyle;
        newValue.ExtraSpeedChanged += OnExtraSpeedChanged;
        newValue.RequestRedrawDanmaku += OnRedrawDanmaku;
        newValue.RequestAddSingleDanmaku += OnRequestAddSingleDanmaku;
        newValue.PropertyChanged += OnViewModelPropertyChanged;

        // 延迟执行样式重置,避免在 Layout 期间触发重入
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (IsLoaded && !_isDisposed && ViewModel == newValue)
            {
                ResetDanmakuStyle();
            }
        });
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ViewModel.Renderer))
        {
            // 在 UI 线程上异步执行渲染器切换,避免重入问题
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                if (!IsLoaded || _isDisposed || ViewModel is null)
                {
                    return;
                }

                DisposeRenderers();
                ReloadRenderer();
                ResetDanmakuStyle();
                ViewModel.Redraw();
            });
        }
    }

    private void OnRequestAddSingleDanmaku(object? sender, string e)
    {
        if (_isDisposed)
        {
            return;
        }

        var location = SettingsToolkit.ReadLocalSetting(Models.Constants.SettingNames.DanmakuLocation, DanmakuLocation.Scroll);
        var color = AppToolkit.HexToColor(SettingsToolkit.ReadLocalSetting(Models.Constants.SettingNames.DanmakuColor, Microsoft.UI.Colors.White.ToString()));
        var isStandardSize = SettingsToolkit.ReadLocalSetting(Models.Constants.SettingNames.IsDanmakuStandardSize, true);
        var model = new DanmakuItem
        {
            StartMs = Convert.ToUInt32(_lastProgress * 1000),
            Mode = (DanmakuMode)((int)location),
            TextColor = color,
            BaseFontSize = isStandardSize ? 20 : 24,
            Text = e,
            HasOutline = true,
            HasBorder = true
        };

        _danmakuMaster?.AddRealtimeDanmaku(model, true);
        _danmakuRenderer?.AddRealtimeDanmaku(model, true);
    }

    private void OnRequestClearDanmaku(object? sender, EventArgs e)
    {
        if (_isDisposed)
        {
            return;
        }

        if (ViewModel is not null && ViewModel.IsShowDanmaku)
        {
            _lastProgress = 0;
        }

        _danmakuMaster?.Clear();
        _danmakuRenderer?.Clear();
    }

    private void OnRequestResetStyle(object? sender, EventArgs e)
    {
        if (!_isDisposed)
        {
            ResetDanmakuStyle();
        }
    }

    private void OnExtraSpeedChanged(object? sender, EventArgs e)
    {
        if (!_isDisposed)
        {
            ResetSpeed();
        }
    }

    private void OnProgressChanged(object? sender, int e)
    {
        _lastProgress = e;
        UpdateDanmakuTime(e);
    }

    private void OnResumeDanmaku(object? sender, EventArgs e)
    {
        if (_isDisposed)
        {
            return;
        }

        _danmakuRenderer?.Resume();
        _danmakuMaster?.Resume();
    }

    private void OnPauseDanmaku(object? sender, EventArgs e)
    {
        if (_isDisposed)
        {
            return;
        }

        _danmakuRenderer?.Pause();
        _danmakuMaster?.Pause();
    }

    private void OnRedrawDanmaku(object? sender, EventArgs e)
    {
        if (!_isDisposed)
        {
            Redraw();
        }
    }

    private void ResetDanmakuStyle()
    {
        if (_isDisposed || ViewModel is null)
        {
            return;
        }

        if (!ViewModel.IsShowDanmaku)
        {
            _danmakuRenderer?.Pause();
            _danmakuMaster?.Pause();
        }

        // Danmaku.Core 的 Win2D 渲染器对越界参数非常敏感：
        // 滚动区域比例 <= 0、字号缩放 <= 0、速度 <= 0 都会在 RenderDanmakuItem 里抛
        // “Value does not fall within the expected range.”（历史日志里一天刷了 7000+ 条）。
        // 这里统一做钳制，避免用户把滑块拉到边界后弹幕整条消失。
        var area = Math.Clamp(ViewModel.DanmakuArea, 0.05d, 1d);
        var fontSize = Math.Clamp(ViewModel.DanmakuFontSize, 0.5d, 2.5d);
        var opacity = Math.Clamp(ViewModel.DanmakuOpacity, 0d, 1d);
        var outline = Math.Clamp(ViewModel.OutlineSize, 0d, 10d);
        var fontFamily = string.IsNullOrWhiteSpace(ViewModel.DanmakuFontFamily) ? "Segoe UI" : ViewModel.DanmakuFontFamily;

        if (_danmakuMaster != null)
        {
            _danmakuMaster.SetRollingDensity(-1);
            _danmakuMaster.SetOpacity(opacity);
            _danmakuMaster.SetBorderColor(Colors.Gray);
            _danmakuMaster.SetRollingAreaRatio(Math.Max(1, Convert.ToInt32(area * 10)));
            _danmakuMaster.SetDanmakuFontSizeOffset(fontSize);
            _danmakuMaster.SetFontFamilyName(fontFamily);
            _danmakuMaster.SetIsTextBold(ViewModel.IsDanmakuBold);
            _danmakuMaster.SetDanmakuEnabledType(ViewModel.IsRollingEnabled, ViewModel.IsTopEnabled, ViewModel.IsBottomEnabled);
            _danmakuMaster.SetOutlineSize(outline);
        }

        if (_danmakuRenderer != null)
        {
            var config = DanmakuConfiguration.CreateDefault();
            config.TextOpacity = opacity;
            config.FontSizeScale = fontSize;
            config.RollingAreaRatio = (float)area;
            config.FontFamilyName = fontFamily;
            config.IsTextBold = ViewModel.IsDanmakuBold;
            config.OutlineSize = outline;

            _danmakuRenderer.SetDanmakuEnabledType(ViewModel.IsRollingEnabled, ViewModel.IsTopEnabled, ViewModel.IsBottomEnabled);
            _danmakuRenderer.UpdateConfiguration(config);
        }

        ResetSpeed();
    }

    private void ResetSpeed()
    {
        if (_isDisposed || ViewModel is null)
        {
            return;
        }

        var speed = Math.Clamp(ViewModel.DanmakuSpeed, 0.1d, 2d);
        var extra = ViewModel.ExtraSpeed <= 0 ? 1d : ViewModel.ExtraSpeed;
        var finalSpeed = Math.Clamp(speed * 5 * extra, 0.1d, 30d);
        _danmakuMaster?.SetRollingSpeed(finalSpeed);
        _danmakuRenderer?.UpdateConfiguration(new DanmakuConfiguration { RollingSpeedBase = (float)finalSpeed });
    }

    private async void Redraw()
    {
        if (!IsLoaded || _isDisposed || ViewModel is null)
        {
            return;
        }

        try
        {
            // 旧代码在任一渲染器为空时固定等待 500ms，切源/切集时会被放大成明显的卡顿。
            // 这里改为：真的还没有任何渲染器时才等待，并且等到后就绪立即继续。
            if (_danmakuRenderer is null && _danmakuMaster is null)
            {
                await Task.Delay(300);
                if (!IsLoaded || _isDisposed)
                {
                    return;
                }
            }

            var danmakus = ViewModel?.GetCachedDanmakus();
            if (danmakus is null)
            {
                return;
            }

            // 确保在 UI 线程空闲时执行弹幕绘制
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                if (!IsLoaded || _isDisposed || ViewModel is null)
                {
                    return;
                }

                try
                {
                    if (danmakus.Count > 0)
                    {
                        var list = BilibiliDanmakuParser.GetDanmakuList(danmakus, true);
                        _danmakuMaster?.SetDanmakuList(list);
                        _danmakuRenderer?.SetDanmakuList(list);
                    }

                    UpdateDanmakuTime(_lastProgress);
                    ResetDanmakuStyle();

                    if (!ViewModel.IsPaused)
                    {
                        _danmakuRenderer?.Resume();
                        _danmakuMaster?.Resume();
                    }
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"Redraw danmaku failed: {ex.Message}");
                }
            });
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Redraw scheduling failed: {ex.Message}");
        }
    }

    private void UpdateDanmakuTime(double pos)
    {
        if (_isDisposed || pos < 0 || double.IsNaN(pos))
        {
            return;
        }

        var ms = Convert.ToUInt32(Math.Max(0, pos) * 1000);
        _danmakuRenderer?.UpdateTime(ms);
        _danmakuMaster?.UpdateTime(ms);
    }
}
