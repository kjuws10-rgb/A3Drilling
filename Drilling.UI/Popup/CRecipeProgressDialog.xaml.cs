using System.ComponentModel;
using System.Windows;

namespace Drilling.UI.Popup;

public partial class CRecipeProgressDialog : Window
{
    private bool _running = true;

    private CRecipeProgressDialog(string title, string fileName)
    {
        InitializeComponent();
        Title = title;
        RecipeFile.Text = fileName;
        Phase.Text = "잠시 기다려 주세요.";
    }

    internal static Task RunAsync(string title, string fileName, Func<Action<string>, Task> work)
    {
        if (Application.Current?.MainWindow is not { IsVisible: true } owner)
            return work(_ => { });

        var dialog = new CRecipeProgressDialog(title, fileName) { Owner = owner };
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        dialog.ContentRendered += RunAfterRender;
        dialog.ShowDialog();
        return finished.Task;

        async void RunAfterRender(object? sender, EventArgs args)
        {
            dialog.ContentRendered -= RunAfterRender;
            try
            {
                await work(message => dialog.Phase.Text = message);
                finished.TrySetResult();
            }
            catch (Exception error)
            {
                finished.TrySetException(error);
            }
            finally
            {
                dialog._running = false;
                dialog.Close();
            }
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (_running) e.Cancel = true;
    }
}
