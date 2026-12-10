using Moz.App.Core.Hosting;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Moz.App.Core.Models;
using Moz.App.Core.Services;
using MozUtil.NatUtils;

namespace Moz.App.Core.ViewModels;

public partial class MainViewModel
{
    [RelayCommand(CanExecute = nameof(CanStartStunTests))]
    private async Task StartStunTestsAsync()
    {
        if (IsTestingStun) return;
        _stunTestCts?.Dispose();
        _stunTestCts = new CancellationTokenSource();
        var token = _stunTestCts.Token;
        var candidates = StunOptions.Where(StunProbeService.IsCandidate)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var timeout = Math.Clamp(StunTestTimeoutMs, 250, 30000);
        var batchSize = Math.Clamp(StunTestBatchSize, 1, 64);

        IsTestingStun = true;
        NotifyStunCommandStates();
        StunResults.Clear();
        foreach (var server in candidates) StunResults.Add(new StunProbeResult(server, timeout));
        StunTestSummary = $"0 / {candidates.Length} completed · batch size {batchSize}";
        StatusMessage = $"Testing all {candidates.Length} configured STUN servers…";
        try
        {
            using var gate = new SemaphoreSlim(batchSize);
            var completed = 0;
            var tasks = StunResults.Select(async item =>
            {
                await gate.WaitAsync(token);
                try
                {
                    await UiDispatcher.InvokeAsync(() =>
                    {
                        item.Status = "Sending / waiting";
                        item.Detail = $"Waiting up to {timeout} ms for a binding response";
                    });
                    var outcome = await _stunProbe.ProbeAsync(item.Server, timeout, token);
                    await UiDispatcher.InvokeAsync(() =>
                    {
                        item.Success = outcome.Success;
                        item.LatencyMs = outcome.LatencyMs;
                        item.NatType = outcome.NatType;
                        item.Status = outcome.Success ? "Succeeded" :
                            outcome.LatencyMs >= timeout ? "Timed out" : "Failed";
                        item.Detail = outcome.Detail;
                        if (outcome.Success)
                        {
                            _ = AddSuccessfulStunAsync(item.Server);
                        }
                        completed++;
                        StunTestSummary = $"{completed} / {candidates.Length} completed · " +
                                          $"{StunResults.Count(x => x.Success == true)} responding";
                    });
                }
                finally { gate.Release(); }
            }).ToArray();
            _stunTestTask = Task.WhenAll(tasks);
            await _stunTestTask;

            await SelectFastestStunResultAsync(false);
        }
        catch (OperationCanceledException)
        {
            foreach (var result in StunResults.Where(x => x.Success is null))
            {
                result.Status = "Cancelled";
                result.Detail = "Test stopped by user";
            }
            await SelectFastestStunResultAsync(true);
        }
        catch (Exception ex)
        {
            await ShowErrorAsync("STUN test failed", "The STUN server test stopped because of an error.", ex);
        }
        finally
        {
            IsTestingStun = false;
            _stunTestTask = null;
            NotifyStunCommandStates();
        }
    }

    private bool CanStartStunTests() => !IsTestingStun;

    [RelayCommand]
    private async Task RestartStunTestsAsync()
    {
        await StopStunTestsAsync();
        await StartStunTestsAsync();
    }

    private bool CanStopStunTests() => IsTestingStun;

    [RelayCommand(CanExecute = nameof(CanStopStunTests))]
    private async Task StopStunTestsAsync()
    {
        if (!IsTestingStun || _stunTestCts is null) return;
        _stunTestCts.Cancel();
        if (_stunTestTask is not null)
            try { await _stunTestTask; } catch (OperationCanceledException) { }
    }

    private void NotifyStunCommandStates()
    {
        StartStunTestsCommand.NotifyCanExecuteChanged();
        StopStunTestsCommand.NotifyCanExecuteChanged();
        RestartStunTestsCommand.NotifyCanExecuteChanged();
    }

    private async Task SelectFastestStunResultAsync(bool partialRun)
    {
        var successful = StunResults.Where(x => x.Success == true && x.LatencyMs.HasValue).ToArray();
        if (successful.Length == 0)
        {
            StunTestSummary = partialRun ? "Testing stopped; no completed probe succeeded." : "No server responded.";
            if (partialRun)
            {
                StatusMessage = "STUN testing stopped before a server responded.";
            }
            else
            {
                StatusMessage = "STUN test finished: no server responded.";
                await ShowErrorAsync("No STUN server responded",
                    "None of the tested STUN servers answered, so your NAT type could not be determined.",
                    hint: "Check that this network allows outgoing UDP. Connections can still work in Auto mode, or with an HTTP proxy.");
            }
            return;
        }

        var groups = successful.GroupBy(x => string.IsNullOrWhiteSpace(x.NatType) ? "Unknown" : x.NatType)
            .Select(x => new StunNatGroup(x.Key, x.OrderBy(result => result.LatencyMs).ToArray()))
            .OrderByDescending(x => x.Count).ThenBy(x => x.FastestLatencyMs).ToArray();
        var trustedGroup = groups.Length == 1 ? groups[0] : await ChooseStunNatGroupAsync(groups);
        if (trustedGroup is null)
        {
            StunTestSummary = "NAT results disagree; no group was selected.";
            StatusMessage = "STUN results were not applied because no NAT type was selected.";
            return;
        }

        var winner = trustedGroup.Results.OrderBy(x => x.LatencyMs).First();

        StunServer = winner.Server;
        SelectedStunOption = winner.Server;
        _settings.StunServer = winner.Server;
        if (_initialized) await _settingsStore.SaveAsync(_settings);
        var prefix = partialRun ? "Testing stopped · fastest completed result" : "Fastest result";
        StunTestSummary = $"{prefix}: {winner.Server} ({winner.LatencyMs} ms) · " +
                          $"trusted NAT: {trustedGroup.NatType} ({trustedGroup.Count} server(s))";
        StatusMessage = $"Selected {winner.Server} ({winner.LatencyMs} ms)" +
                        (partialRun ? " from the completed STUN tests." : ".");
    }

