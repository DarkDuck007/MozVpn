using System.Threading.Tasks;
using DialogHostAvalonia;
using Moz.App.Core.Hosting;

namespace Moz_Avalonia.Services;

/// <summary>
/// Moz's Android dialogs, drawn into the "MobileDialogHost" DialogHost that MainContainerView creates on Android only.
/// The desktop app has no such host and uses <see cref="WindowDialogService"/>.
/// </summary>
internal sealed class DialogHostDialogService : IDialogService
{
    private const string HostId = "MobileDialogHost";

    public bool IsDialogOpen => DialogHost.IsDialogOpen(HostId);

    public async Task<bool> ShowAsync(string title, string message, string acceptText, string? cancelText)
    {
        var content = DialogContent.Message(title, message, acceptText, cancelText, accepted => DialogHost.Close(HostId, accepted));
        content.Width = 280;
        return await DialogHost.Show(content, HostId) is true;
    }

    public async Task ShowErrorAsync(string title, string whatHappened, string? hint, string? technicalDetail)
    {
        var content = DialogContent.Error(title, whatHappened, hint, technicalDetail, () => DialogHost.Close(HostId, true));
        content.Width = 360;
        await DialogHost.Show(content, HostId);
    }
}
