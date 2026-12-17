using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Vault.Core;

/// Stands in for Foundation's UserDefaults: small, non-secret settings kept outside the vault.
///
/// On macOS the system stores them. Here an instance is either in memory (tests, and the
/// standard instance until the app attaches a file) or backed by one JSON file that is rewritten
/// atomically on every change. Like the original, it never throws: an unreadable file reads as
/// empty and a failed write leaves the value in memory only.
public sealed class UserDefaults
{
    private readonly Lock gate = new();
    private readonly Dictionary<string, JsonNode> values = new(StringComparer.Ordinal);
    private string? path;

    /// The process-wide instance (`UserDefaults.standard`). In memory until `Attach` is called,
    /// so a test can never touch the real preferences.
    public static UserDefaults Standard { get; } = new();

    /// An empty, in-memory instance (`UserDefaults(suiteName:)` in the Swift tests).
    public UserDefaults() { }

    /// An instance backed by the JSON file at `path`.
    public UserDefaults(string path) => Attach(path);

    /// Backs this instance with the file at `path` and loads what the file holds. Values set
    /// before the call are kept and win over the file.
    public void Attach(string path)
    {
        lock (gate)
        {
            this.path = path;
            foreach (var (key, value) in Load(path))
            {
                _ = values.TryAdd(key, value);
            }
        }
    }

    public byte[]? Data(string forKey)
    {
        lock (gate)
        {
            if (!values.TryGetValue(forKey, out var node) || node is not JsonObject box) { return null; }
            if (box["data"] is not JsonValue text || !text.TryGetValue<string>(out var base64)) { return null; }
            try { return Convert.FromBase64String(base64); }
            catch (FormatException) { return null; }
        }
    }

    public string? String(string forKey)
    {
        lock (gate)
        {
            return values.TryGetValue(forKey, out var node) && node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
        }
    }

    /// Zero when the key is missing or not a number, as in Foundation.
    public double Double(string forKey)
    {
        lock (gate)
        {
            return values.TryGetValue(forKey, out var node) && node is JsonValue value && value.TryGetValue<double>(out var number) ? number : 0;
        }
    }

    /// Zero when the key is missing or not a whole number, as in Foundation.
    public int Integer(string forKey)
    {
        var number = Double(forKey);
        return number == Math.Floor(number) && number is >= int.MinValue and <= int.MaxValue ? (int)number : 0;
    }

    /// False when the key is missing or not a boolean, as in Foundation.
    public bool Bool(string forKey)
    {
        lock (gate)
        {
            return values.TryGetValue(forKey, out var node) && node is JsonValue value && value.TryGetValue<bool>(out var flag) && flag;
        }
    }

    public bool HasValue(string forKey)
    {
        lock (gate) { return values.ContainsKey(forKey); }
    }

    public void Set(byte[] value, string forKey) => Store(forKey, new JsonObject { ["data"] = Convert.ToBase64String(value) });

    public void Set(string value, string forKey) => Store(forKey, JsonValue.Create(value));

    public void Set(double value, string forKey) => Store(forKey, double.IsFinite(value) ? JsonValue.Create(value) : null);

    public void Set(int value, string forKey) => Store(forKey, JsonValue.Create((double)value));

    public void Set(bool value, string forKey) => Store(forKey, JsonValue.Create(value));

    public void RemoveObject(string forKey) => Store(forKey, null);

    private void Store(string key, JsonNode? value)
    {
        lock (gate)
        {
            if (value is null)
            {
                if (!values.Remove(key)) { return; }
            }
            else
            {
                values[key] = value;
            }
            if (path is not null) { Save(path); }
        }
    }

    private void Save(string path)
    {
        var document = new JsonObject();
        foreach (var key in values.Keys.Order(StringComparer.Ordinal))
        {
            document[key] = values[key].DeepClone();
        }
        var temporary = path + "." + Environment.ProcessId.ToString(CultureInfo.InvariantCulture) + ".new";
        try
        {
            var folder = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(folder)) { _ = Directory.CreateDirectory(folder); }
            File.WriteAllBytes(temporary, Encoding.UTF8.GetBytes(document.ToJsonString(new JsonSerializerOptions { WriteIndented = true })));
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // UserDefaults never reports a failed write; the value stays available in memory.
            try { File.Delete(temporary); }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
        }
    }

    private static Dictionary<string, JsonNode> Load(string path)
    {
        var loaded = new Dictionary<string, JsonNode>(StringComparer.Ordinal);
        try
        {
            if (!File.Exists(path)) { return loaded; }
            if (JsonNode.Parse(File.ReadAllBytes(path)) is not JsonObject document) { return loaded; }
            foreach (var (key, value) in document)
            {
                if (value is not null) { loaded[key] = value.DeepClone(); }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            loaded.Clear();
        }
        return loaded;
    }
}
