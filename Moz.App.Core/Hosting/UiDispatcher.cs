using System;
using System.Threading.Tasks;

namespace Moz.App.Core.Hosting;

/// <summary>Marshals work onto the frontend's UI thread. The frontend installs its implementation at startup.</summary>
public interface IUiDispatcher
{
    bool CheckAccess();
    void Post(Action action, bool background = false);
    Task InvokeAsync(Action action);
    Task InvokeAsync(Func<Task> action);
    Task<T> InvokeAsync<T>(Func<T> action);
}

/// <summary>
/// Static access to the UI thread for view models. Until a frontend installs <see cref="Current"/>, work runs
/// inline on the calling thread (enough for tests and tools).
/// </summary>
public static class UiDispatcher
{
    public static IUiDispatcher Current { get; set; } = new InlineDispatcher();

    public static bool CheckAccess() => Current.CheckAccess();
    public static void Post(Action action, bool background = false) => Current.Post(action, background);
    public static Task InvokeAsync(Action action) => Current.InvokeAsync(action);
    public static Task InvokeAsync(Func<Task> action) => Current.InvokeAsync(action);
    public static Task<T> InvokeAsync<T>(Func<T> action) => Current.InvokeAsync(action);

    private sealed class InlineDispatcher : IUiDispatcher
    {
        public bool CheckAccess() => true;
        public void Post(Action action, bool background = false) => action();
        public Task InvokeAsync(Action action) { action(); return Task.CompletedTask; }
        public Task InvokeAsync(Func<Task> action) => action();
        public Task<T> InvokeAsync<T>(Func<T> action) => Task.FromResult(action());
    }
}
