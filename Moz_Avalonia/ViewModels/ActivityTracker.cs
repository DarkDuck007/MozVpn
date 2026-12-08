using System;
using System.Threading;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Moz_Avalonia.ViewModels;

/// <summary>
/// Counts overlapping pieces of background work so the UI can show one "busy" indicator for all of them.
/// Wrap each piece in <c>using (tracker.Begin("why")) { … }</c>; <see cref="IsActive"/> is true while any is running.
/// Thread-safe; <see cref="IsActive"/> and <see cref="Description"/> change on the UI thread.
/// </summary>
public sealed partial class ActivityTracker : ObservableObject
{
    private int _count;

    [ObservableProperty] private bool _isActive;

    /// <summary>Description of the most recently started piece of work, or null when idle.</summary>
    [ObservableProperty] private string? _description;

    public IDisposable Begin(string? description = null)
    {
        Interlocked.Increment(ref _count);
        Publish(description);
        return new Scope(this);
    }

    private void End()
    {
        if (Interlocked.Decrement(ref _count) < 0)
            Interlocked.Exchange(ref _count, 0);
        Publish(null);
    }

    private void Publish(string? description)
    {
        void Apply()
        {
            bool active = Volatile.Read(ref _count) > 0;
            IsActive = active;
            if (!active) Description = null;
            else if (description is not null) Description = description;
        }

        if (Dispatcher.UIThread.CheckAccess()) Apply();
        else Dispatcher.UIThread.Post(Apply);
    }

    private sealed class Scope(ActivityTracker owner) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                owner.End();
        }
    }
}
