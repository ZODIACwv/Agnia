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
    public double PlaylistPaneWidth { get; set; } = 240;
    public bool ShowPlaylist { get; set; } = true;
    public float Volume { get; set; } = 1f;
    public bool LearnFromManualSwitches { get; set; }
    public bool AskForSimilarity { get; set; } = true;
    public bool AutoFillTempo { get; set; }
    public bool AlwaysShowWaveform { get; set; }
    public bool WaveformBars { get; set; }
    public bool NormalizeSound { get; set; }
    public float[]? EqualizerGains { get; set; }
    public int TrainingIterations { get; set; } = SimilarityFeedback.DefaultTrainingIterations;

    public static string FilePath => Path.Combine(AppStorage.Root, "CanvasSettings.json");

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
            loaded.PlaylistPaneWidth = Math.Clamp(loaded.PlaylistPaneWidth, 200, 2000);
            loaded.Volume = Math.Clamp(loaded.Volume, 0f, 1f);
            loaded.TrainingIterations = Math.Clamp(loaded.TrainingIterations, 1, SimilarityFeedback.MaxTrainingIterations);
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
