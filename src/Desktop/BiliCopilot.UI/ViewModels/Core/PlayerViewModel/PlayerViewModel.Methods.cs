// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Forms;
using BiliCopilot.UI.Models;
using BiliCopilot.UI.Models.Constants;
using BiliCopilot.UI.Resolvers;
using BiliCopilot.UI.Toolkits;
using BiliCopilot.UI.ViewModels.Items;
using Humanizer;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Richasy.BiliKernel.Bili.Media;
using Richasy.BiliKernel.Models.Media;
using Richasy.MpvKernel;
using Richasy.MpvKernel.Core;
using Richasy.MpvKernel.Core.Enums;
using Richasy.MpvKernel.Core.Models;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Windows.Media;
using Windows.Storage.Streams;

namespace BiliCopilot.UI.ViewModels.Core;

/// <summary>
/// 播放器视图模型.
/// </summary>
public sealed partial class PlayerViewModel
{
    /// <summary>
    /// 初始化播放器.
    /// </summary>
    /// <returns><see cref="Task"/>.</returns>
    private async Task InitializeInternalAsync()
    {
        if (Connector is null)
        {
            Connector = _snapshot.Type switch
            {
                BiliMediaType.Video => new VideoConnectorViewModel(this),
                BiliMediaType.Pgc => new PgcConnectorViewModel(this),
                _ => default,
            };

            if (Connector != null)
            {
                Connector.PlaylistInitialized += OnConnectorPlaylistInitialized;
                Connector.NewMediaRequest += OnConnectorNewMediaRequest;
                Connector.RequestOpenExtraPanel += OnRequestOpenExtraPanel;
                Connector.PropertiesUpdated += OnConnectorPropertiesUpdated;
            }
        }

        Subtitles.Clear();
        IsSubtitleEmpty = true;

        if (Client?.IsDisposed != false)
        {
            _nativeMp = new Windows.Media.Playback.MediaPlayer();
            _nativeMp.CommandManager.IsEnabled = false; // 禁用原生播放器的命令管理器.
            _smtc = _nativeMp.SystemMediaTransportControls;
            _smtc.IsEnabled = true; // 启用系统媒体控制.
            _smtc.IsPlayEnabled = true;
            _smtc.IsPauseEnabled = true;
            _smtc.ButtonPressed += OnSmtcButtonPressed;
            var gpuNames = AppToolkit.GetGpuNames();
            HasNvidiaGpu = gpuNames.Any(p => p.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase));
            var mpvPath = SettingsToolkit.ReadLocalSetting(SettingNames.CustomLibmpvPath, string.Empty);
            if (string.IsNullOrEmpty(mpvPath) || !File.Exists(mpvPath))
            {
                var architecture = RuntimeInformation.ProcessArchitecture;
                var identifier = architecture == Architecture.Arm64 ? "arm64" : "x64";
                mpvPath = Path.Combine(Package.Current.InstalledPath, "Assets", "libmpv", identifier, "libmpv-2.dll");
            }

            var configPath = string.Empty;
            var decodeType = SettingsToolkit.ReadLocalSetting(SettingNames.PreferDecode, PreferDecodeType.Auto);
            if (decodeType == PreferDecodeType.Custom)
            {
                configPath = await AppToolkit.EnsureMpvConfigExistAsync();
            }

            var options = new MpvInitializeOptions
            {
                UseConfig = false,
                LoadScripts = true,
            };
            var newClient = await MpvClient.CreateAsync(mpvPath, options, logger: logger);

            // CreateAsync 期间窗口可能已被销毁（切源与关闭竞态）。
            // 此时不能再启用新客户端，否则会泄漏一个无人释放的 mpv 实例。
            if (_isDisposed)
            {
                await newClient.DisposeAsync();
                return;
            }

            Client = newClient;
            ResetCommandGate(Client);
            Client.ErrorOccurred += OnClientErrorOccurred;
            Client.CacheStateChanged += OnClientCacheStateChanged;
            SetSubtitleDelaySecondsCommand.Execute(SubtitleDelaySeconds);

            await ApplyDecodeOptionsAsync(decodeType);

            await RunClientCommandAsync(c => c.SetMuteAsync(IsMute), "SetMute");

            if (!string.IsNullOrEmpty(configPath))
            {
                var configLines = await File.ReadAllLinesAsync(configPath);
                MaxVolume = 130;

                // 查找以 volume-max 开头的行，获取等号后面的数字值.
                var volumeMaxLine = Array.Find(configLines, line => line.TrimStart().StartsWith("volume-max", StringComparison.OrdinalIgnoreCase));
                if (volumeMaxLine != null)
                {
                    // 提取等号后的数字值（等号后可能跟着空格）.
                    var match = Regex.Match(volumeMaxLine, @"=\s*(\d+(\.\d+)?)");
                    if (match.Success && double.TryParse(match.Groups[1].Value, out var maxVolume))
                    {
                        MaxVolume = maxVolume;
                    }
                }

                await RunClientCommandAsync(c => c.SetConfigFileAsync(configPath), "SetConfigFile");
            }
            else
            {
                // 未使用自定义配置文件时，使用附加设置.
                var preferAudioChannelLayout = SettingsToolkit.ReadLocalSetting(SettingNames.PreferAudioChannelLayout, Richasy.MpvKernel.Core.Enums.AudioChannelLayoutType.Auto);
                if (preferAudioChannelLayout != AudioChannelLayoutType.Auto)
                {
                    if (preferAudioChannelLayout == AudioChannelLayoutType.Custom)
                    {
                        await RunClientCommandAsync(c => c.SetAudioChannelLayoutAsync(AudioChannelLayoutType.Custom, ["7.1", "5.1", "stereo"]), "SetAudioChannelLayout");
                    }
                    else
                    {
                        await RunClientCommandAsync(c => c.SetAudioChannelLayoutAsync(preferAudioChannelLayout), "SetAudioChannelLayout");
                    }
                }

                var cacheSize = SettingsToolkit.ReadLocalSetting(SettingNames.MaxCacheSize, 300d);
                var cacheSeconds = SettingsToolkit.ReadLocalSetting(SettingNames.MaxCacheSeconds, 360d);
                var backCacheSize = SettingsToolkit.ReadLocalSetting(SettingNames.MaxBackCacheSize, 0d);
                await RunClientCommandAsync(c => c.SetDemuxerMaxBytesAsync($"{Convert.ToInt32(cacheSize)}MiB"), "SetDemuxerMaxBytes");
                await RunClientCommandAsync(c => c.SetDemuxerReadheadSecondsAsync(Convert.ToInt32(cacheSeconds)), "SetDemuxerReadheadSeconds");
                if (Convert.ToInt32(backCacheSize) > 0)
                {
                    await RunClientCommandAsync(c => c.SetDemuxerMaxBackBytesAsync($"{Convert.ToInt32(backCacheSize)}MiB"), "SetDemuxerMaxBackBytes");
                }

                var useCacheOnDisk = SettingsToolkit.ReadLocalSetting(SettingNames.CacheOnDisk, false);
                await RunClientCommandAsync(c => c.SetCacheOnDiskAsync(useCacheOnDisk), "SetCacheOnDisk");
                if (useCacheOnDisk)
                {
                    var cacheDir = SettingsToolkit.ReadLocalSetting(SettingNames.CacheDir, string.Empty);
                    if (!string.IsNullOrEmpty(cacheDir) && Directory.Exists(cacheDir))
                    {
                        try
                        {
                            await RunClientCommandAsync(c => c.SetCacheDirAsync(cacheDir), "SetCacheDir");
                        }
                        catch
                        {
                        }
                    }
                }

                var profile = SettingsToolkit.ReadLocalSetting(SettingNames.MpvBuiltInProfile, MpvBuiltInProfile.HighQuality);
                if (profile != MpvBuiltInProfile.HighQuality)
                {
                    await RunClientCommandAsync(c => c.SetLoadAutoProfilesAsync(true), "SetLoadAutoProfiles");
                    await RunClientCommandAsync(c => c.SetBuiltInProfileAsync(profile.ToString().ToLowerInvariant()), "SetBuiltInProfile");
                }

                var hrSeek = SettingsToolkit.ReadLocalSetting(SettingNames.HrSeek, HrSeekType.Default);
                await RunClientCommandAsync(c => c.SetHrSeekAsync(hrSeek), "SetHrSeek");

                MaxVolume = SettingsToolkit.ReadLocalSetting(SettingNames.MaxVolume, 100d);
                await RunClientCommandAsync(c => c.SetMaxVolumeAsync(Convert.ToInt32(MaxVolume)), "SetMaxVolume");

                var audioExclusive = SettingsToolkit.ReadLocalSetting(SettingNames.AudioExclusiveEnabled, false);
                await RunClientCommandAsync(c => c.SetAudioExclusiveAsync(audioExclusive), "SetAudioExclusive");
            }

            var logLevel = SettingsToolkit.ReadLocalSetting(SettingNames.MpvLogLevel, MpvLogLevel.Warn);
            await RunClientCommandAsync(c => c.SetLogLevelAsync(logLevel), "SetLogLevel");
            await RunClientCommandAsync(c => c.UseIdleAsync(true), "UseIdle");
            await RunClientCommandAsync(c => c.UseKeepOpenAsync(true), "UseKeepOpen");
            await RunClientCommandAsync(c => c.SetTlsVerifyAsync(false), "SetTlsVerify");
            await RunClientCommandAsync(c => c.SetAutoCreatePlaylistAsync(AutoCreatePlaylistKind.No), "SetAutoCreatePlaylist");
        }

