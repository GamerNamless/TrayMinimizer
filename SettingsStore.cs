using System.Text.Json;

namespace TrayMinimizer;

internal sealed class SettingsStore
{
    private sealed class SettingsModel
    {
        public HashSet<string> IgnoredProcesses { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, int> ProcessOffsetX { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private readonly string _path;
    private readonly object _sync = new();
    private SettingsModel _model = new();

    public SettingsStore()
    {
        string dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "TrayMinimizer");
        _path = Path.Combine(dir, "settings.json");
        Load();
    }

    public bool IsIgnored(string processName)
    {
        if (string.IsNullOrWhiteSpace(processName)) return false;
        lock (_sync)
        {
            return _model.IgnoredProcesses.Contains(processName);
        }
    }

    public IReadOnlyList<string> GetIgnoredProcesses()
    {
        lock (_sync)
        {
            return _model.IgnoredProcesses.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
        }
    }

    public void SetIgnored(string processName, bool ignored)
    {
        if (string.IsNullOrWhiteSpace(processName)) return;
        lock (_sync)
        {
            if (ignored)
                _model.IgnoredProcesses.Add(processName);
            else
                _model.IgnoredProcesses.Remove(processName);
            SaveLocked();
        }
    }

    public int GetOffsetX(string processName)
    {
        if (string.IsNullOrWhiteSpace(processName)) return 0;
        lock (_sync)
        {
            return _model.ProcessOffsetX.TryGetValue(processName, out int val) ? val : 0;
        }
    }

    public void AdjustOffsetX(string processName, int deltaLogicalPx)
    {
        if (string.IsNullOrWhiteSpace(processName)) return;
        lock (_sync)
        {
            int cur = _model.ProcessOffsetX.TryGetValue(processName, out int v) ? v : 0;
            int next = Math.Clamp(cur + deltaLogicalPx, -300, 300);
            if (next == 0)
                _model.ProcessOffsetX.Remove(processName);
            else
                _model.ProcessOffsetX[processName] = next;
            SaveLocked();
        }
    }

    public void ResetOffsetX(string processName)
    {
        if (string.IsNullOrWhiteSpace(processName)) return;
        lock (_sync)
        {
            if (_model.ProcessOffsetX.Remove(processName))
            {
                SaveLocked();
            }
        }
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(_path)) return;
            string json = File.ReadAllText(_path);
            SettingsModel? loaded = JsonSerializer.Deserialize<SettingsModel>(json);
            if (loaded != null)
            {
                _model = new SettingsModel
                {
                    IgnoredProcesses = new HashSet<string>(loaded.IgnoredProcesses ?? [], StringComparer.OrdinalIgnoreCase),
                    ProcessOffsetX = new Dictionary<string, int>(loaded.ProcessOffsetX ?? [], StringComparer.OrdinalIgnoreCase)
                };
            }
        }
        catch
        {
            _model = new SettingsModel();
        }
    }

    private void SaveLocked()
    {
        try
        {
            string? dir = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string json = JsonSerializer.Serialize(_model, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(_path, json);
        }
        catch
        {
            // Ignore disk write failure.
        }
    }
}
