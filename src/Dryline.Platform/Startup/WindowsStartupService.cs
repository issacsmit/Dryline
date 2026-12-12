using System.IO;
using Dryline.Core.Abstractions;
using Microsoft.Win32;

namespace Dryline.Platform.Startup;

public sealed class WindowsStartupService : IStartupService
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "Dryline";
    private readonly IAppLogger _logger;

    public WindowsStartupService(IAppLogger logger)
    {
        _logger = logger;
    }

    public bool IsEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            var value = key?.GetValue(ValueName) as string;
            if (string.IsNullOrWhiteSpace(value))
            {
                return false;
            }

            var path = value.Trim().Trim('"');
            return File.Exists(path);
        }
        catch (Exception ex)
        {
            _logger.Warn("Startup", $"Unable to read startup registry value: {ex.Message}");
            return false;
        }
    }

    public bool SetEnabled(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true)
                            ?? Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true);
            if (key is null)
            {
                return false;
            }

            if (enabled)
            {
                var exePath = Environment.ProcessPath;
                if (string.IsNullOrWhiteSpace(exePath))
                {
                    return false;
                }

                key.SetValue(ValueName, $"\"{exePath}\"");
                _logger.Info("Startup", $"Enabled launch-at-startup: {exePath}");
            }
            else
            {
                key.DeleteValue(ValueName, throwOnMissingValue: false);
                _logger.Info("Startup", "Disabled launch-at-startup.");
            }

            return true;
        }
        catch (Exception ex)
        {
            _logger.Error("Startup", $"Failed to update startup setting ({enabled}).", ex);
            return false;
        }
    }
}