        if (_rightKeyLongPressTimer == null)
        {
            _rightKeyLongPressTimer = queue.CreateTimer();
            _rightKeyLongPressTimer.Interval = TimeSpan.FromMilliseconds(RightKeyLongPressDelay);
            _rightKeyLongPressTimer.Tick += OnRightKeyLongPressTimerTick;
        }

        if (_tripleTimer == null)
        {
            _tripleTimer = queue.CreateTimer();
            _tripleTimer.Interval = TimeSpan.FromSeconds(0.2);
            _tripleTimer.Tick += OnTripleTimerTick;
        }
    }

    private void OnRightKeyLongPressTimerTick(DispatcherQueueTimer sender, object args)
    {
        if (_isRightKeyDown && !_isRightKeyTripleSpeed)
        {
            _isRightKeyTripleSpeed = true;
            TripleSpeedCommand.Execute(default);
        }

        _rightKeyLongPressTimer?.Stop();
    }

    private void OnTripleTimerTick(DispatcherQueueTimer sender, object args)
    {
        // 检查鼠标左键是否在按，同时检查键盘右方向键是否在按.
        var isLeftMouseClick = (PInvoke.GetAsyncKeyState(0x01) & 0x8000) != 0;
        var isRightArrowKeyPressed = (PInvoke.GetAsyncKeyState(0x27) & 0x8000) != 0;
        if (IsHoldingSpeedChanging && !isLeftMouseClick && !isRightArrowKeyPressed && !IsTouching)
        {
            RestoreSpeedCommand.Execute(default);
        }
    }

    private void OnConnectorPropertiesUpdated(object? sender, PlayerInformationUpdatedEventArgs e)
    {
        var updater = _smtc!.DisplayUpdater;
        //updater.AppMediaId = GetSnapshotItemId();
        updater.Type = MediaPlaybackType.Video;
        updater.VideoProperties.Title = e.Title;
        updater.VideoProperties.Subtitle = e.Subtitle;
        if (e.Cover is RandomAccessStreamReference streamRef)
        {
            updater.Thumbnail = streamRef;
        }
        else if (e.Cover is Uri uri)
        {
            updater.Thumbnail = RandomAccessStreamReference.CreateFromUri(uri);
        }
        else
        {
            updater.Thumbnail = null;
        }

        updater.Update();
    }

    private void OnSmtcButtonPressed(SystemMediaTransportControls sender, SystemMediaTransportControlsButtonPressedEventArgs args)
    {
        queue.TryEnqueue(() =>
        {
            if (args.Button is SystemMediaTransportControlsButton.Play or SystemMediaTransportControlsButton.Pause)
            {
                PlayPauseCommand.Execute(default);
            }
            else if (args.Button == SystemMediaTransportControlsButton.Next && IsNextButtonEnabled)
            {
                PlayNextCommand.Execute(default);
            }
            else if (args.Button == SystemMediaTransportControlsButton.Previous && IsPrevButtonEnabled)
            {
                PlayPreviousCommand.Execute(default);
            }
        });
    }

    private void OnClientCacheStateChanged(object? sender, MpvCacheStateEventArgs e)
        => CacheStateChanged?.Invoke(this, e);

    private async void OnClientErrorOccurred(object? sender, MpvError e)
    {
        // 这是 async void 事件处理，任何未捕获异常都会直接终结进程。
        // 旧代码在 Player 尚未创建（例如 Client 创建后、Player 初始化前报错）时会 NRE，
        // 表现为“开始播放就闪退”，这里全部加保护。
        if (_isDisposed)
        {
            return;
        }

        if (e == MpvError.TlsError)
        {
            if (!_isTlsFailed)
            {
                _isTlsFailed = true;
            }

            return;
        }

        if (Player is null)
        {
            return;
        }

        if (Player.Duration < 1 && !_isBroken)
        {
            _isBroken = true;
            try
            {
                await RunPlayerReplayAsync();
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Replay after mpv error failed.");
            }

            return;
        }

        queue.TryEnqueue(() =>
        {
            if (_isDisposed || Player is null)
            {
                return;
            }

            var errorContent = e switch
            {
                MpvError.Nomem => ResourceToolkit.GetLocalizedString(StringNames.MpvErrorNoMemory),
                MpvError.Uninitialized => ResourceToolkit.GetLocalizedString(StringNames.MpvErrorUninitialized),
                MpvError.LoadingFailed => ResourceToolkit.GetLocalizedString(StringNames.MpvErrorLoadingFailed),
                MpvError.AoInitFailed => ResourceToolkit.GetLocalizedString(StringNames.MpvErrorAudioFailed),
                MpvError.VoInitFailed => ResourceToolkit.GetLocalizedString(StringNames.MpvErrorVideoFailed),
                MpvError.NothingToPlay => ResourceToolkit.GetLocalizedString(StringNames.MpvErrorNotingToPlay),
                MpvError.UnknownFormat => ResourceToolkit.GetLocalizedString(StringNames.MpvErrorUnknownFormat),
                MpvError.Unsupported => ResourceToolkit.GetLocalizedString(StringNames.MpvErrorUnsupported),
                _ => default,
            };

            if (!string.IsNullOrEmpty(errorContent) && (Player.Duration < 1 || e == MpvError.PassthroughFormatUnsupported))
            {
                ErrorMessage = errorContent;
            }
            else
            {
                WarningOccurred?.Invoke(this, ResourceToolkit.GetLocalizedString(StringNames.MpvErrorGeneric));
            }

            CheckBlackBackgroundVisible();
        });
    }

    /// <summary>
    /// 在闸门保护下向 mpv 客户端发送命令.
    /// MpvClient 的内部方法会在 ThreadPool 线程调用本机 mpv_set_property，若此时
    /// DisposeAsync 释放了 mpv 句柄，本机层会发生 0xc0000005 访问冲突，
    /// 该异常无法被托管代码捕获，进程直接退出。命令进入时捕获当前 Client 的闸门（代际），
    /// Dispose 关闭同一个闸门并等待在途命令退出后才释放句柄。
    /// </summary>
    internal async Task RunClientCommandAsync(Func<MpvClient, Task> command, string? commandName = null, bool suppressError = false, bool throwOnError = false)
    {
        var gate = TryEnterCommandGate();
        if (gate is null)
        {
            return;
        }

        try
        {
            var client = gate.Client;
            if (client.IsDisposed)
            {
                return;
            }

            try
            {
                await command(client);
            }
            catch (Exception ex) when (suppressError)
            {
                // 部分命令（如切换源前的 Pause/Stop）失败无需打扰用户。
                logger.LogDebug(ex, "mpv command {Command} failed before disposal.", commandName);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "mpv command {Command} failed.", commandName);
                // 解码配置等场景依赖异常触发回退逻辑，这里有选择地重新抛出。
                // 重新抛出发生在 gate.Exit() 之前，finally 仍会执行，不影响闸门排空。
                if (throwOnError)
                {
                    throw;
                }
            }
        }
        finally
        {
            gate.Exit();
        }
    }

    /// <summary>
    /// 在闸门保护下向 mpv 客户端发送有返回值的命令.
    /// </summary>
    internal async Task<T?> RunClientCommandAsync<T>(Func<MpvClient, Task<T>> command, string? commandName = null)
    {
        var gate = TryEnterCommandGate();
        if (gate is null)
        {
            return default;
        }

        try
        {
            var client = gate.Client;
            if (client.IsDisposed)
            {
                return default;
            }

            try
            {
                return await command(client);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "mpv command {Command} failed.", commandName);
                return default;
            }
        }
        finally
        {
            gate.Exit();
        }
    }

    /// <summary>
    /// 在闸门保护下执行 Player 级操作（如 ReplayAsync）.
    /// 经 IL 反汇编确认 MpvPlayer.ReplayAsync 内部会调用 MpvClient.PlayAsync / ResumeAsync
    /// 直接操作 mpv 句柄。若不与 Dispose 同步，同样会产生与直接命令相同的 0xc0000005。
    /// 这里复用客户端闸门：整个 Player 操作期间 in-flight 计数不为 0，
    /// Dispose 会等待此操作（含其内部 Client 调用）完成后才释放句柄。
    /// </summary>
    internal async Task RunPlayerCommandAsync(Func<Task> command, string? commandName = null, bool throwOnError = false)
    {
        var gate = TryEnterCommandGate();
        if (gate is null)
        {
            return;
        }

        try
        {
            if (gate.Client.IsDisposed)
            {
                return;
            }

            try
            {
                await command();
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "player command {Command} failed.", commandName);
                if (throwOnError)
                {
                    throw;
                }
            }
        }
        finally
        {
            gate.Exit();
        }
    }

    /// <summary>
    /// 在闸门保护下重播当前媒体.
    /// </summary>
    internal Task RunPlayerReplayAsync(double? position = null)
        => RunPlayerCommandAsync(() => Player.ReplayAsync(position), "Replay", throwOnError: true);

    /// <summary>
    /// 原子地捕获当前闸门并进入；返回 null 表示客户端已释放或闸门已关闭。
    /// </summary>
    private ClientGate? TryEnterCommandGate()
    {
        ClientGate? gate;
        lock (_clientGateSync)
        {
            gate = _currentClientGate;
        }

        return gate is not null && gate.TryEnter() ? gate : null;
    }

    /// <summary>
    /// 新建 Client 时创建新的代际闸门；旧闸门若仍有在途命令，由旧的 Dispose 流程负责。
    /// </summary>
    private void ResetCommandGate(MpvClient client)
    {
        lock (_clientGateSync)
        {
            _currentClientGate = new ClientGate(client);
        }
    }

    /// <summary>
    /// 关闭当前闸门，返回该闸门（代际快照，不受后续 Reset 影响）。
    /// </summary>
    private ClientGate? CloseCommandGate()
    {
        ClientGate? gate;
        lock (_clientGateSync)
        {
            gate = _currentClientGate;
            _currentClientGate = null;
        }

        gate?.Close();
        return gate;
    }

    /// <summary>
    /// 应用解码配置，并对 Windows 10 做降级.
    /// Windows 10 上 gpu-next / d3d12va / vulkan 组合在部分老驱动上会直接让渲染线程崩溃，
    /// 表现为“播放几秒卡死，然后进程退出”，这里按系统版本做保守选择。
    /// </summary>
    private async Task ApplyDecodeOptionsAsync(PreferDecodeType decodeType)
    {
        if (Client is null)
        {
            return;
        }

        // Windows 10：d3d12va 与 windows-vulkan 在旧驱动上极不稳定，强制回落到 d3d11va。
        if (!WindowsCompatibility.IsWindows11OrGreater)
        {
            if (decodeType is PreferDecodeType.Auto or PreferDecodeType.D3D12 or PreferDecodeType.Vulkan or PreferDecodeType.NVDEC)
            {
                logger.LogInformation(
                    "Windows 10 detected (build {Build}), fallback decode to D3D11VA. Requested: {Decode}.",
                    WindowsCompatibility.BuildNumber,
                    decodeType);
                decodeType = PreferDecodeType.D3D11;
            }
        }

        try
        {
            switch (decodeType)
            {
                // 解码配置命令抛错时必须让外层 catch 触发软件解码回退，
                // 因此这些调用显式传 throwOnError: true（默认 false 的行为不变）。
                case PreferDecodeType.Auto:
                    await RunClientCommandAsync(c => c.SetVideoOutputAsync(VideoOutputType.GpuNext), "SetVideoOutput", throwOnError: true);
                    await RunClientCommandAsync(c => c.SetGpuApiAsync(GpuApiType.D3D11), "SetGpuApi", throwOnError: true);
                    await RunClientCommandAsync(c => c.SetGpuContextAsync(GpuContextType.Auto), "SetGpuContext", throwOnError: true);
                    await RunClientCommandAsync(c => c.SetHardwareDecodeAsync(HardwareDecodeType.Auto), "SetHardwareDecode", throwOnError: true);
                    break;
                case PreferDecodeType.D3D11:
                    await RunClientCommandAsync(c => c.SetVideoOutputAsync(VideoOutputType.GpuNext), "SetVideoOutput", throwOnError: true);
                    await RunClientCommandAsync(c => c.SetGpuApiAsync(GpuApiType.D3D11), "SetGpuApi", throwOnError: true);
                    await RunClientCommandAsync(c => c.SetGpuContextAsync(GpuContextType.D3D11), "SetGpuContext", throwOnError: true);
                    await RunClientCommandAsync(c => c.SetHardwareDecodeAsync(HardwareDecodeType.D3D11va), "SetHardwareDecode", throwOnError: true);
                    break;
                case PreferDecodeType.D3D12:
                    await RunClientCommandAsync(c => c.SetVideoOutputAsync(VideoOutputType.GpuNext), "SetVideoOutput", throwOnError: true);
                    await RunClientCommandAsync(c => c.SetGpuApiAsync(GpuApiType.D3D11), "SetGpuApi", throwOnError: true);
                    await RunClientCommandAsync(c => c.SetGpuContextAsync(GpuContextType.D3D11), "SetGpuContext", throwOnError: true);
                    await RunClientCommandAsync(c => c.SetHardwareDecodeAsync(HardwareDecodeType.D3D12vaCopy), "SetHardwareDecode", throwOnError: true);
                    break;
                case PreferDecodeType.NVDEC:
                    await RunClientCommandAsync(c => c.SetVideoOutputAsync(VideoOutputType.GpuNext), "SetVideoOutput", throwOnError: true);
                    await RunClientCommandAsync(c => c.SetGpuApiAsync(GpuApiType.D3D11), "SetGpuApi", throwOnError: true);
                    await RunClientCommandAsync(c => c.SetGpuContextAsync(GpuContextType.D3D11), "SetGpuContext", throwOnError: true);
                    await RunClientCommandAsync(c => c.SetHardwareDecodeAsync(HardwareDecodeType.Nvdec), "SetHardwareDecode", throwOnError: true);
                    break;
                case PreferDecodeType.Vulkan:
                    await RunClientCommandAsync(c => c.SetVideoOutputAsync(VideoOutputType.GpuNext), "SetVideoOutput", throwOnError: true);
                    await RunClientCommandAsync(c => c.SetGpuApiAsync(GpuApiType.Vulkan), "SetGpuApi", throwOnError: true);
                    await RunClientCommandAsync(c => c.SetGpuContextAsync(GpuContextType.WindowsVulkan), "SetGpuContext", throwOnError: true);
                    await RunClientCommandAsync(c => c.SetHardwareDecodeAsync(HardwareDecodeType.Vulkan), "SetHardwareDecode", throwOnError: true);
                    break;
                case PreferDecodeType.Software:
                    await RunClientCommandAsync(c => c.SetHardwareDecodeAsync(HardwareDecodeType.None), "SetHardwareDecode", throwOnError: true);
                    break;
                case PreferDecodeType.Custom:
                default:
                    break;
            }
        }
        catch (Exception ex)
        {
            // 解码配置失败不能让整个播放流程中断：回落到软件解码保证能播。
            logger.LogWarning(ex, "Apply decode options failed, fallback to software decode.");
            try
            {
                await RunClientCommandAsync(c => c.SetHardwareDecodeAsync(HardwareDecodeType.None), "SetHardwareDecode");
            }
            catch (Exception inner)
            {
                logger.LogError(inner, "Fallback to software decode failed.");
            }
        }
    }

    private async Task ResetPlayerPresenterModeAsync()
    {
        if (Window is null || Window.GetWindow() == null || Window.IsClosed)
        {
            return;
        }

        var currentWindowPresenter = Window!.GetWindow().Presenter.Kind;
        if (currentWindowPresenter == AppWindowPresenterKind.FullScreen)
        {
            await RunClientCommandAsync(c => c.SetFullScreenStateAsync(true), "SetFullScreenState");
        }
        else if (currentWindowPresenter == AppWindowPresenterKind.CompactOverlay)
        {
            await RunClientCommandAsync(c => c.SetCompactOverlayStateAsync(true), "SetCompactOverlayState");
        }
    }

    private void CheckFullScreen()
    {
        if (Window is null || Client is null || Window.IsClosed)
        {
            return;
        }

        if (Player.IsFullScreen && Window.GetWindow().Presenter.Kind != AppWindowPresenterKind.FullScreen)
        {
            Window.EnterFullScreen();
        }
        else if (!Player.IsFullScreen && Window.GetWindow().Presenter.Kind == AppWindowPresenterKind.FullScreen)
        {
            Window.ExitFullScreen();
        }
    }

    private void CheckCompactOverlay()
    {
        if (Window is null || Window.IsClosed)
        {
            return;
        }

        if (Player.IsCompactOverlay && Window.GetWindow().Presenter.Kind != AppWindowPresenterKind.CompactOverlay)
        {
            Window.EnterCompactOverlay();
        }
        else if (!Player.IsCompactOverlay && Window.GetWindow().Presenter.Kind == AppWindowPresenterKind.CompactOverlay)
        {
            Window.ExitCompactOverlay();
        }
    }

    private void ShowMainWindow()
    {
        var mainWnd = this.Get<Core.AppViewModel>().Windows.Find(p => p is MainWindow);
        if (!this.Get<Core.AppViewModel>().IsClosed && mainWnd is not null)
        {
            var isMax = PInvoke.IsZoomed(new(Window!.Handle));
            if (!isMax)
            {
                var currentPos = Window!.GetWindow().Position;
                var currentSize = Window.GetWindow().Size;
                if (Window.GetWindow().Presenter.Kind == AppWindowPresenterKind.Overlapped)
                {
                    mainWnd.AppWindow.MoveAndResize(new Windows.Graphics.RectInt32(currentPos.X, currentPos.Y, currentSize.Width, currentSize.Height));
                }
            }

            mainWnd.Activate();
        }
    }

    private void CheckBlackBackgroundVisible()
        => IsBlackBackgroundVisible = Player?.IsPlaybackInitialized != true || !string.IsNullOrEmpty(ErrorMessage);

    private void OnWindowSizeChanged(object? sender, Size e)
    {
        queue.TryEnqueue(() =>
        {
            var isVertical = e.Height > e.Width;
            if (isVertical != IsVerticalScreen)
            {
                IsVerticalScreen = isVertical;
                ResetSubtitlePositionCommand.Execute(default);
            }
        });
    }

    private async void OnWindowDestroying(AppWindow sender, object args)
    {
        // 同样是 async void：关闭播放窗口时若这里抛异常，进程会直接消失，
        // 而用户感知就是“点关闭/播完自动退出”。
        try
        {
            var appVM = this.Get<AppViewModel>();
            var hideMainWindowOnPlay = SettingsToolkit.ReadLocalSetting(SettingNames.HideMainWindowOnPlay, true);
            if (hideMainWindowOnPlay && !UseIntegrationOperation)
            {
                ShowMainWindow();
            }
            else if (appVM.Players.Count <= 1 && !appVM.IsMainWindowVisible() && !appVM.IsClosed && !(hideMainWindowOnPlay && UseIntegrationOperation))
            {
                ShowMainWindow();
            }

            await DisposeAsync();
            if (UseIntegrationOperation)
            {
                var mainWnd = this.Get<Core.AppViewModel>().Windows.Find(p => p is MainWindow);
                mainWnd?.Close();
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Handle player window destroying failed.");
        }
    }

    private async void OnPlayerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // async void 事件处理里任何未捕获异常都会直接终止进程。
        // mpv 的 Position 事件在切源/关闭窗口时高频触发，极易与 Dispose 竞态，
        // 这是“播放中卡死后自动退出”的另一条主要路径。
        if (_isDisposed || Player is null)
        {
            return;
        }

        try
        {
            await HandlePlayerPropertyChangedAsync(e);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Handle player property changed failed: {Property}", e.PropertyName);
        }
    }

    private async Task HandlePlayerPropertyChangedAsync(PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(Player.Position))
        {
            IsPreviewProgressChanging = false;
            PositionText = TimeSpan.FromSeconds(Player.Position).ToString(@"hh\:mm\:ss");
            ProgressChanged?.Invoke(this, Player.Position);
            Danmaku.UpdatePosition(Convert.ToInt32(Player.Position));
            foreach (var chapter in Chapters)
            {
                chapter.IsPlayed = chapter.Position <= Player.Position;
                chapter.IsPlaying = Math.Abs(chapter.Position - Player.Position) < 2;
            }

            if (Player.Duration > 5)
            {
                IsEnd = false;
                var isShowTip = !SettingsToolkit.ReadLocalSetting(SettingNames.PlayNextWithoutTip, false);
                var endSec = isShowTip ? 2 : 0.1;
                if (Math.Abs(Player.Position - Player.Duration) < endSec)
                {
                    IsHoldingSpeedChanging = false;
                    if (Math.Abs(_lastSpeed - Player.PlaybackRate) > 0.01)
                    {
                        await RunClientCommandAsync(c => c.SetSpeedAsync(_lastSpeed), "Restore speed at end");
                    }

                    if (_isTlsFailed)
                    {
                        // 如果 TLS 失败了，可能会导致播放器无法正确获取位置，所以这里不处理跳过逻辑.
                        ErrorMessage = ResourceToolkit.GetLocalizedString(StringNames.SeekFailed);
                        CheckBlackBackgroundVisible();
                        return;
                    }

                    // 因为使用了 keep-open，所以视作播放结束.
                    var autoPlayNext = SettingsToolkit.ReadLocalSetting(SettingNames.AutoPlayNext, true);
                    if (autoPlayNext && IsNextButtonEnabled && !IsConnecting)
                    {
                        if (isShowTip)
                        {
                            if (!IsNextTipShown && !IsNextTipShownInThisMedia)
                            {
                                IsNextTipShownInThisMedia = true;
                                RequestShowNextTip?.Invoke(this, EventArgs.Empty);
                            }
                        }
                        else
                        {
                            PlayNextCommand.Execute(default);
                            _isTlsFailed = false;
                            return;
                        }
                    }
                    else
                    {
                        IsEnd = true;
                        IsControlsVisible = true;
                    }
                }
                else if (Math.Abs(Player.Position - Player.Duration) > 2 && IsNextTipShown)
                {
                    RequestHideNextTip?.Invoke(this, EventArgs.Empty);
                }

                if (Player.PlaybackState == MpvPlayerState.Playing && _isTlsFailed)
                {
                    _isTlsFailed = false;
                }

                _prevPosition = Player.Position;
            }
            else if (Player.Duration < 5)
            {
                return;
            }
        }
        else if (e.PropertyName == nameof(Player.Duration))
        {
            DurationText = TimeSpan.FromSeconds(Player.Duration).ToString(@"hh\:mm\:ss");
            ChapterInitialized?.Invoke(this, EventArgs.Empty);
        }
        else if (e.PropertyName == nameof(Player.IsFullScreen))
        {
            CheckFullScreen();
        }
        else if (e.PropertyName == nameof(Player.IsCompactOverlay))
        {
            CheckCompactOverlay();
        }
        else if (e.PropertyName == nameof(Player.Title))
        {
            Window!.GetWindow().Title = Player.Title;
        }
        else if (e.PropertyName == nameof(Player.Volume) && Player.IsPlaybackInitialized)
        {
            if (IsVolumeChanging)
            {
                if (DateTimeOffset.Now - LastVolumeChangingTime < TimeSpan.FromMilliseconds(500))
                {
                    return;
                } 

                IsVolumeChanging = false;
            }

            CurrentVolume = Player.Volume;
            SettingsToolkit.WriteLocalSetting(SettingNames.PlayerVolume, Player.Volume);
        }
        else if (e.PropertyName == nameof(Player.PlaybackRate) && Player.IsPlaybackInitialized)
        {
            Danmaku.ExtraSpeed = Player.PlaybackRate;
            if (SettingsToolkit.ReadLocalSetting(SettingNames.IsPlayerSpeedShare, true))
            {
                SettingsToolkit.WriteLocalSetting(SettingNames.PlayerSpeed, Player.PlaybackRate);
            }
        }
        else if (e.PropertyName == nameof(Player.IsPlaybackInitialized) && Player.IsPlaybackInitialized && !(Window?.IsClosed ?? true))
        {
            ErrorMessage = default;
            _prevPosition = 0;
            CheckBlackBackgroundVisible();
            CheckBottomProgressBarVisible();
            ResetSubtitlePositionCommand.Execute(default);
            ReloadFontsCommand.Execute(default);
            var subtitleFontSize = SettingsToolkit.ReadLocalSetting(SettingNames.SubtitleFontSize, 32d);
            ChangeSubtitleFontSizeCommand.Execute(Math.Max(1, subtitleFontSize));
            if (_continuePosition > 0)
            {
                await RunClientCommandAsync(c => c.SetCurrentPositionAsync(_continuePosition!.Value), "Restore continue position");
                _continuePosition = null;
            }

            // 强制关闭可能开启的统计信息覆盖层.
            await RunClientCommandAsync(c => c.SendKeyPressAsync("ESC"), "Send ESC");
            IsStatsOverlayShown = false;

            // Make sure playing.
            if (Player.PlaybackState != MpvPlayerState.Playing)
            {
                await RunClientCommandAsync(c => c.ResumeAsync(), "Resume after playback init");
            }

            await VerifyChaptersAsync();

            if (!_isDanmakuInitialized)
            {
                InitializeDanmakuCommand.Execute(default);
                _isDanmakuInitialized = true;
            }
        }
        else if (e.PropertyName == nameof(Player.CacheSpeed))
        {
            CacheSpeedText = Player.CacheSpeed < 1 ? default : Player.CacheSpeed.Bytes().Humanize() + "/s";
        }
        else if (e.PropertyName == nameof(Player.PlaybackState))
        {
            if (IsDanmakuControlVisible && Danmaku.IsShowDanmaku)
            {
                if (Player.PlaybackState == MpvPlayerState.Playing)
                {
                    Danmaku.Resume();
                }
                else
                {
                    Danmaku.Pause();
                }
            }

            if (Player.PlaybackState is MpvPlayerState.Buffering or MpvPlayerState.Seeking && !string.IsNullOrEmpty(ErrorMessage))
            {
                ErrorMessage = default;
                CheckBlackBackgroundVisible();
            }

            _smtc?.PlaybackStatus = Player.PlaybackState switch
            {
                MpvPlayerState.Playing => MediaPlaybackStatus.Playing,
                MpvPlayerState.Paused => MediaPlaybackStatus.Paused,
                MpvPlayerState.Buffering or MpvPlayerState.Buffering => MediaPlaybackStatus.Changing,
                _ => MediaPlaybackStatus.Stopped,
            };
        }
    }

    private async void OnConnectorNewMediaRequest(object? sender, MediaSnapshot e)
    {
        if (_snapshot == e || _isDisposed)
        {
            return;
        }

        // 连播/切集路径：Client 在初始化早期可能为 null，旧代码用 ! 强解引用会直接崩。
        try
        {
            await RunClientCommandAsync(c => c.PauseAsync(), "Pause on new media request", suppressError: true);
            await RunClientCommandAsync(c => c.StopAsync(), "Stop on new media request", suppressError: true);

            await InitializeAsync(e);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Switch to new media failed.");
        }
    }

    private void OnConnectorPlaylistInitialized(object? sender, PlaylistInitializedEventArgs e)
    {
        IsPrevButtonEnabled = e.CanPrev;
        IsNextButtonEnabled = e.CanNext;
        PrevButtonToolTip = string.Format(ResourceToolkit.GetLocalizedString(StringNames.PrevVideoTemplate), e.PrevTitle);
        NextButtonToolTip = string.Format(ResourceToolkit.GetLocalizedString(StringNames.NextVideoTemplate), e.NextTitle);
        IsVideoNavigationAvailable = e.CanPrev || e.CanNext;
        if (_smtc != null)
        {
            _smtc.IsNextEnabled = IsNextButtonEnabled;
            _smtc.IsPreviousEnabled = IsPrevButtonEnabled;
        }
    }

    private void OnRequestOpenExtraPanel(object? sender, EventArgs e)
    {
        if (IsControlsVisible)
        {
            IsControlsVisible = false;
        }

        IsExtraPanelVisible = true;
    }

    private void OnWindowPointerReleased(InputPointerSource sender, PointerEventArgs args)
    {
        if ((args.CurrentPoint.Properties.PointerUpdateKind is PointerUpdateKind.XButton1Released or PointerUpdateKind.XButton2Released) && UseIntegrationOperation)
        {
            BackCommand.Execute(default);
            args.Handled = true;
        }
    }

    /// <summary>
    /// 在播放器窗口的 XAML 根就绪后再挂接指针 / 键盘输入源.
    /// ContentIsland 在窗口刚创建时为 null，直接取会抛空引用（Windows 10 上必现）。
    /// </summary>
    private void AttachWindowInputHandlers()
    {
        if (Window is null || _inputHandlersAttached)
        {
            return;
        }

        _ = AttachWindowInputHandlersAsync();
    }

    private async Task AttachWindowInputHandlersAsync()
    {
        // 等 ContentIsland 就绪，最多等约 2 秒，避免在窗口首帧之前挂输入源。
        for (var i = 0; i < 20; i++)
        {
            if (Window is null || Window.IsDisposed || Window.IsClosed || _isDisposed)
            {
                return;
            }

            var contentIsland = Window.XamlRoot?.ContentIsland;
            if (contentIsland is not null)
            {
                try
                {
                    var pointerSource = InputPointerSource.GetForIsland(contentIsland);
                    if (pointerSource is not null)
                    {
                        pointerSource.PointerReleased += OnWindowPointerReleased;
                        _pointerSource = pointerSource;
                    }

                    var keyboardSource = InputKeyboardSource.GetForIsland(contentIsland);
                    if (keyboardSource is not null)
                    {
                        keyboardSource.KeyDown += OnWindowKeyDown;
                        keyboardSource.KeyUp += OnWindowKeyUp;
                        _keyboardSource = keyboardSource;
                    }

                    _inputHandlersAttached = true;
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Failed to attach player window input handlers.");
                }

                return;
            }

            await Task.Delay(100);
        }
    }

    private void DetachWindowInputHandlers()
    {
        try
        {
            if (_pointerSource is not null)
            {
                _pointerSource.PointerReleased -= OnWindowPointerReleased;
                _pointerSource = null;
            }

            if (_keyboardSource is not null)
            {
                _keyboardSource.KeyDown -= OnWindowKeyDown;
                _keyboardSource.KeyUp -= OnWindowKeyUp;
                _keyboardSource = null;
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Detach input handlers failed: {ex.Message}");
        }

        _inputHandlersAttached = false;
    }

    private void OnWindowKeyDown(InputKeyboardSource sender, KeyEventArgs args)
    {
        if (IsControlsVisible || IsPopupVisible || IsExtraPanelVisible)
        {
            return;
        }

        if (Player is null || Player.PlaybackState == MpvPlayerState.Idle || Player.PlaybackState == MpvPlayerState.End)
        {
            return;
        }

        if (args.VirtualKey == Windows.System.VirtualKey.Right && !_isRightKeyDown && AppToolkit.NotModifierKeyPressed())
        {
            _isRightKeyDown = true;
            _isRightKeyTripleSpeed = false;
            _rightKeyLongPressTimer?.Start();
        }
    }

    private async void OnWindowKeyUp(InputKeyboardSource sender, KeyEventArgs args)
    {
        // async void：这里直接调用 mpv 命令，若与 Dispose 竞态发生本机崩溃前，
        // 至少要确保托管异常不会终结进程；真正的本机竞态由命令闸门消除。
        try
        {
            await HandleWindowKeyUpAsync(args);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Handle player key up failed: {Key}", args?.VirtualKey);
        }
    }

    private async Task HandleWindowKeyUpAsync(KeyEventArgs args)
    {
        if (IsPopupVisible || IsExtraPanelVisible)
        {
            return;
        }

        if (args.VirtualKey == Windows.System.VirtualKey.Escape)
        {
            BackToDefaultModeCommand.Execute(default);
        }

        if (Player is null || Player.PlaybackState == MpvPlayerState.Idle || Player.PlaybackState == MpvPlayerState.End)
        {
            return;
        }

        if (IsStatsOverlayShown)
        {
            if (args.VirtualKey is Windows.System.VirtualKey.Up or
                Windows.System.VirtualKey.Down or
                Windows.System.VirtualKey.Number1 or
                Windows.System.VirtualKey.Number2 or
                Windows.System.VirtualKey.Number3 or
                Windows.System.VirtualKey.Number4 or
                Windows.System.VirtualKey.Number5)
            {
                await RunClientCommandAsync(
                    c => c.SendKeyPressAsync(args.VirtualKey.ToString().Replace("Number", string.Empty, StringComparison.Ordinal).ToLowerInvariant()),
                    "Send key press");
                return;
            }
        }

        if (args.VirtualKey == Windows.System.VirtualKey.Space)
        {
            PlayPauseCommand.Execute(default);
        }
        else if (args.VirtualKey == Windows.System.VirtualKey.Right)
        {
            _rightKeyLongPressTimer?.Stop();
            if (_isRightKeyTripleSpeed)
            {
                _isRightKeyTripleSpeed = false;
                await RunClientCommandAsync(c => c.SetSpeedAsync(_lastSpeed), "Restore speed");
                LastSpeedChangingTime = DateTimeOffset.Now;
                IsSpeedChanging = true;
            }
            else
            {
                if (AppToolkit.IsOnlyCtrlPressed())
                {
                    IncreaseSpeedCommand.Execute(default);
                }
                else if (AppToolkit.IsOnlyShiftPressed())
                {
                    if (IsNextButtonEnabled)
                    {
                        PlayNextCommand.Execute(default);
                    }
                }
                else if (!IsControlsVisible && AppToolkit.NotModifierKeyPressed())
                {
                    SkipForwardCommand.Execute(default);
                }
            }

            _isRightKeyDown = false;
        }
        else if (args.VirtualKey == Windows.System.VirtualKey.Left)
        {
            if (AppToolkit.IsOnlyCtrlPressed())
            {
                DecreaseSpeedCommand.Execute(default);
            }
            else if (AppToolkit.IsOnlyShiftPressed())
            {
                if (IsPrevButtonEnabled)
                {
                    PlayPreviousCommand.Execute(default);
                }
            }
            else if (!IsControlsVisible && AppToolkit.NotModifierKeyPressed())
            {
                SkipBackwardCommand.Execute(default);
            }
        }
        else if (args.VirtualKey == Windows.System.VirtualKey.Up)
        {
            if (AppToolkit.IsOnlyCtrlPressed())
            {
                IncreaseSpeedCommand.Execute(default);
            }
            else if (!IsControlsVisible && AppToolkit.NotModifierKeyPressed())
            {
                IncreaseVolumeCommand.Execute(default);
            }
        }
        else if (args.VirtualKey == Windows.System.VirtualKey.Down)
        {
            if (AppToolkit.IsOnlyCtrlPressed())
            {
                DecreaseSpeedCommand.Execute(default);
            }
            else if (!IsControlsVisible && AppToolkit.NotModifierKeyPressed())
            {
                DecreaseVolumeCommand.Execute(default);
            }
        }
        else if (args.VirtualKey == Windows.System.VirtualKey.F11)
        {
            ToggleFullScreenCommand.Execute(default);
        }
        else if (args.VirtualKey == Windows.System.VirtualKey.M && AppToolkit.IsOnlyCtrlPressed())
        {
            ToggleCompactOverlayCommand.Execute(default);
        }
        else if (args.VirtualKey == Windows.System.VirtualKey.PageUp)
        {
            SwitchToPreviousChapterCommand.Execute(default);
        }
        else if (args.VirtualKey == Windows.System.VirtualKey.PageDown)
        {
            SwitchToNextChapterCommand.Execute(default);
        }
        else if (args.VirtualKey == Windows.System.VirtualKey.I)
        {
            ToggleStatsOverlayCommand.Execute(default);
        }
    }

    private async Task VerifyChaptersAsync()
    {
        if (Client is null || Player is null)
        {
            return;
        }

        var chapters = await RunClientCommandAsync(c => c.GetChaptersAsync(), "GetChapters");
        // 闸门关闭、客户端已释放或命令失败时返回 default（Result<T> 是引用类型，值为 null），
        // 直接访问 chapters.IsSuccess 会抛 NullReferenceException，这里先判空。
        if (chapters is null || !chapters.IsSuccess || Chapters.Count != 0 || chapters.Value.Count <= 1)
        {
            return;
        }

        var index = 0;
        foreach (var chapter in chapters.Value)
        {
            Chapters.Add(new ChapterItemViewModel(index, chapter.Title, chapter.Time));
            index++;
        }

        ChapterInitialized?.Invoke(this, EventArgs.Empty);
    }

    private async Task LoadSourcesAsync()
    {
        try
        {
            if (_sourceResolver is VideoMediaSourceResolver videoResolver)
            {
                var sources = await videoResolver.GetSourcesAsync();
                IsSourceSelectable = sources?.Count > 1;
                Sources.Clear();
                if (sources != null)
                {
                    var currentSource = videoResolver.GetCurrentFormat();
                    foreach (var source in sources)
                    {
                        var vm = new SourceItemViewModel(source, SelectSourceAsync);
                        if (currentSource != null)
                        {
                            vm.IsSelected = source.Quality == currentSource.Quality;
                        }

                        Sources.Add(vm);
                    }

                    SelectedSource = Sources.FirstOrDefault(p => p.IsSelected);
                }

                var c = ((VideoConnectorViewModel)Connector);
                DanmakuSend.ResetData(c._view.Information.Identifier.Id, c._part.Identifier.Id);
                c.InitializeDownloader(sources);
            }
            else if (_sourceResolver is PgcMediaSourceResolver pgcResolver)
            {
                var sources = await pgcResolver.GetSourcesAsync();
                IsSourceSelectable = sources?.Count > 1;
                Sources.Clear();
                if (sources != null)
                {
                    var currentSource = pgcResolver.GetCurrentFormat();
                    foreach (var source in sources)
                    {
                        var vm = new SourceItemViewModel(source, SelectSourceAsync);
                        if (currentSource != null)
                        {
                            vm.IsSelected = source.Quality == currentSource.Quality;
                        }

                        Sources.Add(vm);
                    }

                    SelectedSource = Sources.FirstOrDefault(p => p.IsSelected);
                }

                var c = ((PgcConnectorViewModel)Connector);
                var aid = c._episode.GetExtensionIfNotNull<long>(EpisodeExtensionDataId.Aid).ToString();
                var cid = c._episode.GetExtensionIfNotNull<long>(EpisodeExtensionDataId.Cid).ToString();
                DanmakuSend.ResetData(aid.ToString(), cid.ToString());
                c.InitializeDownloader(sources);
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "加载清晰度列表失败");
        }
    }

    private async Task LoadSubtitlesAsync()
    {
        try
        {
            if (!IsSubtitleEnabled)
            {
                return;
            }

            var service = this.Get<ISubtitleService>();
            if (Connector is VideoConnectorViewModel videoVM)
            {
                var aid = videoVM._view.Information.Identifier.Id;
                var cid = videoVM._part.Identifier.Id;
                var metas = await service.GetSubtitleMetasAsync(aid, cid);
                Subtitles.Clear();
                if (metas?.Count > 0)
                {
                    foreach (var item in metas)
                    {
                        var vm = new SubtitleItemViewModel(item, SelectSubtitleAsync, DeselectSubtitleAsync);
                        Subtitles.Add(vm);
                    }
                }

                if (Subtitles.Count > 0 && Subtitles.Any(p => !p.IsAI))
                {
                    var firstNonAi = Subtitles.First(p => !p.IsAI);
                    firstNonAi.SelectCommand.Execute(default);
                }

                IsSubtitleEmpty = Subtitles.Count == 0;
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "加载字幕列表失败");
        }
    }

    private async Task SelectSubtitleAsync(SubtitleItemViewModel vm)
    {
        foreach (var item in Subtitles)
        {
            item.IsSelected = item.Data.Equals(vm.Data);
        }

        if (string.IsNullOrEmpty(vm._srtFilePath))
        {
            return;
        }

        await RunClientCommandAsync(c => c.SetExternalSubtitleTrackAsync(vm._srtFilePath), "SetExternalSubtitleTrack");
    }

    private async Task DeselectSubtitleAsync(SubtitleItemViewModel vm)
    {
        foreach (var item in Subtitles)
        {
            item.IsSelected = false;
        }

        await RunClientCommandAsync(c => c.SetSubtitleTrackAsync(default), "SetSubtitleTrack");
    }

    private static string[] FindAnime4KShaders(Anime4KMode mode)
    {
        if (mode == Anime4KMode.None)
        {
            return [];
        }

        var assetsFolder = Path.Combine(Package.Current.InstalledPath, "Assets", "Anime4K");
        if (mode == Anime4KMode.LowA)
        {
            return [GetShaderPath("Anime4K_Clamp_Highlights.glsl"), GetShaderPath("Anime4K_Restore_CNN_M.glsl"), GetShaderPath("Anime4K_Upscale_CNN_x2_M.glsl"), GetShaderPath("Anime4K_AutoDownscalePre_x2.glsl"), GetShaderPath("Anime4K_AutoDownscalePre_x4.glsl"), GetShaderPath("Anime4K_Upscale_CNN_x2_S.glsl")];
        }
        else if (mode == Anime4KMode.LowB)
        {
            return [GetShaderPath("Anime4K_Clamp_Highlights.glsl"), GetShaderPath("Anime4K_Restore_CNN_Soft_M.glsl"), GetShaderPath("Anime4K_Upscale_CNN_x2_M.glsl"), GetShaderPath("Anime4K_AutoDownscalePre_x2.glsl"), GetShaderPath("Anime4K_AutoDownscalePre_x4.glsl"), GetShaderPath("Anime4K_Upscale_CNN_x2_S.glsl")];
        }
        else if (mode == Anime4KMode.LowC)
        {
            return [GetShaderPath("Anime4K_Clamp_Highlights.glsl"), GetShaderPath("Anime4K_Upscale_Denoise_CNN_x2_M.glsl"), GetShaderPath("Anime4K_AutoDownscalePre_x2.glsl"), GetShaderPath("Anime4K_AutoDownscalePre_x4.glsl"), GetShaderPath("Anime4K_Upscale_CNN_x2_S.glsl")];
        }
        else if (mode == Anime4KMode.LowAA)
        {
            return [GetShaderPath("Anime4K_Clamp_Highlights.glsl"), GetShaderPath("Anime4K_Restore_CNN_M.glsl"), GetShaderPath("Anime4K_Upscale_CNN_x2_M.glsl"), GetShaderPath("Anime4K_Restore_CNN_S.glsl"), GetShaderPath("Anime4K_AutoDownscalePre_x2.glsl"), GetShaderPath("Anime4K_AutoDownscalePre_x4.glsl"), GetShaderPath("Anime4K_Upscale_CNN_x2_S.glsl")];
        }
        else if (mode == Anime4KMode.LowBB)
        {
            return [GetShaderPath("Anime4K_Clamp_Highlights.glsl"), GetShaderPath("Anime4K_Restore_CNN_Soft_M.glsl"), GetShaderPath("Anime4K_Upscale_CNN_x2_M.glsl"), GetShaderPath("Anime4K_AutoDownscalePre_x2.glsl"), GetShaderPath("Anime4K_AutoDownscalePre_x4.glsl"), GetShaderPath("Anime4K_Restore_CNN_Soft_S.glsl"), GetShaderPath("Anime4K_Upscale_CNN_x2_S.glsl")];
        }
        else if (mode == Anime4KMode.LowCA)
        {
            return [GetShaderPath("Anime4K_Clamp_Highlights.glsl"), GetShaderPath("Anime4K_Upscale_Denoise_CNN_x2_M.glsl"), GetShaderPath("Anime4K_AutoDownscalePre_x2.glsl"), GetShaderPath("Anime4K_AutoDownscalePre_x4.glsl"), GetShaderPath("Anime4K_Restore_CNN_S.glsl"), GetShaderPath("Anime4K_Upscale_CNN_x2_S.glsl")];
        }
        else if (mode == Anime4KMode.HighA)
        {
            return [GetShaderPath("Anime4K_Clamp_Highlights.glsl"), GetShaderPath("Anime4K_Restore_CNN_VL.glsl"), GetShaderPath("Anime4K_Upscale_CNN_x2_VL.glsl"), GetShaderPath("Anime4K_AutoDownscalePre_x2.glsl"), GetShaderPath("Anime4K_AutoDownscalePre_x4.glsl"), GetShaderPath("Anime4K_Upscale_CNN_x2_M.glsl")];
        }
        else if (mode == Anime4KMode.HighB)
        {
            return [GetShaderPath("Anime4K_Clamp_Highlights.glsl"), GetShaderPath("Anime4K_Restore_CNN_Soft_VL.glsl"), GetShaderPath("Anime4K_Upscale_CNN_x2_VL.glsl"), GetShaderPath("Anime4K_AutoDownscalePre_x2.glsl"), GetShaderPath("Anime4K_AutoDownscalePre_x4.glsl"), GetShaderPath("Anime4K_Upscale_CNN_x2_M.glsl")];
        }
        else if (mode == Anime4KMode.HighC)
        {
            return [GetShaderPath("Anime4K_Clamp_Highlights.glsl"), GetShaderPath("Anime4K_Upscale_Denoise_CNN_x2_VL.glsl"), GetShaderPath("Anime4K_AutoDownscalePre_x2.glsl"), GetShaderPath("Anime4K_AutoDownscalePre_x4.glsl"), GetShaderPath("Anime4K_Upscale_CNN_x2_M.glsl")];
        }
        else if (mode == Anime4KMode.HighAA)
        {
            return [GetShaderPath("Anime4K_Clamp_Highlights.glsl"), GetShaderPath("Anime4K_Restore_CNN_VL.glsl"), GetShaderPath("Anime4K_Upscale_CNN_x2_VL.glsl"), GetShaderPath("Anime4K_Restore_CNN_M.glsl"), GetShaderPath("Anime4K_AutoDownscalePre_x2.glsl"), GetShaderPath("Anime4K_AutoDownscalePre_x4.glsl"), GetShaderPath("Anime4K_Upscale_CNN_x2_M.glsl")];
        }
        else if (mode == Anime4KMode.HighBB)
        {
            return [GetShaderPath("Anime4K_Clamp_Highlights.glsl"), GetShaderPath("Anime4K_Restore_CNN_Soft_VL.glsl"), GetShaderPath("Anime4K_Upscale_CNN_x2_VL.glsl"), GetShaderPath("Anime4K_AutoDownscalePre_x2.glsl"), GetShaderPath("Anime4K_AutoDownscalePre_x4.glsl"), GetShaderPath("Anime4K_Restore_CNN_Soft_M.glsl"), GetShaderPath("Anime4K_Upscale_CNN_x2_M.glsl")];
        }
        else if (mode == Anime4KMode.HighCA)
        {
            return [GetShaderPath("Anime4K_Clamp_Highlights.glsl"), GetShaderPath("Anime4K_Upscale_Denoise_CNN_x2_VL.glsl"), GetShaderPath("Anime4K_AutoDownscalePre_x2.glsl"), GetShaderPath("Anime4K_AutoDownscalePre_x4.glsl"), GetShaderPath("Anime4K_Restore_CNN_M.glsl"), GetShaderPath("Anime4K_Upscale_CNN_x2_M.glsl")];
        }

        return [];

        string GetShaderPath(string shaderName) => Path.Combine(assetsFolder, shaderName);
    }

    private static string[] FindArtCNNShaders(ArtCNNMode mode)
    {
        if (mode == ArtCNNMode.None)
        {
            return [];
        }

        var assetsFolder = Path.Combine(Package.Current.InstalledPath, "Assets", "ArtCNN");
        if (mode == ArtCNNMode.C4F16)
        {
            return [GetShaderPath("ArtCNN_C4F16.glsl")];
        }
        else if (mode == ArtCNNMode.C4F16DN)
        {
            return [GetShaderPath("ArtCNN_C4F16_DN.glsl")];
        }
        else if (mode == ArtCNNMode.C4F16DS)
        {
            return [GetShaderPath("ArtCNN_C4F16_DS.glsl")];
        }
        else if (mode == ArtCNNMode.C4F32)
        {
            return [GetShaderPath("ArtCNN_C4F32.glsl")];
        }
        else if (mode == ArtCNNMode.C4F32DN)
        {
            return [GetShaderPath("ArtCNN_C4F32_DN.glsl")];
        }
        else if (mode == ArtCNNMode.C4F32DS)
        {
            return [GetShaderPath("ArtCNN_C4F32_DS.glsl")];
        }
        else if (mode == ArtCNNMode.C4F32Ani4KI2)
        {
            return [GetShaderPath("Ani4Kv2_ArtCNN_C4F32_i2.glsl")];
        }
        else if (mode == ArtCNNMode.C4F32AniSDI4)
        {
            return [GetShaderPath("AniSD_ArtCNN_C4F32_i4.glsl")];
        }

        return [];
        string GetShaderPath(string shaderName) => Path.Combine(assetsFolder, shaderName);
    }

    private static string[] FindNnedi3Shaders(Nnedi3Mode mode)
    {
        if (mode == Nnedi3Mode.None)
        {
            return [];
        }

        var assetsFolder = Path.Combine(Package.Current.InstalledPath, "Assets", "nnedi3");
        var igvFolder = Path.Combine(Package.Current.InstalledPath, "Assets", "igv");

        if (mode == Nnedi3Mode.Basic)
        {
            return [GetShaderPath("nnedi3-nns32-win8x4.glsl"), GetIgvShaderPath("adaptive-sharpen_luma.glsl")];
        }
        else if (mode == Nnedi3Mode.Plus)
        {
            return [GetShaderPath("nnedi3-nns64-win8x4.glsl"), GetIgvShaderPath("adaptive-sharpen_luma.glsl")];
        }
        else if (mode == Nnedi3Mode.Pro)
        {
            return [GetShaderPath("nnedi3-nns128-win8x4.glsl"), GetIgvShaderPath("adaptive-sharpen_luma.glsl")];
        }
        else if (mode == Nnedi3Mode.ProMax)
        {
            return [GetShaderPath("nnedi3-nns256-win8x4.glsl"), GetIgvShaderPath("adaptive-sharpen_luma.glsl")];
        }

        return [];

        string GetShaderPath(string shaderName) => Path.Combine(assetsFolder, shaderName);
        string GetIgvShaderPath(string shaderName) => Path.Combine(igvFolder, shaderName);
    }

    private static string[] FindRavuShaders(RavuMode mode)
    {
        if (mode == RavuMode.None)
        {
            return [];
        }

        var assetsFolder = Path.Combine(Package.Current.InstalledPath, "Assets", "Ravu");

        if (mode == RavuMode.LiteArR2)
        {
            return [GetShaderPath("ravu-lite-ar-r2.hook")];
        }
        else if (mode == RavuMode.LiteArR3)
        {
            return [GetShaderPath("ravu-lite-ar-r2.hook")];
        }
        else if (mode == RavuMode.LiteArR4)
        {
            return [GetShaderPath("ravu-lite-ar-r4.hook")];
        }
        else if (mode == RavuMode.LiteR2)
        {
            return [GetShaderPath("ravu-lite-r2.hook")];
        }
        else if (mode == RavuMode.LiteR3)
        {
            return [GetShaderPath("ravu-lite-r3.hook")];
        }
        else if (mode == RavuMode.LiteR4)
        {
            return [GetShaderPath("ravu-lite-r4.hook")];
        }

        return [];

        string GetShaderPath(string shaderName) => Path.Combine(assetsFolder, shaderName);
    }

    private string[] GetCombinedShaders()
    {
        var shaders = new List<string>();
        shaders.AddRange(FindAnime4KShaders(Anime4KMode));
        shaders.AddRange(FindArtCNNShaders(ArtCNNMode));
        shaders.AddRange(FindRavuShaders(RavuMode));
        shaders.AddRange(FindNnedi3Shaders(Nnedi3Mode));
        return [.. shaders.Distinct()];
    }

    private void CheckClearShaderEnabled()
    {
        IsClearShaderEnabled = Anime4KMode != Anime4KMode.None ||
                                 ArtCNNMode != ArtCNNMode.None ||
                                 RavuMode != RavuMode.None ||
                                 Nnedi3Mode != Nnedi3Mode.None;
    }
}
