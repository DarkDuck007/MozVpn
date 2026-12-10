using System.Threading.Tasks;

namespace Moz.App.Core.Hosting;

/// <summary>Modal dialogs drawn by the frontend in its own style. Called on the UI thread.</summary>
public interface IDialogService
{
    /// <summary>True while a dialog is showing (the frontend shows one at a time).</summary>
    bool IsDialogOpen { get; }

    /// <summary>
    /// A message with an accept button and, when <paramref name="cancelText"/> is not null, a cancel button.
    /// Returns true when the user accepted.
    /// </summary>
    Task<bool> ShowAsync(string title, string message, string acceptText, string? cancelText);

    /// <summary>
    /// A failure report: what failed, an optional hint on what to do, and optional technical detail shown apart.
    /// The frontend queues these so several errors never collide.
    /// </summary>
    Task ShowErrorAsync(string title, string whatHappened, string? hint, string? technicalDetail);
}

/// <summary>Used until a frontend installs a dialog service: accepts nothing, shows nothing.</summary>
public sealed class NullDialogService : IDialogService
{
    public bool IsDialogOpen => false;
    public Task<bool> ShowAsync(string title, string message, string acceptText, string? cancelText) => Task.FromResult(false);
    public Task ShowErrorAsync(string title, string whatHappened, string? hint, string? technicalDetail) => Task.CompletedTask;
}
