using System.Diagnostics;
using System.IO;
using Newtonsoft.Json;

namespace Agnia.Core;

public sealed class CanvasSettings
{
    public bool HideFilteredPoints { get; set; }
    public double PointSize { get; set; } = 12;
    public bool ShowNameOnHover { get; set; } = true;
    public double PlaylistWidth { get; set; } = 200;
    public float Volume { get; set; } = 1f;

    public static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "VaDa",
        "CanvasSettings.json");

    public static CanvasSettings Load()
    {
        try
        {
            if (!File.Exists(FilePath))
                return new CanvasSettings();
            var loaded = JsonConvert.DeserializeObject<CanvasSettings>(File.ReadAllText(FilePath));
            if (loaded is null)
                return new CanvasSettings();
            loaded.PointSize = Math.Clamp(loaded.PointSize, 4, 24);
            loaded.PlaylistWidth = Math.Clamp(loaded.PlaylistWidth, 200, 2000);
            loaded.Volume = Math.Clamp(loaded.Volume, 0f, 1f);
            return loaded;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Failed to load canvas settings: {ex.Message}");
            return new CanvasSettings();
        }
    }

    public void Save()
    {
        try
        {
            string? dir = Path.GetDirectoryName(FilePath);
            if (dir is not null && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);
            File.WriteAllText(FilePath, JsonConvert.SerializeObject(this, Formatting.Indented));
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Failed to save canvas settings: {ex.Message}");
        }
    }
}
