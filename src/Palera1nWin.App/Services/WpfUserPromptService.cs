using Palera1nWin.Core.Interaction;

namespace Palera1nWin.App.Services;

public sealed class WpfUserPromptService : IUserPromptService
{
    public async Task<bool> ConfirmAsync(
        UserPromptRequest request,
        CancellationToken cancellationToken = default)
    {
        var app = System.Windows.Application.Current;
        if (app is null)
        {
            return false;
        }

        if (app.Dispatcher.CheckAccess())
        {
            return await ShowDialogAsync(app.MainWindow, request, cancellationToken);
        }

        return await app.Dispatcher.InvokeAsync(
                () => ShowDialogAsync(app.MainWindow, request, cancellationToken),
                System.Windows.Threading.DispatcherPriority.Normal,
                cancellationToken)
            .Task.Unwrap()
            .ConfigureAwait(false);
    }

    private static async Task<bool> ShowDialogAsync(
        System.Windows.Window? owner,
        UserPromptRequest request,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var dialog = new Wpf.Ui.Controls.MessageBox
        {
            Owner = owner,
            Title = request.Title,
            Content = request.Message,
            ShowTitle = true,
        };

        if (request.IsDestructive)
        {
            // Put Cancel on the primary/default path. The destructive action is
            // deliberately secondary and receives Danger styling.
            dialog.PrimaryButtonText = request.CancelText;
            dialog.PrimaryButtonAppearance = Wpf.Ui.Controls.ControlAppearance.Secondary;
            dialog.SecondaryButtonText = request.ConfirmText;
            dialog.SecondaryButtonAppearance = Wpf.Ui.Controls.ControlAppearance.Danger;

            var result = await dialog.ShowDialogAsync(
                showAsDialog: true,
                cancellationToken: cancellationToken);
            return result == Wpf.Ui.Controls.MessageBoxResult.Secondary;
        }

        dialog.PrimaryButtonText = request.ConfirmText;
        dialog.PrimaryButtonAppearance = Wpf.Ui.Controls.ControlAppearance.Primary;
        dialog.CloseButtonText = request.CancelText;
        dialog.CloseButtonAppearance = Wpf.Ui.Controls.ControlAppearance.Secondary;

        var confirmation = await dialog.ShowDialogAsync(
            showAsDialog: true,
            cancellationToken: cancellationToken);
        return confirmation == Wpf.Ui.Controls.MessageBoxResult.Primary;
    }
}
