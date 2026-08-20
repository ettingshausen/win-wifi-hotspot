using Microsoft.Win32;
using WiFiHotspot.Core.Diagnostics;

namespace WiFiHotspot.Core.Hotspot;

/// <summary>
/// Configures WiFi hotspot channel via Windows registry.
/// This is an undocumented API - may not work on all systems/drivers.
/// </summary>
public class ChannelConfigurator
{
    private const string MobileHotspotKey = @"SOFTWARE\Microsoft\WlanSvc\MobileHotspot";
    private const string ChannelValueName = "Channel";

    private readonly AppLogger _logger;

    public ChannelConfigurator(AppLogger logger)
    {
        _logger = logger;
    }

    /// <summary>
    /// Read the current channel setting from registry.
    /// Returns null if not set (auto mode) or key doesn't exist.
    /// </summary>
    public int? ReadChannel()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(MobileHotspotKey);
            if (key == null)
            {
                _logger.Debug("Channel", $"Registry key not found: {MobileHotspotKey}");
                return null;
            }

            var value = key.GetValue(ChannelValueName);
            if (value is int channel)
            {
                _logger.Info("Channel", $"Registry channel: {channel}");
                return channel;
            }

            _logger.Debug("Channel", "No channel value in registry (auto mode)");
            return null;
        }
        catch (Exception ex)
        {
            _logger.Warning("Channel", $"Failed to read channel from registry: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Write a specific channel to registry.
    /// Requires admin privileges. Hotspot must be stopped for changes to take effect.
    /// </summary>
    public bool WriteChannel(int channel)
    {
        try
        {
            using var key = Registry.LocalMachine.CreateSubKey(MobileHotspotKey);
            if (key == null)
            {
                _logger.Error("Channel", "Failed to create/open registry key");
                return false;
            }

            key.SetValue(ChannelValueName, channel, RegistryValueKind.DWord);
            _logger.Info("Channel", $"Set channel to {channel} in registry");
            return true;
        }
        catch (Exception ex)
        {
            _logger.Error("Channel", $"Failed to write channel to registry: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Remove the channel setting from registry, restoring auto mode.
    /// </summary>
    public bool ResetChannel()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(MobileHotspotKey, writable: true);
            if (key == null)
            {
                _logger.Debug("Channel", "Registry key doesn't exist, nothing to reset");
                return true;
            }

            key.DeleteValue(ChannelValueName, throwOnMissingValue: false);
            _logger.Info("Channel", "Reset channel to auto mode");
            return true;
        }
        catch (Exception ex)
        {
            _logger.Warning("Channel", $"Failed to reset channel: {ex.Message}");
            return false;
        }
    }
}
