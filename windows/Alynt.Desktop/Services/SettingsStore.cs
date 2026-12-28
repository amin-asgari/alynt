using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Alynt.Desktop.Services;

public sealed class SettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
    };

    private readonly string _directoryPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Alynt");
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    private string SettingsPath => Path.Combine(_directoryPath, "settings.json");

    public AlyntSettings Load()
    {
        try
        {
            if (!File.Exists(SettingsPath))
            {
                return new AlyntSettings();
            }
            return JsonSerializer.Deserialize<AlyntSettings>(File.ReadAllText(SettingsPath), JsonOptions)
                ?? new AlyntSettings();
        }
        catch (JsonException)
        {
            return new AlyntSettings();
        }
        catch (IOException)
        {
            return new AlyntSettings();
        }
        catch (UnauthorizedAccessException)
        {
            return new AlyntSettings();
        }
    }

    public async Task SaveAsync(AlyntSettings settings, CancellationToken cancellationToken = default)
    {
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(_directoryPath);
            var temporaryPath = SettingsPath + ".tmp";
            var json = JsonSerializer.Serialize(settings, JsonOptions);
            await File.WriteAllTextAsync(temporaryPath, json, cancellationToken).ConfigureAwait(false);
            File.Move(temporaryPath, SettingsPath, overwrite: true);
        }
        finally
        {
            _writeLock.Release();
        }
    }
}
