using System.Text.RegularExpressions;
using WiFiHotspot.Core.Diagnostics;

namespace WiFiHotspot.Core.Network;

/// <summary>
/// Detects current WiFi hotspot channel and available channels.
/// Uses netsh commands to query the WiFi adapter.
/// </summary>
public class ChannelDetector
{
    private readonly AppLogger _logger;

    public ChannelDetector(AppLogger logger)
    {
        _logger = logger;
    }

    /// <summary>
    /// Get the current channel of the hotspot adapter by parsing netsh wlan show interfaces.
    /// Returns null if channel cannot be determined.
    /// </summary>
    public async Task<int?> GetHotspotChannelAsync()
    {
        try
        {
            var result = await Infrastructure.ProcessRunner.RunAsync("netsh", "wlan show interfaces");
            if (!result.Success) return null;

            var output = result.StandardOutput;

            // Look for "信道" (Chinese) or "Channel" (English) in the output
            // Format: "信道 : 157" or "Channel : 157"
            var channelMatch = Regex.Match(output, @"(?:信道|Channel)\s*:\s*(\d+)");
            if (channelMatch.Success && int.TryParse(channelMatch.Groups[1].Value, out var channel))
            {
                _logger.Info("Channel", $"Current hotspot channel: {channel}");
                return channel;
            }

            _logger.Debug("Channel", "Could not parse channel from netsh output");
            return null;
        }
        catch (Exception ex)
        {
            _logger.Warning("Channel", $"Failed to detect channel: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Get available channels by scanning nearby networks.
    /// Returns separate lists for 2.4GHz and 5GHz bands.
    /// </summary>
    public async Task<(List<int> channels24, List<int> channels5)> GetAvailableChannelsAsync()
    {
        var channels24 = new SortedSet<int>();
        var channels5 = new SortedSet<int>();

        try
        {
            var result = await Infrastructure.ProcessRunner.RunAsync("netsh", "wlan show networks mode=bssid");
            if (!result.Success) return (new List<int>(channels24), new List<int>(channels5));

            var output = result.StandardOutput;

            // Match channel numbers from scan results
            // Format: "信道 6" or "Channel 6" or "信道: 6"
            var channelMatches = Regex.Matches(output, @"(?:信道|Channel)\s*:?\s*(\d+)");
            foreach (Match match in channelMatches)
            {
                if (int.TryParse(match.Groups[1].Value, out var ch))
                {
                    if (ch >= 1 && ch <= 14)
                        channels24.Add(ch);
                    else if (ch >= 36)
                        channels5.Add(ch);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.Warning("Channel", $"Failed to scan channels: {ex.Message}");
        }

        // Always include common non-overlapping 2.4GHz channels
        if (channels24.Count == 0)
        {
            channels24.Add(1);
            channels24.Add(6);
            channels24.Add(11);
        }

        // Always include common 5GHz channels
        if (channels5.Count == 0)
        {
            channels5.Add(36);
            channels5.Add(44);
            channels5.Add(149);
            channels5.Add(157);
        }

        _logger.Info("Channel", $"Available channels: 2.4GHz=[{string.Join(",", channels24)}] 5GHz=[{string.Join(",", channels5)}]");
        return (new List<int>(channels24), new List<int>(channels5));
    }
}
