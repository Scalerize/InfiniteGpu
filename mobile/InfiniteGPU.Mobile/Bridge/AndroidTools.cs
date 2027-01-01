using Android.Text;
using Android.Views;
using Android.Widget;
#if JAVASCRIPT_TOOLS
using Com.Scalerize.Tools;
#endif
using InfiniteGPU.ClientBridge;
using InfiniteGPU.Tools;
using Microsoft.Maui.ApplicationModel;
using Microsoft.Maui.Storage;

namespace InfiniteGPU.Mobile.Bridge;

internal sealed class AndroidToolVault : IToolVault
{
    public Task<string?> ReadAsync(string key, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return SecureStorage.Default.GetAsync(key).WaitAsync(ct);
    }

    public Task WriteAsync(string key, string value, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return SecureStorage.Default.SetAsync(key, value);
    }

    public Task<string?> PromptAsync(string title, string message, bool password, CancellationToken ct) =>
        MainThread.InvokeOnMainThreadAsync(async () =>
        {
            ct.ThrowIfCancellationRequested();
            var activity = Platform.CurrentActivity ?? throw new OperationCanceledException();
            var completion = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var field = new EditText(activity)
            {
                InputType = InputTypes.ClassText | InputTypes.TextFlagNoSuggestions |
                    (password ? InputTypes.TextVariationPassword : InputTypes.TextVariationVisiblePassword),
                ImportantForAutofill = ImportantForAutofill.NoExcludeDescendants,
                SaveEnabled = false
            };
            field.SetSingleLine(true);
            using var builder = new Android.App.AlertDialog.Builder(activity);
            builder.SetTitle(title);
            builder.SetMessage(message);
            builder.SetView(field);
            builder.SetPositiveButton("Continue", (_, _) => completion.TrySetResult(field.Text));
            builder.SetNegativeButton("Cancel", (_, _) => completion.TrySetResult(null));
            using var dialog = builder.Create() ?? throw new OperationCanceledException();
            dialog.CancelEvent += (_, _) => completion.TrySetResult(null);
            dialog.DismissEvent += (_, _) => completion.TrySetResult(null);
            dialog.Window?.AddFlags(WindowManagerFlags.Secure);
            dialog.Show();
            try { return await completion.Task.WaitAsync(ct); }
            finally
            {
                field.Text = "";
                dialog.Dismiss();
            }
        });
}

#if JAVASCRIPT_TOOLS
internal sealed class AndroidJavaScript : IJavaScriptSandbox
{
    public bool Available => ScriptSession.Available(Android.App.Application.Context);

    public Task<string> EvaluateAsync(string script, CancellationToken ct) => Task.Run(() =>
    {
        using var session = new ScriptSession();
        using var stop = ct.Register(() =>
        {
            try { session.Stop(); }
            catch (Java.Lang.Exception) { }
        });
        try
        {
            string? result = session.Run(Android.App.Application.Context, script);
            ct.ThrowIfCancellationRequested();
            return result ?? throw new ToolException("JavaScript must return a JSON value.");
        }
        catch (Java.Lang.Exception)
        {
            ct.ThrowIfCancellationRequested();
            throw new ToolException("The isolate is unavailable or the script exceeded its limits.");
        }
    }, ct);
}
#endif
