using System;
using System.Threading.Tasks;
using Avalonia.Threading;
using Moz.App.Core.Hosting;

namespace Moz_Avalonia.Services;

/// <summary>Moz.App.Core's UI-thread access, backed by Avalonia's dispatcher.</summary>
internal sealed class AvaloniaUiDispatcher : IUiDispatcher
{
    public bool CheckAccess() => Dispatcher.UIThread.CheckAccess();

    public void Post(Action action, bool background = false)
    {
        if (background) Dispatcher.UIThread.Post(action, DispatcherPriority.Background);
        else Dispatcher.UIThread.Post(action);
    }

    public Task InvokeAsync(Action action) => Dispatcher.UIThread.InvokeAsync(action).GetTask();
    public Task InvokeAsync(Func<Task> action) => Dispatcher.UIThread.InvokeAsync(action);
    public Task<T> InvokeAsync<T>(Func<T> action) => Dispatcher.UIThread.InvokeAsync(action).GetTask();
}
