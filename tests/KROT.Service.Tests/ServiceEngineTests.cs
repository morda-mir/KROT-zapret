using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using KROT.Core.Contracts;
using KROT.Core.Models;
using KROT.Core.States;
using KROT.Diagnostics.FieldTesting;
using KROT.Service.Hosting;
using KROT.Zapret.Processes;
using KROT.Zapret.Profiles;
using Xunit;

namespace KROT.Service.Tests;

public sealed class ServiceEngineTests
{
    [Fact]
    public async Task FakeRuntime_StartAndStop_LeavesNoOwnedProcesses()
    {
        var processManager = new FakeZapretProcessManager();
        var log = new RecordingLog();
        var engine = CreateEngine(processManager, log);
        var options = Options(detailedLogs: false);

        await engine.StartAsync(options, CancellationToken.None);

        Assert.Equal(AppState.Running, engine.Snapshot.AppState);
        Assert.NotEmpty(processManager.OwnedProcesses);
        Assert.Contains(log.InfoEvents, item => item == "runtime.starting");
        Assert.False(log.Detailed);

        await engine.StopAsync(CancellationToken.None);

        Assert.Equal(AppState.Off, engine.Snapshot.AppState);
        Assert.Empty(processManager.OwnedProcesses);
        Assert.Contains(log.InfoEvents, item => item == "runtime.stopped");
    }

