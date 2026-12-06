using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.NetworkInformation;
using System.Threading;
using System.Threading.Tasks;
using KROT.Core.Contracts;
using KROT.Core.Models;
using KROT.Core.States;
using KROT.Diagnostics.FieldTesting;
using KROT.Zapret.Profiles;

namespace KROT.Service.Hosting;

public sealed class ServiceEngine
{
    private static readonly TimeSpan HealthCheckInterval = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan NetworkChangeSettleDelay = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan NetworkRecoveryDelay = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan RepairConfirmationDelay = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ExternalTunnelCheckInterval =
        TimeSpan.FromSeconds(3);
    private static readonly TimeSpan DefaultUdpConfirmationTimeout =
        TimeSpan.FromSeconds(15);
    private static readonly TimeSpan RecentUdpConfirmationGrace =
        TimeSpan.FromSeconds(5);
    private static readonly TimeSpan RecentVideoConfirmationGrace =
        TimeSpan.FromSeconds(15);
    private static readonly TimeSpan VideoConfirmationLifetime =
        TimeSpan.FromSeconds(60);
    private readonly IZapretProcessManager _processManager;
    private readonly BuiltInPresetCatalog _presetCatalog;
    private readonly AdaptivePresetSearchEngine _presetSearch;
    private readonly NetworkEnvironmentInspector _networkInspector;
    private readonly IInternetAvailabilityProbe _internetProbe;
    private readonly ILogService _log;
    private readonly ITelegramProxyManager? _telegramProxyManager;
    private readonly bool _isFakeRuntime;
    private readonly TimeSpan _udpConfirmationTimeout;
    private readonly TimeSpan _recentUdpConfirmationGrace;
    private readonly TimeSpan _recentVideoConfirmationGrace;
    private readonly TimeSpan _healthCheckInterval;
    private readonly TimeSpan _repairConfirmationDelay;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SemaphoreSlim _tcpProbeGate = new(1, 1);
    private readonly SemaphoreSlim _healthSignal = new(0, 1);
    private readonly AppStateMachine _stateMachine = new();
    private readonly object _healthSync = new();
    private readonly object _sessionSync = new();
    private readonly object _startSync = new();
    private CancellationTokenSource? _activeStartCancellation;
    private CancellationTokenSource? _healthCancellation;
    private Task? _healthTask;
    private bool _networkChangeSubscribed;
    private KrotStartOptions? _activeOptions;
    private string? _activeNetworkFingerprint;
    private PresetSelection? _activeSelection;
    private readonly Dictionary<ServiceId, bool?> _tcpReachability = new();
    private readonly HashSet<ServiceId> _refreshingTcpServices = new();
    private readonly HashSet<string> _confirmedUdpChannels =
        new(StringComparer.Ordinal);
    private readonly HashSet<string> _activeUdpChannels =
        new(StringComparer.Ordinal);
    private readonly HashSet<string> _failedUdpChannels =
        new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _udpAttemptGenerations =
        new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTime> _lastUdpConfirmationUtc =
        new(StringComparer.Ordinal);
    private long _nextUdpAttemptGeneration;
    private bool _internetUnavailable;
    private bool _externalTunnelDetected;

    public ServiceEngine(
        IZapretProcessManager processManager,
        BuiltInPresetCatalog presetCatalog,
        AdaptivePresetSearchEngine presetSearch,
        NetworkEnvironmentInspector networkInspector,
        IInternetAvailabilityProbe internetProbe,
        ILogService log,
        bool isFakeRuntime,
        TimeSpan? udpConfirmationTimeout = null,
        TimeSpan? recentUdpConfirmationGrace = null,
        ITelegramProxyManager? telegramProxyManager = null,
        TimeSpan? healthCheckInterval = null,
        TimeSpan? repairConfirmationDelay = null)
    {
        _processManager = processManager;
        _presetCatalog = presetCatalog;
        _presetSearch = presetSearch;
        _networkInspector = networkInspector;
        _internetProbe = internetProbe;
        _log = log;
        _telegramProxyManager = telegramProxyManager;
        _isFakeRuntime = isFakeRuntime;
        _udpConfirmationTimeout =
            udpConfirmationTimeout ?? DefaultUdpConfirmationTimeout;
        _recentUdpConfirmationGrace =
            recentUdpConfirmationGrace ?? RecentUdpConfirmationGrace;
        _recentVideoConfirmationGrace =
            recentUdpConfirmationGrace ?? RecentVideoConfirmationGrace;
        _healthCheckInterval = healthCheckInterval ?? HealthCheckInterval;
        _repairConfirmationDelay = repairConfirmationDelay ?? RepairConfirmationDelay;
        if (_udpConfirmationTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(udpConfirmationTimeout),
                "UDP confirmation timeout must be positive.");
        }

