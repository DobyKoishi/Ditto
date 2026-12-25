using System.Text;

namespace Ditto.Core.Services;

public sealed class BindingsIniDocument
{
    private readonly List<string> _lines;
    private readonly string _newline;

    private BindingsIniDocument(List<string> lines, string newline)
    {
        _lines = lines;
        _newline = newline;
    }

    public static BindingsIniDocument Parse(string text)
    {
        var newline = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var normalized = text.Replace("\r\n", "\n").Replace('\r', '\n');
        var lines = normalized.Length == 0 ? [] : normalized.Split('\n').ToList();
        return new BindingsIniDocument(lines, newline);
    }

    public string? Get(string key)
    {
        for (var i = _lines.Count - 1; i >= 0; i--)
        {
            if (TryParseEntry(_lines[i], out var k, out var v) &&
                string.Equals(k, key, StringComparison.OrdinalIgnoreCase))
            {
                return v;
            }
        }
        return null;
    }

    public Dictionary<string, string> GetAll()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in _lines)
        {
            if (TryParseEntry(line, out var k, out var v))
            {
                map[k] = v;
            }
        }
        return map;
    }

    public void Set(string key, string value)
    {
        var entry = $"{key} = {value}";
        for (var i = 0; i < _lines.Count; i++)
        {
            if (TryParseEntry(_lines[i], out var k, out _) &&
                string.Equals(k, key, StringComparison.OrdinalIgnoreCase))
            {
                _lines[i] = entry;
                return;
            }
        }
        _lines.Add(entry);
    }

    public string ToText() => string.Join(_newline, _lines);

    private static bool TryParseEntry(string line, out string key, out string value)
    {
        var trimmed = line.Trim();
        if (trimmed.Length == 0 || trimmed[0] == '#' || trimmed[0] == ';')
        {
            key = string.Empty;
            value = string.Empty;
            return false;
        }

        var eq = trimmed.IndexOf('=');
        if (eq <= 0)
        {
            key = string.Empty;
            value = string.Empty;
            return false;
        }

        key = trimmed[..eq].Trim();
        value = trimmed[(eq + 1)..].Trim();
        return key.Length > 0;
    }
}

public static class BindingsIniStore
{
    public static readonly string[] CoreOptionKeys =
    [
        "Sensitivity", "AimSensitivity", "NativeAim", "InvertY", "MenuMouse",
        "Prompts", "AutoPadLayout", "KeyboardDriving", "VehicleAutoCenter",
        "NativeActions", "WheelWeaponSwitch", "SprintMode", "GasRiseMs", "GasFallMs",
        "AircraftBumperYaw", "WalkScale"
    ];

    public static readonly string[] ActionBindingKeys =
    [
        "MoveUp", "MoveDown", "MoveLeft", "MoveRight", "Sprint", "Walk",
        "RT", "LT", "A", "B", "X", "Y", "LB", "RB", "LS", "RS",
        "Menu", "View", "DpadUp", "DpadDown", "DpadLeft", "DpadRight",
        "LookUp", "LookDown", "LookLeft", "LookRight",
        "Headlights", "QuickThrow", "SwitchShoulder", "Dive", "VehicleAim",
        "Horn", "Handbrake", "Focus", "RightStickMouse",
        "AircraftYawLeft", "AircraftYawRight", "AircraftPitchForward", "AircraftPitchBack",
        "AircraftRollLeft", "AircraftRollRight", "AircraftFire", "AircraftGear"
    ];

    public static BindingsIniDocument Load(string path)
    {
        if (!File.Exists(path))
        {
            return BindingsIniDocument.Parse("# Created by Ditto launcher.\n");
        }
        return BindingsIniDocument.Parse(File.ReadAllText(path, new UTF8Encoding(false)));
    }

    public static void Save(string path, BindingsIniDocument doc)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var tmpPath = $"{path}.ditto.{Environment.ProcessId}.tmp";
        File.WriteAllText(tmpPath, doc.ToText(), new UTF8Encoding(false));
        File.Move(tmpPath, path, overwrite: true);
    }
}
