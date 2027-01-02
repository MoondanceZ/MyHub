using System.Text.Json.Serialization;

namespace DeskHub.Clipboard;

internal sealed class ClipboardEntry
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Kind { get; set; } = "text"; // "text" | "image"
    public string Text { get; set; } = "";
    public string Preview { get; set; } = "";
    public string ContentHash { get; set; } = "";
    public string Source { get; set; } = "pc"; // "pc" | "phone"
    public string DeviceName { get; set; } = "";
    public string? ImagePath { get; set; } // relative ("images/xxx.png") or absolute
    public int ImageWidth { get; set; }
    public int ImageHeight { get; set; }
    public long SizeBytes { get; set; }
    public bool IsPinned { get; set; }
    public long CreatedAt { get; set; }
    public long LastSeenAt { get; set; }

    [JsonIgnore]
    internal bool IsImage => string.Equals(Kind, "image", StringComparison.OrdinalIgnoreCase);

    [JsonIgnore]
    internal bool IsText => !IsImage;

    [JsonIgnore]
    internal bool IsPhone => string.Equals(Source, "phone", StringComparison.OrdinalIgnoreCase);

    [JsonIgnore]
    internal bool IsUrl => IsText && (
        Text.TrimStart().StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
        Text.TrimStart().StartsWith("https://", StringComparison.OrdinalIgnoreCase));

    internal ClipboardEntry Clone() => new()
    {
        Id = Id,
        Kind = Kind,
        Text = Text,
        Preview = Preview,
        ContentHash = ContentHash,
        Source = Source,
        DeviceName = DeviceName,
        ImagePath = ImagePath,
        ImageWidth = ImageWidth,
        ImageHeight = ImageHeight,
        SizeBytes = SizeBytes,
        IsPinned = IsPinned,
        CreatedAt = CreatedAt,
        LastSeenAt = LastSeenAt
    };
}

internal sealed class ClipboardSettings
{
    public const int DefaultMaxItems = 500;
    public const int MinItems = 20;
    public const int MaxItemsLimit = 5000;
    public const string DefaultHotkey = "Alt+C";

    public string StorageDirectory { get; set; } = DefaultStorageDirectory;
    public int MaxItems { get; set; } = DefaultMaxItems;
    public bool SaveImages { get; set; } = true;
    public bool Enabled { get; set; } = true;
    public string Hotkey { get; set; } = DefaultHotkey;
    public bool HotkeyEnabled { get; set; } = true;

    internal static string DefaultStorageDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DeskHub",
        "clipboard");

    internal ClipboardSettings Clone() => new()
    {
        StorageDirectory = StorageDirectory,
        MaxItems = MaxItems,
        SaveImages = SaveImages,
        Enabled = Enabled,
        Hotkey = Hotkey,
        HotkeyEnabled = HotkeyEnabled
    };

    internal static ClipboardSettings Normalize(ClipboardSettings? raw)
    {
        var s = raw?.Clone() ?? new ClipboardSettings();
        s.StorageDirectory = string.IsNullOrWhiteSpace(s.StorageDirectory)
            ? DefaultStorageDirectory
            : Environment.ExpandEnvironmentVariables(s.StorageDirectory.Trim());
        s.MaxItems = Math.Clamp(s.MaxItems, MinItems, MaxItemsLimit);
        s.Hotkey = ClipboardHotkey.Normalize(s.Hotkey) ?? DefaultHotkey;
        return s;
    }
}

[JsonSerializable(typeof(ClipboardEntry))]
[JsonSerializable(typeof(List<ClipboardEntry>))]
[JsonSerializable(typeof(ClipboardSettings))]
[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
internal partial class ClipboardJsonContext : JsonSerializerContext { }