    [Fact]
    public async Task StopDuringStart_CancelsStartAndWaitsForCleanup()
    {
        var processManager = new BlockingProcessManager();
        var log = new RecordingLog();
        var engine = CreateEngine(processManager, log);
        var startTask = engine.StartAsync(Options(detailedLogs: true), CancellationToken.None);
        await processManager.StartEntered.Task;

        var stopTask = engine.StopAsync(CancellationToken.None);
        var completed = await Task.WhenAny(stopTask, Task.Delay(TimeSpan.FromSeconds(5)));

        Assert.Same(stopTask, completed);
        await stopTask;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await startTask);
        Assert.Equal(AppState.Off, engine.Snapshot.AppState);
        Assert.Empty(processManager.OwnedProcesses);
        Assert.Equal(1, processManager.StopAllCount);
        Assert.True(log.Detailed);
    }

    [Fact]
    public async Task FailedStart_CleansOwnedProcessesAndRecordsBothErrors()
    {
        var processManager = new FailingProcessManager();
        var log = new RecordingLog();
        var engine = CreateEngine(processManager, log);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => engine.StartAsync(Options(detailedLogs: false), CancellationToken.None));

        Assert.Equal(AppState.FatalError, engine.Snapshot.AppState);
        Assert.Empty(processManager.OwnedProcesses);
        Assert.Equal(1, processManager.StopAllCount);
        Assert.Contains(log.ErrorEvents, item => item == "runtime.start.failed");
    }

    [Fact]
    public async Task DetailedSetting_IsAppliedForEveryNewSession()
    {
        var processManager = new FakeZapretProcessManager();
        var log = new RecordingLog();
        var engine = CreateEngine(processManager, log);

        await engine.StartAsync(Options(detailedLogs: true), CancellationToken.None);
        Assert.True(log.Detailed);
        await engine.StopAsync(CancellationToken.None);

        await engine.StartAsync(Options(detailedLogs: false), CancellationToken.None);
        Assert.False(log.Detailed);
        await engine.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Telegram_StartRefreshAndStop_TracksProxyState()
    {
        var processManager = new FakeZapretProcessManager();
        var telegramProxyManager = new FakeTelegramProxyManager();
        var log = new RecordingLog();
        var engine = CreateEngine(
            processManager,
            log,
            telegramProxyManager: telegramProxyManager);
        var options = new KrotStartOptions
        {
            TelegramProxySecret = "00112233445566778899aabbccddeeff"
        };
        options.Services.Add(ServiceId.Telegram);

        await engine.StartAsync(options, CancellationToken.None);

        Assert.True(telegramProxyManager.IsRunning);
        Assert.Equal(
            ChannelState.WorkingPreset,
            engine.Snapshot.Channels.Single(item =>
                item.ServiceId == ServiceId.Telegram
                && item.ChannelId == "proxy").State);

        await engine.RefreshServiceAsync(ServiceId.Telegram, CancellationToken.None);
        Assert.True(telegramProxyManager.IsRunning);

        await engine.StopAsync(CancellationToken.None);
        Assert.False(telegramProxyManager.IsRunning);
    }

    [Fact]
    public async Task HealthMonitor_SingleTransientFailure_KeepsWorkingState()
    {
        var processManager = new FakeZapretProcessManager();
        var log = new RecordingLog();
        var engine = CreateEngine(processManager, log);
        var options = new KrotStartOptions();
        options.Services.Add(ServiceId.YouTube);

        await engine.StartAsync(options, CancellationToken.None);
        engine.ApplyUnconfirmedTcpReachability(
            new Dictionary<ServiceId, bool>
            {
                [ServiceId.YouTube] = false
            });

        Assert.Equal(ChannelState.WorkingPreset, Channel(engine, ServiceId.YouTube, "site").State);
        Assert.Equal(ChannelState.WorkingPreset, Channel(engine, ServiceId.YouTube, "video").State);

        await engine.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task HealthMonitor_BackgroundProbeKeepsConfirmedYouTubeIndicators()
    {
        var processManager = new OutputProcessManager();
        var checking = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var complete = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var probeCalls = 0;
        var probe = new CallbackProbe(_ =>
        {
            if (Interlocked.Increment(ref probeCalls) == 1)
            {
                return Task.FromResult(true);
            }

            checking.TrySetResult(true);
            return complete.Task;
        });
        var engine = CreateEngine(
            processManager,
            new RecordingLog(),
            probe: probe,
            isFakeRuntime: false,
            healthCheckInterval: TimeSpan.FromMilliseconds(30));
        var options = new KrotStartOptions();
        options.Services.Add(ServiceId.YouTube);

        await engine.StartAsync(options, CancellationToken.None);
        try
        {
            processManager.Emit("KROT_UDP_WINNER|youtube_quic|quic-01-google-r6");
            await WaitUntilAsync(() => checking.Task.IsCompleted, TimeSpan.FromSeconds(5));

            Assert.Equal(ChannelState.WorkingPreset, Channel(engine, ServiceId.YouTube, "site").State);
            Assert.Equal(ChannelState.WorkingPreset, Channel(engine, ServiceId.YouTube, "video").State);
        }
        finally
        {
            complete.TrySetResult(true);
            await engine.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task HealthMonitor_ReplacesOnlyTheFailedServiceProfile()
    {
        var processManager = new OutputProcessManager();
        var log = new RecordingLog();
        var youtubeCalls = 0;
        var probe = new CallbackProbe(serviceId =>
        {
            if (serviceId != ServiceId.YouTube)
            {
                return true;
            }

            var call = Interlocked.Increment(ref youtubeCalls);
            if (call == 2)
            {
                throw new IOException("Synthetic health probe failure.");
            }

            return call is 1 or 4 || processManager.MainArguments
                .SkipWhile(argument => !argument.EndsWith("youtube.txt"))
                .Contains("--dpi-desync=fake");
        });
        var engine = CreateEngine(
            processManager,
            log,
            probe: probe,
            isFakeRuntime: false,
            healthCheckInterval: TimeSpan.FromMilliseconds(30),
            repairConfirmationDelay: TimeSpan.FromMilliseconds(10));
        var options = Options(detailedLogs: true);
        options.Services.Add(ServiceId.YouTube);

        await engine.StartAsync(options, CancellationToken.None);
        try
        {
            await WaitUntilAsync(
                () => Channel(engine, ServiceId.YouTube, "site").StrategyId == "tcp-02-fake-ts"
                    && log.InfoEvents.Contains("runtime.repair.complete"),
                TimeSpan.FromSeconds(5));

            Assert.Equal(BuiltInStrategyCatalog.DefaultTcpId, Channel(engine, ServiceId.Discord, "text").StrategyId);
            Assert.Equal(0, processManager.RestartVoiceCount);
            Assert.Contains("runtime.health.failed", log.ErrorEvents);
            Assert.Contains("runtime.repair.skipped", log.InfoEvents);
        }
        finally
        {
            await engine.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task YouTubeVideo_FallsBackToConfirmedTcpAfterQuicTimeoutAndRecheck()
    {
        var processManager = new OutputProcessManager();
        var log = new RecordingLog();
        var engine = CreateEngine(
            processManager,
            log,
            udpConfirmationTimeout: TimeSpan.FromMilliseconds(40),
            recentUdpConfirmationGrace: TimeSpan.Zero,
            probe: new CallbackProbe(_ => true));
        var options = new KrotStartOptions();
        options.Services.Add(ServiceId.YouTube);

        await engine.StartAsync(options, CancellationToken.None);
        try
        {
            var tcpStrategy = Channel(engine, ServiceId.YouTube, "site").StrategyId;
            Assert.Equal(ChannelState.WorkingPreset, Channel(engine, ServiceId.YouTube, "video").State);
            Assert.Equal(tcpStrategy, Channel(engine, ServiceId.YouTube, "video").StrategyId);
            processManager.Emit("KROT_UDP_ACTIVITY|youtube_quic");
            processManager.Emit("KROT_UDP_WINNER|youtube_quic|quic-01-google-r6");
            Assert.Equal("quic-01-google-r6", Channel(engine, ServiceId.YouTube, "video").StrategyId);

            processManager.Emit("KROT_UDP_ACTIVITY|youtube_quic");
            Assert.Equal(tcpStrategy, Channel(engine, ServiceId.YouTube, "video").StrategyId);
            await WaitUntilAsync(
                () => log.InfoEvents.Contains("preset.udp.failed"),
                TimeSpan.FromSeconds(2));
            Assert.Equal(ChannelState.WorkingPreset, Channel(engine, ServiceId.YouTube, "video").State);
            Assert.Equal(tcpStrategy, Channel(engine, ServiceId.YouTube, "video").StrategyId);

            processManager.Emit("KROT_UDP_WINNER|youtube_quic|quic-02-google-r11");
            processManager.Emit("KROT_UDP_TRAFFIC|youtube_quic");
            Assert.Equal("quic-02-google-r11", Channel(engine, ServiceId.YouTube, "video").StrategyId);
            await engine.RefreshServiceAsync(ServiceId.YouTube, CancellationToken.None);
            Assert.Equal(1, processManager.RestartVoiceCount);
            Assert.Equal(ChannelState.WorkingPreset, Channel(engine, ServiceId.YouTube, "video").State);
            Assert.Equal(Channel(engine, ServiceId.YouTube, "site").StrategyId, Channel(engine, ServiceId.YouTube, "video").StrategyId);
        }
        finally
        {
            await engine.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task YouTubeVideo_KeepsRecentQuicConfirmationUntilTimeout()
    {
        var processManager = new OutputProcessManager();
        var log = new RecordingLog();
        var engine = CreateEngine(
            processManager,
            log,
            udpConfirmationTimeout: TimeSpan.FromMilliseconds(150));
        var options = new KrotStartOptions();
        options.Services.Add(ServiceId.YouTube);

        await engine.StartAsync(options, CancellationToken.None);
        try
        {
            processManager.Emit("KROT_UDP_WINNER|youtube_quic|quic-01-google-r6");
            processManager.Emit("KROT_UDP_ACTIVITY|youtube_quic");
            Assert.Equal("quic-01-google-r6", Channel(engine, ServiceId.YouTube, "video").StrategyId);

            await WaitUntilAsync(
                () => log.InfoEvents.Contains("preset.udp.failed"),
                TimeSpan.FromSeconds(2));
            Assert.Equal(Channel(engine, ServiceId.YouTube, "site").StrategyId, Channel(engine, ServiceId.YouTube, "video").StrategyId);
            processManager.Emit("KROT_UDP_TRAFFIC|youtube_quic");
            Assert.Equal("quic-01-google-r6", Channel(engine, ServiceId.YouTube, "video").StrategyId);
        }
        finally
        {
            await engine.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task YouTubeVideo_ReportsFailureUntilVideoTrafficRespondsWhenTcpFails()
    {
        var processManager = new OutputProcessManager();
        var engine = CreateEngine(processManager, new RecordingLog());
        var options = new KrotStartOptions();
        options.Services.Add(ServiceId.YouTube);
        await engine.StartAsync(options, CancellationToken.None);
        try
        {
            await engine.RefreshServiceAsync(ServiceId.YouTube, CancellationToken.None);

            Assert.Equal(ChannelState.Failed, Channel(engine, ServiceId.YouTube, "site").State);
            Assert.Equal(ChannelState.Failed, Channel(engine, ServiceId.YouTube, "video").State);

            processManager.Emit("KROT_UDP_TRAFFIC|youtube_quic");
            Assert.Equal(ChannelState.Failed, Channel(engine, ServiceId.YouTube, "site").State);
            Assert.Equal(ChannelState.WorkingPreset, Channel(engine, ServiceId.YouTube, "video").State);
        }
        finally
        {
            await engine.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task DiscordVoice_TracksActivityWinnerAndFailure()
    {
        var processManager = new OutputProcessManager();
        var log = new RecordingLog();
        var engine = CreateEngine(
            processManager,
            log,
            TimeSpan.FromMilliseconds(40),
            TimeSpan.FromMilliseconds(20));

        await engine.StartAsync(Options(detailedLogs: true), CancellationToken.None);
        Assert.Equal(ChannelState.WaitingForActivity, VoiceState(engine));

        processManager.Emit("KROT_UDP_ACTIVITY|discord_voice");
        Assert.Equal(ChannelState.Testing, VoiceState(engine));

        processManager.Emit(
            "KROT_UDP_WINNER|discord_voice|voice-01-fake-r2");
        Assert.Equal(ChannelState.WorkingPreset, VoiceState(engine));

        processManager.Emit("KROT_UDP_ACTIVITY|discord_voice");
        Assert.Equal(ChannelState.WorkingPreset, VoiceState(engine));

        await Task.Delay(TimeSpan.FromMilliseconds(30));
        processManager.Emit("KROT_UDP_ACTIVITY|discord_voice");
        Assert.Equal(ChannelState.Testing, VoiceState(engine));
        processManager.Emit(
            "KROT_UDP_WINNER|discord_voice|voice-01-fake-r2");
        Assert.Equal(ChannelState.WorkingPreset, VoiceState(engine));

        await engine.StopAsync(CancellationToken.None);
        await engine.StartAsync(Options(detailedLogs: true), CancellationToken.None);
        processManager.Emit("KROT_UDP_ACTIVITY|discord_voice");
        Assert.Equal(ChannelState.Testing, VoiceState(engine));

        await WaitUntilAsync(
            () => VoiceState(engine) == ChannelState.Failed,
            TimeSpan.FromSeconds(2));
        Assert.Equal(ChannelState.Failed, VoiceState(engine));
        Assert.Contains(log.InfoEvents, item => item == "preset.udp.failed");

        await engine.RefreshServiceAsync(ServiceId.Discord, CancellationToken.None);
        Assert.Equal(1, processManager.RestartVoiceCount);
        Assert.Equal(ChannelState.WaitingForActivity, VoiceState(engine));

        processManager.Emit("KROT_UDP_ACTIVITY|discord_voice");
        Assert.Equal(ChannelState.Testing, VoiceState(engine));
        await engine.StopAsync(CancellationToken.None);
    }

    private static ServiceEngine CreateEngine(
        IZapretProcessManager processManager,
        ILogService log,
        TimeSpan? udpConfirmationTimeout = null,
        TimeSpan? recentUdpConfirmationGrace = null,
        ITelegramProxyManager? telegramProxyManager = null,
        IPresetReachabilityProbe? probe = null,
        bool isFakeRuntime = true,
        TimeSpan? healthCheckInterval = null,
        TimeSpan? repairConfirmationDelay = null)
    {
        var runtimeRoot = Path.Combine(Path.GetTempPath(), "KROT-service-tests");
        var catalog = new BuiltInPresetCatalog(runtimeRoot);
        var presetSearch = new AdaptivePresetSearchEngine(
            processManager,
            catalog,
            probe ?? new CallbackProbe(_ => false),
            new MemoryPresetCache(),
            log);
        return new ServiceEngine(
            processManager,
            catalog,
            presetSearch,
            new NetworkEnvironmentInspector(),
            new AlwaysOnlineProbe(),
            log,
            isFakeRuntime: isFakeRuntime,
            udpConfirmationTimeout: udpConfirmationTimeout,
            recentUdpConfirmationGrace: recentUdpConfirmationGrace,
            telegramProxyManager: telegramProxyManager,
            healthCheckInterval: healthCheckInterval,
            repairConfirmationDelay: repairConfirmationDelay);
    }

    private static ChannelSnapshot Channel(ServiceEngine engine, ServiceId service, string channel) =>
        engine.Snapshot.Channels.Single(item =>
            item.ServiceId == service && item.ChannelId == channel);

    private static ChannelState VoiceState(ServiceEngine engine) =>
        Channel(engine, ServiceId.Discord, "voice").State;

    private static KrotStartOptions Options(bool detailedLogs)
    {
        var options = new KrotStartOptions
        {
            DetailedLogs = detailedLogs
        };
        options.Services.Add(ServiceId.Discord);
        return options;
    }

    private sealed class RecordingLog : IConfigurableLogService
    {
        public ConcurrentQueue<string> InfoEvents { get; } = new();

        public ConcurrentQueue<string> ErrorEvents { get; } = new();

        public bool Detailed { get; set; }

        public void Info(string eventName, string message) => InfoEvents.Enqueue(eventName);

        public void Detail(string eventName, string message)
        {
            if (Detailed)
            {
                InfoEvents.Enqueue(eventName);
            }
        }

        public void Error(string eventName, string message, Exception? exception = null) =>
            ErrorEvents.Enqueue(eventName);
    }

    private sealed class AlwaysOnlineProbe : IInternetAvailabilityProbe
    {
        public Task<bool> CheckAsync(CancellationToken cancellationToken) =>
            Task.FromResult(true);
    }

    private sealed class CallbackProbe : IPresetReachabilityProbe
    {
        private readonly Func<ServiceId, Task<bool>> _check;

        public CallbackProbe(Func<ServiceId, bool> check)
            : this(serviceId => Task.FromResult(check(serviceId)))
        {
        }

        public CallbackProbe(Func<ServiceId, Task<bool>> check) => _check = check;

        public Task<bool> CheckAsync(
            ServiceId serviceId,
            CancellationToken cancellationToken) =>
            _check(serviceId);
    }

    private sealed class MemoryPresetCache : IPresetSelectionCache
    {
        public Task<PresetSelection?> LoadAsync(
            string networkFingerprint,
            CancellationToken cancellationToken) =>
            Task.FromResult<PresetSelection?>(new PresetSelection());

        public Task SaveAsync(
            string networkFingerprint,
            PresetSelection selection,
            CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }

    private sealed class BlockingProcessManager : IZapretProcessManager
    {
        private readonly List<RuntimeProcessRecord> _owned = new();

        public TaskCompletionSource<bool> StartEntered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int StopAllCount { get; private set; }

        public IReadOnlyCollection<RuntimeProcessRecord> OwnedProcesses =>
            _owned.AsReadOnly();

        public Task StartMainAsync(
            IReadOnlyList<string> arguments,
            CancellationToken cancellationToken) =>
            StartAndBlockAsync(cancellationToken);

        public Task StartVoiceAsync(
            IReadOnlyList<string> arguments,
            CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task RestartMainAsync(
            IReadOnlyList<string> arguments,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task StopMainAsync(CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task RestartVoiceAsync(
            IReadOnlyList<string> arguments,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task StopAllOwnedAsync(CancellationToken cancellationToken)
        {
            StopAllCount++;
            _owned.Clear();
            return Task.CompletedTask;
        }

        private async Task StartAndBlockAsync(CancellationToken cancellationToken)
        {
            _owned.Add(Record("main"));
            StartEntered.TrySetResult(true);
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }
    }

    private sealed class FailingProcessManager : IZapretProcessManager
    {
        private readonly List<RuntimeProcessRecord> _owned = new();

        public int StopAllCount { get; private set; }

        public IReadOnlyCollection<RuntimeProcessRecord> OwnedProcesses =>
            _owned.AsReadOnly();

        public Task StartMainAsync(
            IReadOnlyList<string> arguments,
            CancellationToken cancellationToken)
        {
            _owned.Add(Record("main"));
            throw new InvalidOperationException("Synthetic startup failure.");
        }

        public Task StartVoiceAsync(
            IReadOnlyList<string> arguments,
            CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task RestartMainAsync(
            IReadOnlyList<string> arguments,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task StopMainAsync(CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task RestartVoiceAsync(
            IReadOnlyList<string> arguments,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task StopAllOwnedAsync(CancellationToken cancellationToken)
        {
            StopAllCount++;
            _owned.Clear();
            return Task.CompletedTask;
        }
    }

    private sealed class OutputProcessManager :
        IZapretProcessManager,
        IRuntimeOutputSource
    {
        private readonly List<RuntimeProcessRecord> _owned = new();

        public event EventHandler<RuntimeOutputEvent>? RuntimeOutput;

        public int RestartVoiceCount { get; private set; }
        public IReadOnlyList<string> MainArguments { get; private set; } = Array.Empty<string>();

        public IReadOnlyCollection<RuntimeProcessRecord> OwnedProcesses =>
            _owned.AsReadOnly();

        public Task StartMainAsync(
            IReadOnlyList<string> arguments,
            CancellationToken cancellationToken)
        {
            MainArguments = arguments;
            _owned.Add(Record("main"));
            return Task.CompletedTask;
        }

        public Task StartVoiceAsync(
            IReadOnlyList<string> arguments,
            CancellationToken cancellationToken)
        {
            _owned.Add(Record("voice"));
            return Task.CompletedTask;
        }

        public Task RestartMainAsync(
            IReadOnlyList<string> arguments,
            CancellationToken cancellationToken)
        {
            MainArguments = arguments;
            return Task.CompletedTask;
        }

        public Task StopMainAsync(CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task RestartVoiceAsync(
            IReadOnlyList<string> arguments,
            CancellationToken cancellationToken)
        {
            RestartVoiceCount++;
            return Task.CompletedTask;
        }

        public Task StopAllOwnedAsync(CancellationToken cancellationToken)
        {
            _owned.Clear();
            return Task.CompletedTask;
        }

        public void Emit(string line) =>
            RuntimeOutput?.Invoke(
                this,
                new RuntimeOutputEvent
                {
                    Role = "voice",
                    Line = line
                });
    }

    private static async Task WaitUntilAsync(
        Func<bool> condition,
        TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline)
            {
                throw new TimeoutException("Condition was not reached.");
            }

            await Task.Delay(TimeSpan.FromMilliseconds(10));
        }
    }

    private static RuntimeProcessRecord Record(string role) => new()
    {
        Role = role,
        ProcessId = 50001,
        StartedUtc = DateTime.UtcNow,
        OwnershipMarker = Guid.NewGuid()
    };
}
