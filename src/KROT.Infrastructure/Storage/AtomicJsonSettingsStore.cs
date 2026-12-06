using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using KROT.Core.Contracts;
using KROT.Core.Models;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace KROT.Infrastructure.Storage;

public sealed class AtomicJsonSettingsStore : ISettingsStore
{
    private const long MaxSettingsBytes = 1024 * 1024;
    private readonly string _path;
    private readonly SemaphoreSlim _saveGate = new(1, 1);
    private readonly JsonSerializerSettings _serializerSettings = new()
    {
        Formatting = Formatting.Indented,
        MissingMemberHandling = MissingMemberHandling.Ignore,
        ObjectCreationHandling = ObjectCreationHandling.Replace
    };

    public AtomicJsonSettingsStore(string? path = null)
    {
        _path = path ?? AppPaths.SettingsFile;
    }

    public async Task<KrotSettings> LoadAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(_path))
        {
            return new KrotSettings();
        }

        try
        {
            var json = await ReadAllTextAsync(_path, cancellationToken).ConfigureAwait(false);
            var loaded = ReadCompatibleSettings(json, out var repaired);
            return await NormalizeAndPersistAsync(loaded, repaired, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception mainException)
            when (mainException is JsonException or InvalidDataException)
        {
            var backup = _path + ".bak";
            if (!File.Exists(backup))
            {
                var defaults = new KrotSettings();
                await SaveAsync(defaults, cancellationToken).ConfigureAwait(false);
                return defaults;
            }

            try
            {
                var json = await ReadAllTextAsync(backup, cancellationToken).ConfigureAwait(false);
                var loaded = ReadCompatibleSettings(json, out _);
                var normalized = Normalize(loaded);
                await SaveAsync(normalized, cancellationToken).ConfigureAwait(false);
                return normalized;
            }
            catch (Exception backupException)
                when (backupException is JsonException or InvalidDataException)
            {
                var defaults = new KrotSettings();
                await SaveAsync(defaults, cancellationToken).ConfigureAwait(false);
                return defaults;
            }
        }
    }

    private KrotSettings ReadCompatibleSettings(string json, out bool repaired)
    {
        var document = JObject.Parse(json);
        var serializer = JsonSerializer.Create(_serializerSettings);
        var removedValue = false;
        if (document.GetValue(nameof(KrotSettings.Services), StringComparison.OrdinalIgnoreCase) is JArray services)
        {
            foreach (var token in services.ToArray())
            {
                try
                {
                    if (token is JObject service
                        && service.GetValue(nameof(ServiceSelection.Id), StringComparison.OrdinalIgnoreCase) != null
                        && service.ToObject<ServiceSelection>(serializer) != null)
                    {
                        continue;
                    }
                }
                catch (JsonException)
                {
                    // Skip incompatible service entries as a unit.
                }

                token.Remove();
                removedValue = true;
            }
        }

        serializer.Error += (_, args) =>
        {
            if (args.ErrorContext.Error is JsonException
                && !string.IsNullOrEmpty(args.ErrorContext.Path))
            {
                args.ErrorContext.Handled = true;
                removedValue = true;
            }
        };
        var settings = document.ToObject<KrotSettings>(serializer) ?? new KrotSettings();
        repaired = removedValue;
        return settings;
    }

    public async Task SaveAsync(KrotSettings settings, CancellationToken cancellationToken)
    {
        await _saveGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var directory = Path.GetDirectoryName(_path)
                ?? throw new InvalidOperationException("Settings path has no directory.");
            Directory.CreateDirectory(directory);

            var temporaryPath = _path + ".tmp";
            var backupPath = _path + ".bak";
            var json = JsonConvert.SerializeObject(settings, _serializerSettings);

            using (var stream = new FileStream(
                       temporaryPath,
                       FileMode.Create,
                       FileAccess.Write,
                       FileShare.None,
                       4096,
                       useAsync: true))
            using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
            {
                await writer.WriteAsync(json).ConfigureAwait(false);
                await writer.FlushAsync().ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }

            cancellationToken.ThrowIfCancellationRequested();

            if (File.Exists(_path))
            {
                File.Replace(temporaryPath, _path, backupPath, ignoreMetadataErrors: true);
            }
            else
            {
                File.Move(temporaryPath, _path);
            }
        }
        finally
        {
            _saveGate.Release();
        }
    }

    private static async Task<string> ReadAllTextAsync(string path, CancellationToken cancellationToken)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, true);
        if (stream.Length > MaxSettingsBytes)
        {
            throw new InvalidDataException("Settings file exceeds the safe size limit.");
        }

        using var reader = new StreamReader(stream, Encoding.UTF8, true);
        var value = await reader.ReadToEndAsync().ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return value;
    }

    private static KrotSettings Normalize(KrotSettings settings)
    {
        var telegramSecretWasInvalid =
            !KrotSettings.IsValidTelegramProxySecret(settings.TelegramProxySecret);
        settings.SchemaVersion = KrotSettings.CurrentSchemaVersion;
        settings.Language = string.Equals(
            settings.Language,
            "en",
            StringComparison.OrdinalIgnoreCase)
            ? "en"
            : "ru";
        settings.LastUpdateNotificationVersion ??= string.Empty;
        if (telegramSecretWasInvalid)
        {
            settings.TelegramProxySecret = KrotSettings.CreateTelegramProxySecret();
            settings.TelegramProxyConfigured = false;
        }
        settings.Services = (settings.Services ?? new())
            .Where(x => Enum.IsDefined(typeof(ServiceId), x.Id))
            .GroupBy(x => x.Id)
            .Select(x => x.First())
            .ToList();

        foreach (ServiceId serviceId in Enum.GetValues(typeof(ServiceId)))
        {
            if (settings.Services.All(x => x.Id != serviceId))
            {
                settings.Services.Add(new ServiceSelection
                {
                    Id = serviceId,
                    IsEnabled = false
                });
            }
        }

        return settings;
    }

    private async Task<KrotSettings> NormalizeAndPersistAsync(
        KrotSettings settings,
        bool repaired,
        CancellationToken cancellationToken)
    {
        var requiresRewrite = repaired
            || settings.SchemaVersion != KrotSettings.CurrentSchemaVersion
            || !string.Equals(settings.Language, "ru", StringComparison.OrdinalIgnoreCase)
               && !string.Equals(settings.Language, "en", StringComparison.OrdinalIgnoreCase)
            || settings.LastUpdateNotificationVersion == null
            || !KrotSettings.IsValidTelegramProxySecret(settings.TelegramProxySecret)
            || settings.Services == null
            || settings.Services.Count != Enum.GetValues(typeof(ServiceId)).Length
            || settings.Services.Any(item => !Enum.IsDefined(typeof(ServiceId), item.Id))
            || settings.Services.GroupBy(item => item.Id).Any(group => group.Count() > 1);
        var normalized = Normalize(settings);
        if (requiresRewrite)
        {
            await SaveAsync(normalized, cancellationToken).ConfigureAwait(false);
        }

        return normalized;
    }
}
