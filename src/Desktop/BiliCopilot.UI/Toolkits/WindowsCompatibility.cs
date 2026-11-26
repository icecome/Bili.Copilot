// Copyright (c) Bili Copilot. All rights reserved.

using Microsoft.UI.Windowing;
using Windows.UI;

namespace BiliCopilot.UI.Toolkits;

/// <summary>
/// Windows 版本与系统能力探测.
/// 项目主目标是 Windows 11，但需要在 Windows 10 (19041+) 上优雅降级。
/// </summary>
internal static class WindowsCompatibility
{
    /// <summary>
    /// 系统主版本号（22000 起为 Windows 11）.
    /// </summary>
    public static int BuildNumber { get; } = GetBuildNumber();

    /// <summary>
    /// 是否为 Windows 11 或更高版本.
    /// </summary>
    public static bool IsWindows11OrGreater => BuildNumber >= 22000;

    /// <summary>
    /// 是否支持完整标题栏自定义（高标题栏、颜色）。
    /// Windows 10 只支持部分自定义：颜色会被系统忽略，PreferredHeightOption 设置可能抛异常。
    /// </summary>
    public static bool SupportsFullTitleBarCustomization
    {
        get
        {
            try
            {
                return IsWindows11OrGreater && AppWindowTitleBar.IsCustomizationSupported();
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>
    /// 安全地开启“内容延伸到标题栏”。这一步在 Windows 10 上也可用，失败时忽略即可.
    /// </summary>
    public static void TryExtendContentIntoTitleBar(AppWindowTitleBar? titleBar)
    {
        if (titleBar is null)
        {
            return;
        }

        try
        {
            titleBar.ExtendsContentIntoTitleBar = true;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"ExtendsContentIntoTitleBar failed: {ex.Message}");
        }
    }

    /// <summary>
    /// 安全地设置标题栏按钮配色，Windows 10 上直接跳过（系统会忽略颜色，部分版本还会抛异常）.
    /// </summary>
    public static void TrySetTitleBarColors(
        AppWindowTitleBar? titleBar,
        Color buttonBackground,
        Color buttonForeground,
        Color? hoverBackground = null,
        Color? pressedBackground = null)
    {
        if (titleBar is null || !SupportsFullTitleBarCustomization)
        {
            return;
        }

        try
        {
            titleBar.ButtonBackgroundColor = buttonBackground;
            titleBar.ButtonInactiveBackgroundColor = buttonBackground;
            titleBar.ButtonForegroundColor = buttonForeground;
            titleBar.ButtonInactiveForegroundColor = buttonForeground;
            titleBar.ButtonHoverBackgroundColor = hoverBackground ?? buttonBackground;
            titleBar.ButtonHoverForegroundColor = buttonForeground;
            titleBar.ButtonPressedBackgroundColor = pressedBackground ?? buttonBackground;
            titleBar.ButtonPressedForegroundColor = buttonForeground;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Set title bar colors failed: {ex.Message}");
        }
    }

    /// <summary>
    /// 安全地设置高标题栏。必须在 ExtendsContentIntoTitleBar 为 true 时才允许设置，
    /// 否则 WinAppSDK 会抛异常（Windows 10 上尤其明显）。
    /// </summary>
    public static void TrySetTallTitleBar(AppWindowTitleBar? titleBar)
    {
        if (titleBar is null || !SupportsFullTitleBarCustomization)
        {
            return;
        }

        try
        {
            if (!titleBar.ExtendsContentIntoTitleBar)
            {
                return;
            }

            titleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Set tall title bar failed: {ex.Message}");
        }
    }

    private static int GetBuildNumber()
    {
        try
        {
            return Environment.OSVersion.Version.Build;
        }
        catch
        {
            return 0;
        }
    }
}
