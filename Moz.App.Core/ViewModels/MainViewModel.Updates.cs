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
    [RelayCommand]
    private async Task CheckForUpdatesAsync()
    {
        await CheckForUpdatesInternalAsync(isStartup: false);
    }

    public async Task CheckForUpdatesSilentAsync()
    {
        await CheckForUpdatesInternalAsync(isStartup: true);
    }

    private async Task CheckForUpdatesInternalAsync(bool isStartup)
    {
        if (string.IsNullOrWhiteSpace(AppIdentity.UpdateRepository)) return;
        string latestReleaseUrl = $"https://api.github.com/repos/{AppIdentity.UpdateRepository}/releases/latest";

        if (!isStartup)
        {
            StatusMessage = "Checking for updates…";
        }

        try
        {
            using var client = new System.Net.Http.HttpClient();
            client.DefaultRequestHeaders.UserAgent.ParseAdd(AppIdentity.UserAgent);
            client.Timeout = TimeSpan.FromSeconds(6);

            var response = await client.GetStringAsync(latestReleaseUrl);
            using var doc = System.Text.Json.JsonDocument.Parse(response);
            var root = doc.RootElement;

            if (root.TryGetProperty("tag_name", out var tagProp) &&
                root.TryGetProperty("html_url", out var urlProp))
            {
                var tag = tagProp.GetString() ?? "1.0.0";
                var downloadUrl = urlProp.GetString() ?? string.Empty;
                var changelog = root.TryGetProperty("body", out var bodyProp) ? bodyProp.GetString() : string.Empty;

                var versionStr = tag.TrimStart('v', 'V').Split('-')[0];
                if (!Version.TryParse(versionStr, out var remoteVersion))
                {
                    if (!isStartup)
                    {
                        await ShowMessageAsync("Update Check Failed", $"Unrecognized release version tag: {tag}");
                    }
                    return;
                }
                var currentVersion = GetCurrentVersion();

                var relMajor = remoteVersion.Major;
                var relMinor = remoteVersion.Minor;
                var relBuild = remoteVersion.Build >= 0 ? remoteVersion.Build : 0;
                var relRevision = remoteVersion.Revision >= 0 ? remoteVersion.Revision : 0;

                var curMajor = currentVersion.Major;
                var curMinor = currentVersion.Minor;
                var curBuild = currentVersion.Build >= 0 ? currentVersion.Build : 0;
                var curRevision = currentVersion.Revision >= 0 ? currentVersion.Revision : 0;

                var normalizedRemote = new Version(relMajor, relMinor, relBuild, relRevision);
                var normalizedCurrent = new Version(curMajor, curMinor, curBuild, curRevision);

                if (normalizedRemote > normalizedCurrent)
                {
                    bool update = await ConfirmAsync(
                        "Update Available",
                        $"A new version ({tag}) is available. Would you like to view the release page?\n\nChangelog:\n{changelog}",
                        "Update"
                    );

                    if (update && !string.IsNullOrEmpty(downloadUrl))
                    {
                        OpenUrl(downloadUrl);
                    }
                }
                else if (!isStartup)
                {
                    await ShowMessageAsync("Up to Date", $"You are running the latest version ({currentVersion}).");
                }
            }
        }
        catch (System.Net.Http.HttpRequestException httpEx)
        {
            if (!isStartup)
            {
                if (httpEx.StatusCode == System.Net.HttpStatusCode.NotFound)
                {
                    await ShowMessageAsync("Up to Date", "No releases published on GitHub yet.");
                }
                else
                {
                    await ShowMessageAsync("Update Check Failed", $"Could not connect to GitHub: {httpEx.Message}");
                }
            }
        }
        catch (Exception ex)
        {
            if (!isStartup)
            {
                await ShowMessageAsync("Update Check Failed", $"Could not check for updates: {ex.Message}");
            }
        }
    }

    /// <summary>The installed app's version (Android: the package version, set by the host at startup).</summary>
    private static Version GetCurrentVersion() => AppIdentity.Version;

    private void OpenUrl(string url)
    {
        try
        {
            AppServices.OpenUrl(url);
        }
        catch (Exception ex)
        {
            _ = ShowErrorAsync("Link could not be opened",
                OperatingSystem.IsAndroid() ? "The update page could not be opened." : "The link could not be opened in your browser.", ex);
        }
    }
}
