using System;
using System.Linq;
using Avalonia.Threading;
using AmpTray.Linux;
using AmpTray.Logging;

namespace AmpTray.Avalonia;

public partial class App
{
    private VulkanFpsSource? _vulkanFps;
    private readonly DispatcherTimer _fpsTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private bool? _fpsRequested;
    private string? _fpsError;

    public string LinuxFpsStatus => _fpsError ?? Loc.T("Restart games after first enabling. Vulkan and 64-bit DXVK/VKD3D only. The busiest application's presentation rate is shown; OpenGL is not supported.");

    private void ApplyFps()
    {
        bool requested = _settings.LinuxVulkanFps;
        if (_fpsRequested != requested)
        {
            _fpsRequested = requested;
            _fpsTimer.Stop();
            _fpsTimer.Tick -= OnFpsTick;
            _vulkanFps?.Dispose();
            _vulkanFps = null;
            _fpsError = null;
            try
            {
                if (requested)
                {
                    _vulkanFps = new VulkanFpsSource(Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") ?? "");
                    VulkanFpsLayer.SetEnabled(true);
                    _fpsTimer.Tick += OnFpsTick;
                    _fpsTimer.Start();
                }
                else VulkanFpsLayer.SetEnabled(false);
            }
            catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or System.Net.Sockets.SocketException)
            {
                _vulkanFps?.Dispose();
                _vulkanFps = null;
                _fpsError = Loc.F("FPS unavailable: {0}", ex.Message);
                AppLog.Warn("fps", "unavailable", ex.Message);
            }
        }
        _window?.SetFpsEnabled(requested);
        UpdateLinuxFps();
    }

    private void OnFpsTick(object? sender, EventArgs e) => UpdateLinuxFps();

    private void UpdateLinuxFps()
    {
        var entry = _vulkanFps?.Snapshot().FirstOrDefault();
        _window?.ShowFps(entry?.Fps, entry != null
            ? Loc.F("{0} (PID {1}): Vulkan presentation rate", entry.Name, entry.Pid)
            : LinuxFpsStatus, entry?.Name);
    }

    private void StopFps()
    {
        _fpsTimer.Stop();
        _fpsTimer.Tick -= OnFpsTick;
        _vulkanFps?.Dispose();
        _vulkanFps = null;
        try { VulkanFpsLayer.SetEnabled(false); }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            AppLog.Warn("fps", "unregister", ex.Message);
        }
    }
}