    public List<string> SuccessfulStuns { get; } = new();

    private async Task AddSuccessfulStunAsync(string server)
    {
        lock (SuccessfulStuns)
        {
            SuccessfulStuns.Remove(server);
            SuccessfulStuns.Add(server);
        }
        await SaveAsync();
    }

    public async Task ShowStartupStunDialogAsync()
    {
        var accepted = await AppServices.Dialogs.ShowAsync("STUN Test Recommended",
            "It is recommended to run a full STUN test first to determine your NAT type. If skipped, the first connection in AUTO mode will take longer to resolve a working server.",
            "Switch & Test", "Later");
        if (accepted)
        {
            SelectedTab = 1;
            if (CanStartStunTests())
            {
                _ = StartStunTestsAsync();
            }
        }
    }

    public async Task<string> ResolveAutoStunAsync()
    {
        StatusMessage = "Auto mode resolving STUN…";

        // 1. Prioritize currently selected STUN server if it's a specific server (not "Auto" or empty)
        string currentStun = StunServer;
        if (!string.IsNullOrWhiteSpace(currentStun) && 
            !currentStun.Equals("Auto", StringComparison.OrdinalIgnoreCase) && 
            StunProbeService.IsCandidate(currentStun))
        {
            StatusMessage = $"Auto mode testing current STUN: {currentStun}…";
            var outcome = await _stunProbe.ProbeAsync(currentStun, 1500, CancellationToken.None);
            if (outcome.Success)
            {
                await AddSuccessfulStunAsync(currentStun);
                StatusMessage = $"Auto STUN reused current: {currentStun} ({outcome.LatencyMs} ms).";
                return currentStun;
            }
        }

        // 2. Try previously successful STUN servers in order of their last success
        List<string> history;
        lock (SuccessfulStuns)
        {
            // Reverse so we try most recently successful ones first
            history = SuccessfulStuns.AsEnumerable().Reverse().ToList();
        }

        foreach (var server in history)
        {
            if (server == currentStun) continue; // Already tested
            StatusMessage = $"Auto mode testing historical STUN: {server}…";
            var outcome = await _stunProbe.ProbeAsync(server, 1500, CancellationToken.None);
            if (outcome.Success)
            {
                await AddSuccessfulStunAsync(server);
                StatusMessage = $"Auto STUN chose historical: {server} ({outcome.LatencyMs} ms).";
                return server;
            }
        }

        // 3. Fallback: test all candidates
        StatusMessage = "Auto mode testing all STUN candidates…";
        var candidates = StunOptions.Where(StunProbeService.IsCandidate)
            .Except(history)
            .Except(new[] { currentStun })
            .ToArray();

        if (candidates.Length == 0 && history.Count == 0 && StunProbeService.IsCandidate(currentStun))
        {
            candidates = new[] { currentStun };
        }

        if (candidates.Length > 0)
        {
            var timeout = Math.Clamp(StunTestTimeoutMs, 250, 30000);
            var batchSize = Math.Clamp(StunTestBatchSize, 1, 64);
            var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

            // Run STUN testing in background, continuing even after early return
            _ = Task.Run(async () =>
            {
                using var gate = new SemaphoreSlim(batchSize);
                var tasks = candidates.Select(async server =>
                {
                    await gate.WaitAsync();
                    try
                    {
                        var outcome = await _stunProbe.ProbeAsync(server, timeout, CancellationToken.None);
                        if (outcome.Success)
                        {
                            await AddSuccessfulStunAsync(server);
                            tcs.TrySetResult(server);
                        }
                    }
                    catch { }
                    finally
                    {
                        gate.Release();
                    }
                }).ToArray();

                await Task.WhenAll(tasks);
                // If everything completes and no successful STUN server was found, resolve the TCS with empty
                tcs.TrySetResult(string.Empty);
            });

            var firstWinner = await tcs.Task;
            if (!string.IsNullOrEmpty(firstWinner))
            {
                return firstWinner;
            }
        }

        throw new InvalidOperationException("Auto STUN could not find a responding server. Add or select a STUN server manually.");
    }

    private bool _stunRecommendationOffered;

    partial void OnIsSimpleModeChanged(bool value)
    {
        // Offer the STUN test at most once per session, and only after the user opens the advanced view.
        if (value || _stunRecommendationOffered || !OperatingSystem.IsAndroid() || SuccessfulStuns.Count != 0)
            return;
        _stunRecommendationOffered = true;
        UiDispatcher.Post(async () =>
        {
            try
            {
                if (!AppServices.Dialogs.IsDialogOpen)
                    await ShowStartupStunDialogAsync();
            }
            catch (Exception ex)
            {
                MozUtil.Logger.Log($"STUN recommendation dialog failed: {ex.Message}");
            }
        });
    }
}
