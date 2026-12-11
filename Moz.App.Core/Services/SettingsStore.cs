using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Moz.App.Core.Models;

namespace Moz.App.Core.Services;

[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(AppSettings))]
[JsonSerializable(typeof(ConnectionProfile))]
[JsonSerializable(typeof(BrowserSession))]
[JsonSerializable(typeof(SplitTunnelSettings))]
[JsonSerializable(typeof(ConnectionTuningSettings))]
[JsonSerializable(typeof(SplitTunnelMode))]
[JsonSerializable(typeof(SplitAppRule))]
[JsonSerializable(typeof(SplitRuleDictionary))]
internal partial class SettingsJsonContext : JsonSerializerContext
{
}

public sealed class SettingsStore
{
    private static readonly System.Threading.SemaphoreSlim FileLock = new(1, 1);
    private readonly string _path;

    public SettingsStore()
    {
        var root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        _path = System.IO.Path.Combine(root, Moz.App.Core.Hosting.AppIdentity.DataFolderName, "avalonia-settings.json");
    }

    public string Path => _path;

    /// <summary>
    /// Reads only the saved theme name, synchronously, so a frontend can apply its theme before the first window
    /// draws (the full load is async and finishes after the window is shown). Returns null when unknown.
    /// </summary>
    /// <summary>
    /// The saved theme and mode, read synchronously so the frontend can style its first frame; nulls when unknown.
    /// </summary>
    public (string? Theme, string? Mode) PeekTheme()
    {
        try
        {
            if (!File.Exists(_path)) return (null, null);
            using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var document = JsonDocument.Parse(stream);
            return (Read(nameof(AppSettings.Theme)), Read(nameof(AppSettings.ThemeMode)));

            string? Read(string name) =>
                document.RootElement.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                    ? value.GetString()
                    : null;
        }
        catch
        {
            return (null, null);
        }
    }

    public async Task<AppSettings> LoadAsync()
    {
        await FileLock.WaitAsync();
        try
        {
            for (int i = 0; i < 5; i++)
            {
                try
                {
                    if (!File.Exists(_path))
                        return new AppSettings();
                    await using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read);
                    return await JsonSerializer.DeserializeAsync(stream, SettingsJsonContext.Default.AppSettings) ?? new AppSettings();
                }
                catch (IOException)
                {
                    if (i == 4) throw;
                    await Task.Delay(100);
                }
            }
            return new AppSettings();
        }
        catch
        {
            return new AppSettings();
        }
        finally
        {
            FileLock.Release();
        }
    }

    public async Task SaveAsync(AppSettings settings)
    {
        await FileLock.WaitAsync();
        try
        {
            var directory = System.IO.Path.GetDirectoryName(_path)!;
            Directory.CreateDirectory(directory);
            var temporaryPath = _path + ".tmp";

            for (int i = 0; i < 5; i++)
            {
                try
                {
                    await using (var stream = new FileStream(temporaryPath, FileMode.Create, FileAccess.Write, FileShare.None))
                        await JsonSerializer.SerializeAsync(stream, settings, SettingsJsonContext.Default.AppSettings);
                    File.Move(temporaryPath, _path, true);
                    break;
                }
                catch (IOException)
                {
                    if (i == 4) throw;
                    await Task.Delay(100);
                }
            }
        }
        finally
        {
            FileLock.Release();
        }
    }
}