        if (_recentUdpConfirmationGrace < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(recentUdpConfirmationGrace),
                "Recent UDP confirmation grace must not be negative.");
        }

        if (_processManager is IRuntimeOutputSource outputSource)
        {
            outputSource.RuntimeOutput += OnRuntimeOutput;
        }
    }

    public ServiceSnapshot Snapshot => BuildSnapshot();

    public async Task StartAsync(
        KrotStartOptions options,
        CancellationToken cancellationToken)
    {
        var startCancellation =
            CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        lock (_startSync)
        {
            if (_activeStartCancellation != null)
            {
                startCancellation.Dispose();
                throw new InvalidOperationException(
                    "A runtime start operation is already in progress.");
            }

            _activeStartCancellation = startCancellation;
        }

        var gateHeld = false;
        try
        {
            await _gate.WaitAsync(startCancellation.Token).ConfigureAwait(false);
            gateHeld = true;
            if (_stateMachine.State != AppState.Off)
            {
                return;
            }

            _stateMachine.TransitionTo(AppState.Starting);
            SetActiveSession(options, null, null, null);
            if (_log is IConfigurableLogService configurableLog)
            {
                configurableLog.Detailed = options.DetailedLogs;
            }

            _log.Info(
                "runtime.starting",
                "Starting KROT runtime for services="
                + string.Join(",", options.Services.Distinct())
                + ".");

            _stateMachine.TransitionTo(AppState.TestingDirect);
            ZapretRuntimePlan plan;
            var allTcpReachable = true;
            string? networkFingerprint = null;
            PresetSelection? selection = null;
            IReadOnlyDictionary<ServiceId, bool?>? tcpReachability = null;
            var externalTunnelDetected = false;
            if (_isFakeRuntime)
            {
                plan = _presetCatalog.Build(options);
                selection = new PresetSelection();
                tcpReachability = options.Services
                    .Where(serviceId =>
                        serviceId is ServiceId.Discord or ServiceId.YouTube)
                    .Distinct()
                    .ToDictionary(serviceId => serviceId, _ => (bool?)true);
                _stateMachine.TransitionTo(AppState.TestingSavedProfiles);
                if (plan.HasMain)
                {
                    await _processManager
                        .StartMainAsync(plan.MainArguments, startCancellation.Token)
                        .ConfigureAwait(false);
                }
            }
            else
            {
                var network = _networkInspector.Inspect();
                networkFingerprint = network.FingerprintSha256;
                externalTunnelDetected = network.VpnLikely;
                if (network.VpnLikely)
                {
                    _log.Info(
                        "network.external-tunnel.detected",
                        "VPN or system proxy detected: "
                        + network.DetectionReason
                        + ".");
                }

                var searchTimer = Stopwatch.StartNew();
                var outcome = await _presetSearch
                    .StartMainAsync(
                        options,
                        network.FingerprintSha256,
                        allowSearch: true,
                        OnPresetSearchStageChanged,
                        startCancellation.Token)
                    .ConfigureAwait(false);
                searchTimer.Stop();
                _log.Info(
                    "preset.selection.completed",
                    $"TCP preset selection completed in {searchTimer.ElapsedMilliseconds} ms; "
                    + $"all-reachable={outcome.AllTcpReachable}.");
                plan = outcome.Plan;
                allTcpReachable = outcome.AllTcpReachable;
                selection = outcome.Selection;
                tcpReachability = outcome.TcpReachability;
            }

            SetActiveSession(
                options,
                networkFingerprint,
                selection,
                tcpReachability,
                externalTunnelDetected);
            if (plan.HasVoice)
            {
                await _processManager
                    .StartVoiceAsync(plan.VoiceArguments, startCancellation.Token)
                    .ConfigureAwait(false);
            }

            if (options.Services.Contains(ServiceId.Telegram))
            {
                if (_telegramProxyManager == null)
                {
                    throw new InvalidOperationException(
                        "Telegram proxy runtime is not available.");
                }

                if (!KrotSettings.IsValidTelegramProxySecret(
                        options.TelegramProxySecret))
                {
                    throw new InvalidOperationException(
                        "Telegram proxy secret is invalid.");
                }

                await _telegramProxyManager
                    .StartAsync(
                        options.TelegramProxySecret,
                        startCancellation.Token)
                    .ConfigureAwait(false);
            }

            startCancellation.Token.ThrowIfCancellationRequested();
            _stateMachine.TransitionTo(
                allTcpReachable ? AppState.Running : AppState.PartialFailure);
            _log.Info(
                "runtime.running",
                $"KROT runtime active. presets={string.Join(",", plan.PresetIds)}.");
            if (!_isFakeRuntime)
            {
                await StartHealthMonitorAsync().ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            await CancelHealthMonitorAsync().ConfigureAwait(false);
            if (gateHeld)
            {
                await StopCoreAsync(CancellationToken.None).ConfigureAwait(false);
            }

            throw;
        }
        catch (Exception ex)
        {
            await CancelHealthMonitorAsync().ConfigureAwait(false);
            ClearActiveSession();
            _log.Error("runtime.start.failed", "Failed to start KROT runtime.", ex);
            try
            {
                if (_telegramProxyManager != null)
                {
                    await _telegramProxyManager
                        .StopAsync(CancellationToken.None)
                        .ConfigureAwait(false);
                }

                await _processManager
                    .StopAllOwnedAsync(CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (Exception cleanupException)
            {
                _log.Error(
                    "runtime.start.cleanup.failed",
                    "Failed to clean up KROT-owned processes after a start error.",
                    cleanupException);
            }

            if (_stateMachine.CanTransitionTo(AppState.FatalError))
            {
                _stateMachine.TransitionTo(AppState.FatalError);
            }

            throw;
        }
        finally
        {
            if (gateHeld)
            {
                _gate.Release();
            }

            lock (_startSync)
            {
                if (ReferenceEquals(_activeStartCancellation, startCancellation))
                {
                    _activeStartCancellation = null;
                }
            }

            startCancellation.Dispose();
        }
    }

    private void OnPresetSearchStageChanged(PresetSearchStage stage)
    {
        if (stage == PresetSearchStage.TestingDirect)
        {
            return;
        }

        if (_stateMachine.State == AppState.TestingDirect)
        {
            _stateMachine.TransitionTo(AppState.TestingSavedProfiles);
        }

        if (stage == PresetSearchStage.Searching
            && _stateMachine.State == AppState.TestingSavedProfiles)
        {
            _stateMachine.TransitionTo(AppState.SearchingProfiles);
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        lock (_startSync)
        {
            _activeStartCancellation?.Cancel();
        }

        await CancelHealthMonitorAsync().ConfigureAwait(false);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await CancelHealthMonitorAsync().ConfigureAwait(false);
            await StopCoreAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task RefreshServiceAsync(
        ServiceId serviceId,
        CancellationToken cancellationToken)
    {
        using var refreshCancellation =
            CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        lock (_startSync)
        {
            if (_activeStartCancellation != null)
            {
                throw new InvalidOperationException(
                    "Another runtime operation is already in progress.");
            }

            _activeStartCancellation = refreshCancellation;
        }

        var gateHeld = false;
        try
        {
            await _gate
                .WaitAsync(refreshCancellation.Token)
                .ConfigureAwait(false);
            gateHeld = true;
            KrotStartOptions options;
            PresetSelection selection;
            string? udpChannel;
            lock (_sessionSync)
            {
                if (_activeOptions == null
                    || _activeSelection == null
                    || !_activeOptions.Services.Contains(serviceId)
                    || _stateMachine.State is not (
                        AppState.Running or AppState.PartialFailure))
                {
                    throw new InvalidOperationException(
                        "The requested service is not active.");
                }

                options = CloneOptions(_activeOptions)!;
                selection = _activeSelection.Clone();
                udpChannel = serviceId switch
                {
                    ServiceId.Discord when UdpChannelEnabled("discord_voice") => "discord_voice",
                    ServiceId.YouTube when UdpChannelEnabled("youtube_quic") => "youtube_quic",
                    _ => null
                };
                _refreshingTcpServices.Add(serviceId);
            }

            if (serviceId == ServiceId.Telegram)
            {
                if (_telegramProxyManager == null)
                {
                    throw new InvalidOperationException(
                        "Telegram proxy runtime is not available.");
                }

                await _telegramProxyManager
                    .RestartAsync(
                        options.TelegramProxySecret,
                        refreshCancellation.Token)
                    .ConfigureAwait(false);
                _log.Info(
                    "telegram.proxy.refreshed",
                    "Telegram proxy was restarted by user request.");
                return;
            }

            var network = _networkInspector.Inspect();
            SetExternalTunnelDetected(network.VpnLikely, network.DetectionReason);
            PresetSearchOutcome outcome;
            await _tcpProbeGate
                .WaitAsync(refreshCancellation.Token)
                .ConfigureAwait(false);
            try
            {
                outcome = await _presetSearch
                    .RefreshServiceAsync(
                        options,
                        network.FingerprintSha256,
                        selection,
                        serviceId,
                        allowSearch: true,
                        refreshCancellation.Token)
                    .ConfigureAwait(false);
            }
            finally
            {
                _tcpProbeGate.Release();
            }

            lock (_sessionSync)
            {
                _activeSelection = outcome.Selection.Clone();
                SetNetworkFingerprint(network.FingerprintSha256);
                _tcpReachability[serviceId] = outcome.AllTcpReachable;
                if (udpChannel != null)
                {
                    ResetUdpChannel(udpChannel);
                }
            }

            if (udpChannel != null && outcome.Plan.HasVoice)
            {
                await _processManager
                    .RestartVoiceAsync(
                        outcome.Plan.VoiceArguments,
                        refreshCancellation.Token)
                    .ConfigureAwait(false);
            }

            var targetState = ActiveTcpChannelsReachable()
                ? AppState.Running
                : AppState.PartialFailure;
            if (_stateMachine.State != targetState
                && _stateMachine.CanTransitionTo(targetState))
            {
                _stateMachine.TransitionTo(targetState);
            }
        }
        finally
        {
            lock (_sessionSync)
            {
                _refreshingTcpServices.Remove(serviceId);
            }

            if (gateHeld)
            {
                _gate.Release();
            }

            lock (_startSync)
            {
                if (ReferenceEquals(
                        _activeStartCancellation,
                        refreshCancellation))
                {
                    _activeStartCancellation = null;
                }
            }
        }
    }

    private async Task StopCoreAsync(CancellationToken cancellationToken)
    {
        if (_stateMachine.State == AppState.Off)
        {
            return;
        }

        if (_stateMachine.CanTransitionTo(AppState.Stopping))
        {
            _stateMachine.TransitionTo(AppState.Stopping);
        }

        if (_telegramProxyManager != null)
        {
            await _telegramProxyManager
                .StopAsync(cancellationToken)
                .ConfigureAwait(false);
        }

        await _processManager.StopAllOwnedAsync(cancellationToken).ConfigureAwait(false);
        ClearActiveSession();
        _stateMachine.TransitionTo(AppState.Off);
        _log.Info("runtime.stopped", "All KROT-owned processes stopped.");
    }

    private void OnRuntimeOutput(object? sender, RuntimeOutputEvent eventArgs)
    {
        if (eventArgs.IsError
            || !string.Equals(
                eventArgs.Role,
                "voice",
                StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (UdpActivityMarkerParser.TryParse(
                eventArgs.Line,
                out var activityMarker))
        {
            RememberUdpActivity(activityMarker);
            return;
        }

        if (UdpWinnerMarkerParser.TryParse(eventArgs.Line, out var winnerMarker))
        {
            _ = RememberUdpWinnerAsync(winnerMarker);
            return;
        }

        if (eventArgs.Line == "KROT_UDP_TRAFFIC|youtube_quic")
        {
            lock (_sessionSync)
            {
                if (UdpChannelEnabled("youtube_quic") && !_internetUnavailable)
                {
                    ConfirmUdpChannel("youtube_quic");
                }
            }
        }
    }

    private void RememberUdpActivity(UdpActivityMarker marker)
    {
        long generation;
        var now = DateTime.UtcNow;
        lock (_sessionSync)
        {
            if (!UdpChannelEnabled(marker.Channel) || _internetUnavailable)
            {
                return;
            }

            // Discord can open several UDP probes for one call.
            if (marker.Channel == "discord_voice"
                && _lastUdpConfirmationUtc.TryGetValue(
                    marker.Channel,
                    out var confirmedUtc)
                && now - confirmedUtc < _recentUdpConfirmationGrace)
            {
                _log.Detail(
                    "preset.udp.activity.ignored",
                    $"Ignored a parallel {marker.Channel} flow after a recent confirmation.");
                return;
            }

            if (!_activeUdpChannels.Add(marker.Channel))
            {
                return;
            }

            if (marker.Channel == "discord_voice")
            {
                _confirmedUdpChannels.Remove(marker.Channel);
            }

            _failedUdpChannels.Remove(marker.Channel);
            generation = ++_nextUdpAttemptGeneration;
            _udpAttemptGenerations[marker.Channel] = generation;
        }

        _log.Detail(
            "preset.udp.activity",
            $"{marker.Channel} traffic detected; checking adaptive strategies.");
        _ = MarkUdpFailureAfterTimeoutAsync(marker.Channel, generation);
    }

    private async Task MarkUdpFailureAfterTimeoutAsync(
        string channel,
        long generation)
    {
        await Task.Delay(_udpConfirmationTimeout).ConfigureAwait(false);

        lock (_sessionSync)
        {
            if (!UdpChannelEnabled(channel)
                || !_activeUdpChannels.Contains(channel)
                || !_udpAttemptGenerations.TryGetValue(
                    channel,
                    out var currentGeneration)
                || currentGeneration != generation)
            {
                return;
            }

            ResetUdpChannel(channel);
            _failedUdpChannels.Add(channel);
        }

        _log.Info(
            "preset.udp.failed",
            $"{channel} traffic was detected, but no strategy was confirmed. See detailed logs.");
    }

    private async Task RememberUdpWinnerAsync(UdpWinnerMarker marker)
    {
        try
        {
            string? fingerprint;
            PresetSelection? selection;
            lock (_sessionSync)
            {
                if (!UdpChannelEnabled(marker.Channel) || _internetUnavailable)
                {
                    return;
                }

                ConfirmUdpChannel(marker.Channel);
                if (_activeSelection == null)
                {
                    return;
                }

                var current = marker.Channel == "youtube_quic"
                    ? _activeSelection.YouTubeQuic
                    : _activeSelection.DiscordVoice;
                if (string.Equals(current, marker.StrategyId, StringComparison.Ordinal))
                {
                    return;
                }

                if (marker.Channel == "youtube_quic")
                {
                    _activeSelection.YouTubeQuic = marker.StrategyId;
                }
                else
                {
                    _activeSelection.DiscordVoice = marker.StrategyId;
                }

                if (string.IsNullOrWhiteSpace(_activeNetworkFingerprint))
                {
                    return;
                }

                fingerprint = _activeNetworkFingerprint;
                selection = _activeSelection.Clone();
            }

            await _presetSearch
                .SaveSelectionAsync(fingerprint!, selection!, CancellationToken.None)
                .ConfigureAwait(false);
            _log.Info(
                "preset.udp.winner",
                $"Saved {marker.StrategyId} for {marker.Channel}.");
        }
        catch (Exception ex)
        {
            _log.Error(
                "preset.udp.save.failed",
                "Failed to save an adaptive UDP winner.",
                ex);
        }
    }

    private bool UdpChannelEnabled(string channel) => channel switch
    {
        "discord_voice" => _activeOptions?.SkipVoice == false
            && _activeOptions.Services.Contains(ServiceId.Discord)
            && _activeSelection != null && _activeSelection.DiscordVoice != PresetSelection.Direct,
        "youtube_quic" => _activeOptions?.Services.Contains(ServiceId.YouTube) == true
            && _activeSelection != null && _activeSelection.YouTubeQuic != PresetSelection.Direct,
        _ => false
    };

    private void ConfirmUdpChannel(string channel)
    {
        ResetUdpChannel(channel);
        _confirmedUdpChannels.Add(channel);
        _lastUdpConfirmationUtc[channel] = DateTime.UtcNow;
    }

    private void ResetUdpChannel(string channel)
    {
        _confirmedUdpChannels.Remove(channel);
        _failedUdpChannels.Remove(channel);
        _activeUdpChannels.Remove(channel);
        _udpAttemptGenerations.Remove(channel);
        _lastUdpConfirmationUtc.Remove(channel);
    }

    private async Task StartHealthMonitorAsync()
    {
        await CancelHealthMonitorAsync().ConfigureAwait(false);
        while (_healthSignal.Wait(0))
        {
        }

        var cancellation = new CancellationTokenSource();
        lock (_healthSync)
        {
            _healthCancellation = cancellation;
            NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
            _networkChangeSubscribed = true;
            _healthTask = Task.WhenAll(
                MonitorHealthAsync(cancellation.Token),
                MonitorExternalTunnelAsync(cancellation.Token));
        }
    }

    private async Task CancelHealthMonitorAsync()
    {
        CancellationTokenSource? cancellation;
        Task? task;
        lock (_healthSync)
        {
            if (_networkChangeSubscribed)
            {
                NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
                _networkChangeSubscribed = false;
            }

            cancellation = _healthCancellation;
            task = _healthTask;
            _healthCancellation = null;
            _healthTask = null;
        }

        if (cancellation == null)
        {
            return;
        }

        cancellation.Cancel();
        try
        {
            if (task != null)
            {
                await task.ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Monitor cancellation is the expected shutdown path.
        }
        finally
        {
            cancellation.Dispose();
        }
    }

    private void OnNetworkAddressChanged(object? sender, EventArgs eventArgs)
    {
        try
        {
            _healthSignal.Release();
        }
        catch (SemaphoreFullException)
        {
            // Several adapter notifications can describe the same network change.
        }
    }

    private async Task MonitorHealthAsync(CancellationToken cancellationToken)
    {
        var wasOffline = false;
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var networkChanged = await _healthSignal
                    .WaitAsync(_healthCheckInterval, cancellationToken)
                    .ConfigureAwait(false);
                if (networkChanged)
                {
                    await Task
                        .Delay(NetworkChangeSettleDelay, cancellationToken)
                        .ConfigureAwait(false);
                }

                KrotStartOptions? options;
                string? fingerprint;
                lock (_sessionSync)
                {
                    options = CloneOptions(_activeOptions);
                    fingerprint = _activeNetworkFingerprint;
                }

                if (options == null)
                {
                    return;
                }

                var network = _networkInspector.Inspect();
                SetExternalTunnelDetected(network.VpnLikely, network.DetectionReason);

                var internetAvailable = await _internetProbe
                    .CheckAsync(cancellationToken)
                    .ConfigureAwait(false);
                if (!internetAvailable)
                {
                    wasOffline = true;
                    SetInternetUnavailable(true);
                    continue;
                }

                SetInternetUnavailable(false);
                if (wasOffline)
                {
                    await Task
                        .Delay(NetworkRecoveryDelay, cancellationToken)
                        .ConfigureAwait(false);
                    network = _networkInspector.Inspect();
                    SetExternalTunnelDetected(network.VpnLikely, network.DetectionReason);

                    if (!await _internetProbe
                            .CheckAsync(cancellationToken)
                            .ConfigureAwait(false))
                    {
                        SetInternetUnavailable(true);
                        continue;
                    }

                    wasOffline = false;
                    _log.Info(
                        "runtime.internet.restored",
                        "Internet connectivity restored; validating the active preset.");
                }

                var services = options.Services
                    .Where(serviceId =>
                        serviceId is ServiceId.Discord or ServiceId.YouTube)
                    .Distinct()
                    .ToArray();
                IReadOnlyDictionary<ServiceId, bool> results;
                await _tcpProbeGate
                    .WaitAsync(cancellationToken)
                    .ConfigureAwait(false);
                try
                {
                    results = await _presetSearch
                        .ProbeTcpAsync(services, cancellationToken)
                        .ConfigureAwait(false);
                }
                finally
                {
                    _tcpProbeGate.Release();
                }
                // Keep the last working state through an isolated timeout.
                ApplyUnconfirmedTcpReachability(results);

                var fingerprintChanged = !string.Equals(
                    network.FingerprintSha256,
                    fingerprint,
                    StringComparison.Ordinal);
                if (fingerprintChanged && results.All(result => result.Value))
                {
                    await AdoptNetworkAsync(
                            network.FingerprintSha256,
                            cancellationToken)
                        .ConfigureAwait(false);
                }

                var repairCandidates = results
                    .Where(result => !result.Value)
                    .Select(result => result.Key)
                    .ToArray();
                if (repairCandidates.Length > 0)
                {
                    _log.Info(
                        "runtime.repair.confirming",
                        $"Confirming failed service channels before restart: {string.Join(",", repairCandidates)}.");
                    await Task
                        .Delay(_repairConfirmationDelay, cancellationToken)
                        .ConfigureAwait(false);
                    IReadOnlyDictionary<ServiceId, bool> confirmation;
                    await _tcpProbeGate
                        .WaitAsync(cancellationToken)
                        .ConfigureAwait(false);
                    try
                    {
                        confirmation = await _presetSearch
                            .ProbeTcpAsync(repairCandidates, cancellationToken)
                            .ConfigureAwait(false);
                        UpdateTcpReachability(confirmation);
                    }
                    finally
                    {
                        _tcpProbeGate.Release();
                    }

                    var confirmedFailures = confirmation
                        .Where(result => !result.Value)
                        .Select(result => result.Key)
                        .ToArray();
                    if (confirmedFailures.Length > 0)
                    {
                        await RepairRuntimeAsync(
                                options,
                                network,
                                confirmedFailures,
                                cancellationToken)
                            .ConfigureAwait(false);
                    }
                    else
                    {
                        _log.Info(
                            "runtime.repair.skipped",
                            "Service channels recovered during confirmation; runtime restart was skipped.");
                        if (ActiveTcpChannelsReachable()
                            && _stateMachine.State == AppState.PartialFailure
                            && _stateMachine.CanTransitionTo(AppState.Running))
                        {
                            _stateMachine.TransitionTo(AppState.Running);
                        }
                    }
                }
                else if (results.All(result => result.Value)
                         && _stateMachine.State == AppState.PartialFailure
                         && _stateMachine.CanTransitionTo(AppState.Running))
                {
                    _stateMachine.TransitionTo(AppState.Running);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _log.Error(
                    "runtime.health.failed",
                    "A health check failed. It will be retried on the next cycle.",
                    ex);
            }
        }
    }

    private async Task MonitorExternalTunnelAsync(
        CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                await Task
                    .Delay(ExternalTunnelCheckInterval, cancellationToken)
                    .ConfigureAwait(false);

                lock (_sessionSync)
                {
                    if (_activeOptions == null)
                    {
                        return;
                    }
                }

                var network = _networkInspector.Inspect();
                var changed = SetExternalTunnelDetected(
                    network.VpnLikely,
                    network.DetectionReason);
                if (changed && !network.VpnLikely)
                {
                    OnNetworkAddressChanged(this, EventArgs.Empty);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _log.Error(
                "network.external-tunnel.monitor.failed",
                "VPN and system proxy monitoring failed.",
                ex);
        }
    }

    internal void ApplyUnconfirmedTcpReachability(
        IReadOnlyDictionary<ServiceId, bool> results)
    {
        UpdateTcpReachability(
            results
                .Where(result => result.Value)
                .ToDictionary(result => result.Key, result => true));
    }

    private void SetInternetUnavailable(bool unavailable)
    {
        lock (_sessionSync)
        {
            if (unavailable && !_internetUnavailable)
            {
                ResetUdpChannel("discord_voice");
                ResetUdpChannel("youtube_quic");
            }

            _internetUnavailable = unavailable;
        }
    }

    private bool SetExternalTunnelDetected(bool detected, string? reason = null)
    {
        var changed = false;
        lock (_sessionSync)
        {
            if (_externalTunnelDetected != detected)
            {
                _externalTunnelDetected = detected;
                changed = true;
            }
        }

        if (changed)
        {
            _log.Info(
                detected
                    ? "network.external-tunnel.detected"
                    : "network.external-tunnel.cleared",
                detected
                    ? "VPN or system proxy detected"
                      + (string.IsNullOrWhiteSpace(reason) ? "." : $": {reason}.")
                    : "VPN or system proxy is no longer detected.");
        }

        return changed;
    }

    private void UpdateTcpReachability(
        IReadOnlyDictionary<ServiceId, bool> results)
    {
        lock (_sessionSync)
        {
            foreach (var result in results)
            {
                _tcpReachability[result.Key] = result.Value;
            }
        }
    }

    private async Task AdoptNetworkAsync(
        string networkFingerprint,
        CancellationToken cancellationToken)
    {
        PresetSelection? selection;
        lock (_sessionSync)
        {
            if (_activeSelection == null)
            {
                return;
            }

            SetNetworkFingerprint(networkFingerprint);
            selection = _activeSelection.Clone();
        }

        await _presetSearch
            .SaveSelectionAsync(
                networkFingerprint,
                selection,
                cancellationToken)
            .ConfigureAwait(false);
        _log.Info(
            "runtime.network.adopted",
            "The active preset works on the new network and was saved without a restart.");
    }

    private async Task RepairRuntimeAsync(
        KrotStartOptions options,
        NetworkEnvironmentSummary network,
        IReadOnlyCollection<ServiceId> failedServices,
        CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_stateMachine.State is not (AppState.Running or AppState.PartialFailure))
            {
                return;
            }

            _log.Info(
                "runtime.repair.starting",
                "A service channel failed twice while the internet remained available; selecting a working preset.");
            foreach (var serviceId in failedServices)
            {
                PresetSelection selection;
                lock (_sessionSync)
                {
                    selection = _activeSelection?.Clone()
                        ?? new PresetSelection();
                    _refreshingTcpServices.Add(serviceId);
                }

                PresetSearchOutcome outcome;
                await _tcpProbeGate
                    .WaitAsync(cancellationToken)
                    .ConfigureAwait(false);
                try
                {
                    outcome = await _presetSearch
                        .RefreshServiceAsync(
                            options,
                            network.FingerprintSha256,
                            selection,
                            serviceId,
                            allowSearch: true,
                            cancellationToken)
                        .ConfigureAwait(false);
                }
                finally
                {
                    _tcpProbeGate.Release();
                }
                lock (_sessionSync)
                {
                    _activeSelection = outcome.Selection.Clone();
                    SetNetworkFingerprint(network.FingerprintSha256);
                    _tcpReachability[serviceId] = outcome.AllTcpReachable;
                    _refreshingTcpServices.Remove(serviceId);
                }
            }

            var targetState = ActiveTcpChannelsReachable()
                ? AppState.Running
                : AppState.PartialFailure;
            if (_stateMachine.CanTransitionTo(targetState))
            {
                _stateMachine.TransitionTo(targetState);
            }

            _log.Info(
                "runtime.repair.complete",
                "Problematic service channels were reselected independently.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            if (_stateMachine.CanTransitionTo(AppState.PartialFailure))
            {
                _stateMachine.TransitionTo(AppState.PartialFailure);
            }

            _log.Error(
                "runtime.repair.failed",
                "Failed to repair the active runtime.",
                ex);
        }
        finally
        {
            lock (_sessionSync)
            {
                foreach (var serviceId in failedServices)
                {
                    _refreshingTcpServices.Remove(serviceId);
                }
            }

            _gate.Release();
        }
    }

    private void SetActiveSession(
        KrotStartOptions options,
        string? networkFingerprint,
        PresetSelection? selection,
        IReadOnlyDictionary<ServiceId, bool?>? tcpReachability,
        bool externalTunnelDetected = false)
    {
        lock (_sessionSync)
        {
            _activeOptions = CloneOptions(options);
            _activeNetworkFingerprint = networkFingerprint;
            _activeSelection = selection?.Clone();
            _tcpReachability.Clear();
            _refreshingTcpServices.Clear();
            if (tcpReachability != null)
            {
                foreach (var item in tcpReachability)
                {
                    _tcpReachability[item.Key] = item.Value;
                }
            }

            _confirmedUdpChannels.Clear();
            _activeUdpChannels.Clear();
            _failedUdpChannels.Clear();
            _udpAttemptGenerations.Clear();
            _lastUdpConfirmationUtc.Clear();
            _internetUnavailable = false;
            _externalTunnelDetected = externalTunnelDetected;
        }
    }

    private void SetNetworkFingerprint(string networkFingerprint)
    {
        if (_activeNetworkFingerprint == networkFingerprint)
        {
            return;
        }

        _activeNetworkFingerprint = networkFingerprint;
        ResetUdpChannel("discord_voice");
        ResetUdpChannel("youtube_quic");
    }

    private void ClearActiveSession()
    {
        lock (_sessionSync)
        {
            _activeOptions = null;
            _activeNetworkFingerprint = null;
            _activeSelection = null;
            _tcpReachability.Clear();
            _refreshingTcpServices.Clear();
            _confirmedUdpChannels.Clear();
            _activeUdpChannels.Clear();
            _failedUdpChannels.Clear();
            _udpAttemptGenerations.Clear();
            _lastUdpConfirmationUtc.Clear();
            _internetUnavailable = false;
            _externalTunnelDetected = false;
        }
    }

    private ServiceSnapshot BuildSnapshot()
    {
        lock (_sessionSync)
        {
            var snapshot = new ServiceSnapshot
            {
                AppState = _stateMachine.State,
                MessageKey = MessageKeyFor(_stateMachine.State),
                IsFakeRuntime = _isFakeRuntime,
                ExternalTunnelDetected = _externalTunnelDetected
            };
            if (_activeOptions == null)
            {
                return snapshot;
            }

            AddChannel(snapshot, ServiceId.Discord, "text");
            AddChannel(snapshot, ServiceId.Discord, "media");
            AddChannel(snapshot, ServiceId.Discord, "voice");
            AddChannel(snapshot, ServiceId.YouTube, "site");
            AddChannel(snapshot, ServiceId.YouTube, "video");
            AddChannel(snapshot, ServiceId.Telegram, "proxy");
            return snapshot;
        }
    }

    private void AddChannel(
        ServiceSnapshot snapshot,
        ServiceId serviceId,
        string channelId)
    {
        var selected = _activeOptions?.Services.Contains(serviceId) == true;
        var state = selected
            ? ActiveChannelState(serviceId, channelId)
            : ChannelState.Disabled;
        snapshot.Channels.Add(new ChannelSnapshot
        {
            ServiceId = serviceId,
            ChannelId = channelId,
            State = state,
            StrategyId = ChannelStrategy(serviceId, channelId)
        });
    }

    private ChannelState ActiveChannelState(
        ServiceId serviceId,
        string channelId)
    {
        if (_stateMachine.State is AppState.Starting or AppState.TestingDirect)
        {
            return ChannelState.Testing;
        }

        if (_stateMachine.State is AppState.TestingSavedProfiles
            or AppState.SearchingProfiles)
        {
            return ChannelState.Searching;
        }

        if (_stateMachine.State == AppState.Stopping)
        {
            return ChannelState.Testing;
        }

        if (_stateMachine.State == AppState.FatalError)
        {
            return ChannelState.Failed;
        }

        if (_stateMachine.State == AppState.Off || _internetUnavailable)
        {
            return ChannelState.Unknown;
        }

        if (_refreshingTcpServices.Contains(serviceId))
        {
            return ChannelState.Searching;
        }

        if (serviceId == ServiceId.Telegram)
        {
            return _telegramProxyManager?.IsRunning == true
                ? ChannelState.WorkingPreset
                : ChannelState.Failed;
        }

        if (serviceId == ServiceId.Discord && channelId == "voice")
        {
            if (_activeOptions?.SkipVoice == true)
            {
                return ChannelState.Disabled;
            }

            return UdpChannelState("discord_voice");
        }

        var tcp = TcpChannelState(serviceId);
        if (serviceId == ServiceId.YouTube && channelId == "video")
        {
            return tcp == ChannelState.Failed ? tcp : UdpChannelState("youtube_quic");
        }

        return tcp;
    }

    private bool UdpChannelConfirmed(string channel)
    {
        if (channel != "youtube_quic")
        {
            return _confirmedUdpChannels.Contains(channel);
        }

        // QUIC media reports can arrive on another connection during a new probe.
        var lifetime = _activeUdpChannels.Contains(channel)
            ? _recentVideoConfirmationGrace
            : VideoConfirmationLifetime;
        return _lastUdpConfirmationUtc.TryGetValue(channel, out var confirmedUtc)
            && DateTime.UtcNow - confirmedUtc < lifetime;
    }

    private ChannelState UdpChannelState(string channel)
    {
        if (UdpChannelConfirmed(channel))
        {
            return ChannelState.WorkingPreset;
        }

        if (_failedUdpChannels.Contains(channel))
        {
            return ChannelState.Failed;
        }

        return _activeUdpChannels.Contains(channel)
            ? ChannelState.Testing
            : ChannelState.WaitingForActivity;
    }

    private ChannelState TcpChannelState(ServiceId serviceId)
    {
        if (!_tcpReachability.TryGetValue(serviceId, out var reachable)
            || !reachable.HasValue)
        {
            return ChannelState.WaitingForActivity;
        }

        if (!reachable.Value)
        {
            return ChannelState.Failed;
        }

        var strategy = serviceId switch
        {
            ServiceId.Discord => _activeSelection?.DiscordTcp,
            ServiceId.YouTube => _activeSelection?.YouTubeTcp,
            _ => null
        };
        return string.Equals(
            strategy,
            PresetSelection.Direct,
            StringComparison.Ordinal)
            ? ChannelState.WorkingDirect
            : ChannelState.WorkingPreset;
    }

    private bool ActiveTcpChannelsReachable()
    {
        lock (_sessionSync)
        {
            if (_activeOptions == null)
            {
                return false;
            }

            return _activeOptions.Services
                .Where(serviceId =>
                    serviceId is ServiceId.Discord or ServiceId.YouTube)
                .Distinct()
                .All(serviceId =>
                    _tcpReachability.TryGetValue(serviceId, out var reachable)
                    && reachable == true);
        }
    }

    private string ChannelStrategy(ServiceId serviceId, string channelId)
    {
        if (_activeSelection == null)
        {
            return string.Empty;
        }

        if (serviceId == ServiceId.Discord)
        {
            return channelId == "voice"
                ? _activeSelection.DiscordVoice
                : _activeSelection.DiscordTcp;
        }

        if (serviceId == ServiceId.YouTube)
        {
            if (channelId == "video")
            {
                return UdpChannelConfirmed("youtube_quic")
                    ? _activeSelection.YouTubeQuic
                    : string.Empty;
            }

            return _activeSelection.YouTubeTcp;
        }

        if (serviceId == ServiceId.Telegram)
        {
            return "tg-ws-proxy:v1.12.0";
        }

        return string.Empty;
    }

    private static KrotStartOptions? CloneOptions(KrotStartOptions? options)
    {
        if (options == null)
        {
            return null;
        }

        return new KrotStartOptions
        {
            Services = options.Services.ToList(),
            DetailedLogs = options.DetailedLogs,
            SkipVoice = options.SkipVoice,
            TelegramProxySecret = options.TelegramProxySecret
        };
    }

    private static string MessageKeyFor(AppState state)
    {
        return state switch
        {
            AppState.Off => "Status.Off",
            AppState.Starting => "Status.Starting",
            AppState.TestingDirect => "Status.TestingDirect",
            AppState.TestingSavedProfiles or AppState.SearchingProfiles => "Status.Searching",
            AppState.Running => "Status.Running",
            AppState.Stopping => "Status.Stopping",
            _ => "Status.Error"
        };
    }
}
