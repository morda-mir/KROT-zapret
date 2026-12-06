using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using KROT.Core.Models;
using KROT.Infrastructure.Storage;
using Xunit;

namespace KROT.Infrastructure.Tests;

public sealed class AtomicJsonSettingsStoreTests : IDisposable
{
    private readonly string _directory = Path.Combine(
        Path.GetTempPath(),
        "KROT-tests",
        Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task SaveAndLoad_RoundTripsSettingsAndCreatesBackup()
    {
        var path = Path.Combine(_directory, "settings.json");
        var store = new AtomicJsonSettingsStore(path);
        var settings = new KrotSettings
        {
            Language = "en",
            DetailedLogs = true,
            TelegramProxyConfigured = true,
            LastUpdateNotificationVersion = "1.1",
            LastUpdateNotificationUtc = new DateTime(2026, 7, 29, 10, 0, 0, DateTimeKind.Utc)
        };

        await store.SaveAsync(settings, CancellationToken.None);
        settings.Language = "ru";
        await store.SaveAsync(settings, CancellationToken.None);
        var loaded = await store.LoadAsync(CancellationToken.None);

        Assert.Equal("ru", loaded.Language);
        Assert.True(loaded.DetailedLogs);
        Assert.True(loaded.TelegramProxyConfigured);
        Assert.True(KrotSettings.IsValidTelegramProxySecret(
            loaded.TelegramProxySecret));
        Assert.Equal("1.1", loaded.LastUpdateNotificationVersion);
        Assert.Equal(settings.LastUpdateNotificationUtc, loaded.LastUpdateNotificationUtc);
        Assert.True(File.Exists(path + ".bak"));
        Assert.False(File.Exists(path + ".tmp"));
    }

    [Fact]
    public async Task Load_ReplacesDefaultsAndRemovesDuplicateServices()
    {
        var path = Path.Combine(_directory, "settings.json");
        Directory.CreateDirectory(_directory);
        File.WriteAllText(
            path,
            "{\"Services\":[{\"Id\":0,\"IsEnabled\":true},{\"Id\":0,\"IsEnabled\":false},{\"Id\":3,\"IsEnabled\":true},{\"Id\":4,\"IsEnabled\":true}]}");

        var loaded = await new AtomicJsonSettingsStore(path)
            .LoadAsync(CancellationToken.None);

        Assert.Equal(3, loaded.Services.Count);
        Assert.Equal(KrotSettings.CurrentSchemaVersion, loaded.SchemaVersion);
        Assert.True(loaded.Services.Single(x => x.Id == ServiceId.Discord).IsEnabled);
        Assert.False(loaded.Services.Single(x => x.Id == ServiceId.Telegram).IsEnabled);
        Assert.DoesNotContain("\"Id\": 3", File.ReadAllText(path));
        Assert.DoesNotContain("\"Id\": 4", File.ReadAllText(path));
    }

    [Fact]
    public async Task Load_NormalizesNullLanguageAndServices()
    {
        var path = Path.Combine(_directory, "settings.json");
        Directory.CreateDirectory(_directory);
        File.WriteAllText(path, "{\"Language\":null,\"Services\":null}");

        var loaded = await new AtomicJsonSettingsStore(path)
            .LoadAsync(CancellationToken.None);

        Assert.Equal("ru", loaded.Language);
        Assert.Equal(3, loaded.Services.Count);
        Assert.All(loaded.Services, service => Assert.False(service.IsEnabled));
        Assert.True(KrotSettings.IsValidTelegramProxySecret(
            loaded.TelegramProxySecret));
    }

    [Fact]
    public async Task Load_PreservesCompatiblePreferencesWhenOlderFieldsCannotBeRead()
    {
        var path = Path.Combine(_directory, "settings.json");
        Directory.CreateDirectory(_directory);
        const string validSecret = "11223344556677889900112233445566";
        File.WriteAllText(path, """
            {"SchemaVersion":3,"Language":"en","AutoStart":true,"RestoreEnabledState":true,
             "DetailedLogs":{"oldFormat":true},"TelegramProxyConfigured":true,
             "TelegramProxySecret":"11223344556677889900112233445566",
             "Services":[{"Id":1,"IsEnabled":true},{"Id":"missing-service","IsEnabled":true},null]}
            """);

        var loaded = await new AtomicJsonSettingsStore(path).LoadAsync(CancellationToken.None);

        Assert.Equal(KrotSettings.CurrentSchemaVersion, loaded.SchemaVersion);
        Assert.Equal("en", loaded.Language);
        Assert.True(loaded.AutoStart);
        Assert.True(loaded.RestoreEnabledState);
        Assert.False(loaded.DetailedLogs);
        Assert.Equal(validSecret, loaded.TelegramProxySecret);
        Assert.True(loaded.TelegramProxyConfigured);
        Assert.Equal(ServiceId.YouTube, Assert.Single(loaded.Services, service => service.IsEnabled).Id);
        Assert.DoesNotContain("missing-service", File.ReadAllText(path));
    }

    [Fact]
    public async Task Load_ReturnsDefaultsWhenMainAndBackupAreInvalid()
    {
        var path = Path.Combine(_directory, "settings.json");
        Directory.CreateDirectory(_directory);
        File.WriteAllText(path, "{invalid");
        File.WriteAllText(path + ".bak", "{also-invalid");

        var loaded = await new AtomicJsonSettingsStore(path)
            .LoadAsync(CancellationToken.None);

        Assert.Equal("ru", loaded.Language);
        Assert.Equal(3, loaded.Services.Count);
        Assert.DoesNotContain("invalid", File.ReadAllText(path));
    }

    [Fact]
    public async Task Load_ReplacesOversizedSettingsWithoutReadingThem()
    {
        var path = Path.Combine(_directory, "settings.json");
        Directory.CreateDirectory(_directory);
        File.WriteAllText(path, new string('x', (1024 * 1024) + 1));

        var loaded = await new AtomicJsonSettingsStore(path)
            .LoadAsync(CancellationToken.None);

        Assert.Equal(KrotSettings.CurrentSchemaVersion, loaded.SchemaVersion);
        Assert.InRange(new FileInfo(path).Length, 1, 1024 * 1024);
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }
}
