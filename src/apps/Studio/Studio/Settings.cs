using System;
using System.IO;
using System.Text.Json.Serialization;

namespace Unison.Studio;

[JsonSerializable(typeof(System.Collections.Generic.Dictionary<string, string>))]
internal sealed partial class PreferencesJson : JsonSerializerContext;

/// <summary>Small settings, as text by key.</summary>
public interface ISettings
{
    /// <summary>A setting; null when never set.</summary>
    /// <param name="key">The setting identifier.</param>
    /// <returns>The stored value, or null if absent.</returns>
    string? Get(string key);

    /// <summary>Sets a setting.</summary>
    /// <param name="key">The setting identifier.</param>
    /// <param name="value">The value to persist.</param>
    void Set(string key, string value);

    /// <summary>Removes all settings under an account-specific prefix.</summary>
    /// <param name="prefix">An ordinal prefix including the account delimiter.</param>
    void RemovePrefix(string prefix);
}

/// <summary>Settings kept in a JSON file, cached in memory to avoid synchronous UI-thread disk reads.</summary>
public sealed class FileSettings(string file) : ISettings
{
    private readonly object _lock = new();
    private System.Collections.Generic.Dictionary<string, string>? _cache;

    /// <inheritdoc/>
    public string? Get(string key)
    {
        lock (_lock)
        {
            _cache ??= Load();
            return _cache.TryGetValue(key, out string? value) ? value : null;
        }
    }

    /// <inheritdoc/>
    public void Set(string key, string value)
    {
        lock (_lock)
        {
            _cache ??= Load();
            var updated = new System.Collections.Generic.Dictionary<string, string>(_cache) { [key] = value };
            Commit(updated);
        }
    }

    /// <inheritdoc/>
    public void RemovePrefix(string prefix)
    {
        lock (_lock)
        {
            _cache ??= Load();
            var updated = new System.Collections.Generic.Dictionary<string, string>(_cache);
            foreach (var key in _cache.Keys)
                if (key.StartsWith(prefix, StringComparison.Ordinal))
                    updated.Remove(key);
            if (updated.Count != _cache.Count)
                Commit(updated);
        }
    }

    private void Commit(System.Collections.Generic.Dictionary<string, string> updated)
    {
        // Publish the cache only after the replacement has succeeded.
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        string temp = file + ".tmp";
        try
        {
            File.WriteAllText(temp, System.Text.Json.JsonSerializer.Serialize(updated, PreferencesJson.Default.DictionaryStringString));
            File.Move(temp, file, true);
            _cache = updated;
        }
        finally
        {
            File.Delete(temp);
        }
    }

    private System.Collections.Generic.Dictionary<string, string> Load()
    {
        try
        {
            return File.Exists(file)
                ? System.Text.Json.JsonSerializer.Deserialize(File.ReadAllText(file), PreferencesJson.Default.DictionaryStringString) ?? []
                : [];
        }
        catch (Exception exception) when (exception is IOException or System.Text.Json.JsonException)
        {
            return [];
        }
    }
}

/// <summary>Settings kept only while the app runs.</summary>
public sealed class MemorySettings : ISettings
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _values = new();

    /// <inheritdoc/>
    public string? Get(string key) => _values.TryGetValue(key, out string? value) ? value : null;

    /// <inheritdoc/>
    public void Set(string key, string value) => _values[key] = value;

    /// <inheritdoc/>
    public void RemovePrefix(string prefix)
    {
        foreach (var key in _values.Keys)
            if (key.StartsWith(prefix, StringComparison.Ordinal))
                _values.TryRemove(key, out _);
    }
}
