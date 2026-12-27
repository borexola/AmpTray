using System;
using System.IO;
using System.Text.Json;

namespace AmpTray.Linux;

/// <summary>Registers just AmpTray's implicit layer, for this user; no game launch options or root access.</summary>
public static class VulkanFpsLayer
{
    public const string LibraryName = "libamptray_fps.so";
    public static string ManifestDirectory
    {
        get
        {
            string? config = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
            if (string.IsNullOrEmpty(config) || !Path.IsPathFullyQualified(config))
                config = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
            return Path.Combine(config, "vulkan", "implicit_layer.d");
        }
    }

    public static void SetEnabled(bool enabled) =>
        SetEnabled(enabled, ManifestDirectory, Path.Combine(AppContext.BaseDirectory, LibraryName));

    internal static void SetEnabled(bool enabled, string directory, string library)
    {
        string file = Path.Combine(directory, "amptray_fps.json");
        if (!enabled)
        {
            File.Delete(file);
            return;
        }
        if (!File.Exists(library))
            throw new FileNotFoundException("The AmpTray Vulkan FPS library is missing. Install the complete Linux package.", library);
        var manifest = new
        {
            file_format_version = "1.2.0",
            layer = new
            {
                name = "VK_LAYER_AMPTRAY_fps",
                type = "GLOBAL",
                library_path = Path.GetFullPath(library),
                library_arch = "64",
                api_version = "1.3.0",
                implementation_version = "1",
                description = "AmpTray presentation counter",
                disable_environment = new { AMPTRAY_FPS_DISABLE = "1" }
            }
        };
        Directory.CreateDirectory(directory);
        string json = JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true });
        if (File.Exists(file) && File.ReadAllText(file) == json) return;
        string temporary = file + ".tmp";
        File.WriteAllText(temporary, json);
        File.Move(temporary, file, overwrite: true);
    }
}
