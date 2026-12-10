using System.ComponentModel;
using System.Runtime.ExceptionServices;
using System.Windows;

namespace Drilling.UI.Popup;

public partial class COffsetApplyProgressDialog : Window
{
    private readonly Func<Task<string?>> _apply;
    private bool _running = true;
    private string? _savedFileName;
    private ExceptionDispatchInfo? _error;

    private COffsetApplyProgressDialog(Func<Task<string?>> apply)
    {
        InitializeComponent();
        _apply = apply;
        ContentRendered += ApplyAfterRender;
    }

    internal static string? Apply(Window? owner, Func<Task<string?>> apply)
    {
        var dialog = new COffsetApplyProgressDialog(apply) { Owner = owner };
        dialog.ShowDialog();
        dialog._error?.Throw();
        return dialog._savedFileName;
    }

    private async void ApplyAfterRender(object? sender, EventArgs e)
    {
        ContentRendered -= ApplyAfterRender;
        try
        {
            // Keep the UI context: applying can ask for duplicate-application confirmation.
            _savedFileName = await _apply();
        }
        catch (Exception error)
        {
            _error = ExceptionDispatchInfo.Capture(error);
        }
        finally
        {
            _running = false;
            Close();
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (_running) e.Cancel = true;
    }
}
