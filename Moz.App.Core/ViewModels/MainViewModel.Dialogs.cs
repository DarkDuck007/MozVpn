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
    public Task<bool> ShowDialogAsync(string title, string message, string acceptText, bool showCancel = true) =>
        AppServices.Dialogs.ShowAsync(title, message, acceptText, showCancel ? "Cancel" : null);

    public async Task ShowMessageAsync(string title, string message)
    {
        if (OperatingSystem.IsAndroid())
        {
            await ShowDialogAsync(title, message, "OK", false);
        }
        else
        {
            await ConfirmAsync(title, message, "OK");
        }
    }

    private readonly SemaphoreSlim _errorDialogGate = new(1, 1);

    /// <summary>
    /// Reports a failure the user needs to know about as a popup (never in the status bar, which is for progress and
    /// informational messages). Shows what failed in plain words, an optional hint on what to do, and the technical
    /// detail separately. Dialogs are queued, so several errors never collide. The full exception goes to the log.
    /// </summary>
    public Task ShowErrorAsync(string title, string whatHappened, Exception? ex = null, string? hint = null)
    {
        if (ex is not null)
            MozUtil.Logger.Log($"[Error] {title}: {whatHappened}{Environment.NewLine}{ex}");
        else
            MozUtil.Logger.Log($"[Error] {title}: {whatHappened}");

        string? detail = ex is null ? null : UnwrapMessage(ex);
        return UiDispatcher.InvokeAsync(async () =>
        {
            await _errorDialogGate.WaitAsync();
            try
            {
                // Another (non-error) dialog may be open; the frontend shows one at a time.
                while (AppServices.Dialogs.IsDialogOpen)
                    await Task.Delay(200);
                await AppServices.Dialogs.ShowErrorAsync(title, whatHappened, hint, detail);
            }
            catch (Exception dialogEx)
            {
                // Never leave a failure visible only in the log: fall back to the status bar and a notification.
                MozUtil.Logger.Log($"[Error] Could not show error dialog: {dialogEx.Message}");
                StatusMessage = $"{title}: {whatHappened}";
                _notifications.Show(title, whatHappened);
            }
            finally
            {
                _errorDialogGate.Release();
            }
        });

        static string UnwrapMessage(Exception e)
        {
            var parts = new List<string>();
            for (var cur = e; cur is not null; cur = cur.InnerException)
                if (!parts.Contains(cur.Message)) parts.Add(cur.Message);
            return string.Join(Environment.NewLine, parts);
        }
    }
}
