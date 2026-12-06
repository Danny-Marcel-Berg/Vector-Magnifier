using System.IO;
using System.Text.Json;

namespace ZoomHost;

public enum ColorFilterMode
{
    Normal = 0,
    Invert = 1,
    YellowOnBlack = 2,
    WhiteOnBlue = 3,
    Sepia = 4,
    InvertBrightness = 5
}

public enum MediaRenderingMode
{
    Auto = 0,
    AlwaysNative = 1,
    Off = 2
}

public enum VectorCursorShape
{
    Arrow = 0,
    IBeam = 1,
    Hand = 2,
    SizeWE = 3,
    SizeNS = 4,
    SizeAll = 5,
    SizeNWSE = 6,
    SizeNESW = 7,
    Cross = 8,
    No = 9
}

/// <summary>
/// Persistent user settings, stored as JSON in %AppData%\ZoomHost\settings.json.
/// Values are validated on load, so a corrupt or hand-edited file can never produce invalid state.
/// </summary>
public sealed class AppSettings
{
    public double Zoom { get; set; } = 1.0;
    public double UiScale { get; set; } = 1.0;
    public double EdgeSmoothing { get; set; } = 0.0;   // slider 0..100
    public double Gamma { get; set; } = 0.0;           // slider -50..100
    public double MouseSize { get; set; } = 100.0;     // slider 50..300 (%)
    public bool VectorText { get; set; } = true;
    public bool InvertColors { get; set; } = false;
    public int ColorMode { get; set; } = 0;            // 0=Normal, 1=Invert, 2=YellowOnBlack, 3=WhiteOnBlue, 4=Sepia, 5=InvertBrightness
    public int MediaMode { get; set; } = 0;            // 0=Auto, 1=AlwaysNative, 2=Off
    public bool InvertCursor { get; set; } = false;
    public bool CursorFocus { get; set; } = true;
    public bool NvdaAutoStart { get; set; } = false;
    public bool NvdaCloseOnExit { get; set; } = true;
    public List<double>? EnabledZoomSteps { get; set; }
    public double? PanelLeft { get; set; }
    public double? PanelTop { get; set; }
    public bool PanelCollapsed { get; set; } = false;

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private static string RoamingFilePath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "ZoomHost",
        "settings.json");

    public static bool IsPortableMode { get; private set; }

    public static string FilePath { get; } = ResolveSettingsFilePath();

    private static string ResolveSettingsFilePath()
    {
        string baseDir = AppContext.BaseDirectory;
        if (!IsUnderProgramFiles(baseDir))
        {
            bool hasPortableMarker =
                File.Exists(Path.Combine(baseDir, "portable.txt")) ||
                File.Exists(Path.Combine(baseDir, "settings.json")) ||
                Directory.Exists(Path.Combine(baseDir, "NVDA")) ||
                Directory.Exists(Path.GetFullPath(Path.Combine(baseDir, "..", "NVDA")));
            if (hasPortableMarker)
            {
                IsPortableMode = true;
                return Path.Combine(baseDir, "settings.json");
            }
        }

        IsPortableMode = false;
        return RoamingFilePath;
    }

    private static bool IsUnderProgramFiles(string dir)
    {
        string normalized = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        foreach (Environment.SpecialFolder folder in new[]
        {
            Environment.SpecialFolder.ProgramFiles,
            Environment.SpecialFolder.ProgramFilesX86
        })
        {
            string root = Environment.GetFolderPath(folder);
            if (!string.IsNullOrWhiteSpace(root))
            {
                string normRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                if (normalized.StartsWith(normRoot, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }
        return false;
    }

    public static AppSettings Load()
    {
        try
        {
            string? sourcePath = File.Exists(FilePath)
                ? FilePath
                : (IsPortableMode && File.Exists(RoamingFilePath) ? RoamingFilePath : null);
            if (sourcePath is not null)
            {
                AppSettings? loaded = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(sourcePath));
                if (loaded is not null)
                {
                    loaded.Sanitize();
                    return loaded;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // Unreadable or corrupt file: start with defaults.
        }

        return new AppSettings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            string tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(this, JsonOptions));
            File.Move(tmp, FilePath, overwrite: true); // atomic replace: a crash never leaves a half-written file
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Persisting settings is best effort.
        }
    }

    public float[] GetEffectiveZoomSteps()
    {
        if (EnabledZoomSteps is { Count: > 0 })
        {
            return EnabledZoomSteps
                .Select(s => (float)s)
                .Distinct()
                .OrderBy(s => s)
                .ToArray();
        }

        return [.. CameraController.DefaultZoomSteps];
    }

    private void Sanitize()
    {
        Zoom = Clamp(Zoom, CameraController.MinZoom, CameraController.MaxZoom, 1.0);
        UiScale = Clamp(UiScale, 1.0, 2.5, 1.0);
        EdgeSmoothing = Clamp(EdgeSmoothing, 0.0, 100.0, 0.0);
        Gamma = Clamp(Gamma, -50.0, 100.0, 0.0);
        MouseSize = Clamp(MouseSize, 50.0, 300.0, 100.0);
        ColorMode = Math.Clamp(ColorMode, 0, 5);
        if (ColorMode == 0 && InvertColors)
        {
            ColorMode = 1;
        }
        InvertColors = ColorMode == 1;
        MediaMode = Math.Clamp(MediaMode, 0, 2);
        if (EnabledZoomSteps is not null)
        {
            List<double> cleaned = [];
            foreach (double raw in EnabledZoomSteps)
            {
                if (!double.IsFinite(raw))
                {
                    continue;
                }

                foreach (float allowed in CameraController.AllZoomSteps)
                {
                    if (Math.Abs(raw - allowed) <= 0.01 && !cleaned.Any(x => Math.Abs(x - allowed) <= 0.001))
                    {
                        cleaned.Add(allowed);
                        break;
                    }
                }
            }

            cleaned.Sort();
            EnabledZoomSteps = cleaned.Count > 0 ? cleaned : null;
        }
        if (PanelLeft is double l && !double.IsFinite(l)) PanelLeft = null;
        if (PanelTop is double t && !double.IsFinite(t)) PanelTop = null;
    }

    private static double Clamp(double value, double min, double max, double fallback) =>
        double.IsFinite(value) ? Math.Clamp(value, min, max) : fallback;
}
