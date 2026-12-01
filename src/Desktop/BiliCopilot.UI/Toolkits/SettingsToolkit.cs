// Copyright (c) Bili Copilot. All rights reserved.

using System.Globalization;
using BiliCopilot.UI.Models.Constants;
using Richasy.WinUIKernel.Share.Toolkits;

namespace BiliCopilot.UI.Toolkits;

/// <summary>
/// Settings toolkit.
/// </summary>
internal sealed class SettingsToolkit : SharedSettingsToolkit
{
    private Microsoft.Windows.Storage.ApplicationDataContainer _settingContainer;

    /// <summary>
    /// Read local setting.
    /// </summary>
    /// <typeparam name="T">Type of read value.</typeparam>
    /// <param name="settingName">Setting name.</param>
    /// <param name="defaultValue">Default value provided when the setting does not exist.</param>
    /// <returns>Setting value obtained.</returns>
    public static T ReadLocalSetting<T>(SettingNames settingName, T defaultValue)
    {
        var toolkit = GlobalDependencies.Kernel.GetRequiredService<ISettingsToolkit>();
        var key = settingName.ToString();

        try
        {
            return toolkit.ReadLocalSetting(key, defaultValue);
        }
        catch (InvalidCastException)
        {
            // 上游 SharedSettingsToolkit 对非枚举值直接 (T)Values[key] 拆箱，
            // 历史版本可能把数值存成 Int32 而调用方按 double 读取，拆箱会抛 InvalidCastException。
            // 这里以 object 取原始值，按目标类型做一次数值转换后返回。
            return ReadWithNumericCoercion(toolkit, key, defaultValue);
        }
    }

    /// <summary>
    /// Write local setting.
    /// </summary>
    /// <typeparam name="T">Type of written value.</typeparam>
    /// <param name="settingName">Setting name.</param>
    /// <param name="value">Setting value.</param>
    public static void WriteLocalSetting<T>(SettingNames settingName, T value)
        => GlobalDependencies.Kernel.GetRequiredService<ISettingsToolkit>().WriteLocalSetting(settingName.ToString(), value);

    /// <summary>
    /// Delete local setting.
    /// </summary>
    /// <param name="settingName">Setting name.</param>
    public static void DeleteLocalSetting(SettingNames settingName)
        => GlobalDependencies.Kernel.GetRequiredService<ISettingsToolkit>().DeleteLocalSetting(settingName.ToString());

    /// <summary>
    /// Whether the setting to be read has been created locally.
    /// </summary>
    /// <param name="settingName">Setting name.</param>
    /// <returns><c>true</c> means the local setting exists, <c>false</c> means it does not exist.</returns>
    public static bool IsSettingKeyExist(SettingNames settingName)
        => GlobalDependencies.Kernel.GetRequiredService<ISettingsToolkit>().IsSettingKeyExist(settingName.ToString());

    protected override Microsoft.Windows.Storage.ApplicationDataContainer GetSettingContainer()
    {
        if (_settingContainer != null)
        {
            return _settingContainer;
        }

        _settingContainer = Microsoft.Windows.Storage.ApplicationData.GetDefault().LocalSettings.CreateContainer("v1", Microsoft.Windows.Storage.ApplicationDataCreateDisposition.Always);
        return _settingContainer;
    }

    /// <summary>
    /// 读取已存在但类型不匹配的设置项，按目标类型做数值转换。
    /// 仅在 key 已存在时调用，避免上游在 key 缺失时把 null 写回容器。
    /// </summary>
    private static T ReadWithNumericCoercion<T>(ISettingsToolkit toolkit, string key, T defaultValue)
    {
        if (!toolkit.IsSettingKeyExist(key))
        {
            return defaultValue;
        }

        try
        {
            var raw = toolkit.ReadLocalSetting<object>(key, defaultValue);
            if (raw is null)
            {
                return defaultValue;
            }

            if (raw is T typedValue)
            {
                return typedValue;
            }

            if (typeof(T) == typeof(double))
            {
                return (T)(object)Convert.ToDouble(raw, CultureInfo.InvariantCulture);
            }

            if (typeof(T) == typeof(float))
            {
                return (T)(object)Convert.ToSingle(raw, CultureInfo.InvariantCulture);
            }

            if (typeof(T) == typeof(int))
            {
                return (T)(object)Convert.ToInt32(raw, CultureInfo.InvariantCulture);
            }

            if (typeof(T) == typeof(long))
            {
                return (T)(object)Convert.ToInt64(raw, CultureInfo.InvariantCulture);
            }

            if (typeof(T) == typeof(bool))
            {
                return (T)(object)Convert.ToBoolean(raw, CultureInfo.InvariantCulture);
            }

            if (typeof(T) == typeof(decimal))
            {
                return (T)(object)Convert.ToDecimal(raw, CultureInfo.InvariantCulture);
            }
        }
        catch (Exception ex) when (ex is InvalidCastException or FormatException or OverflowException)
        {
            System.Diagnostics.Debug.WriteLine($"ReadLocalSetting fallback failed for {key}: {ex.Message}");
        }

        return defaultValue;
    }
}
