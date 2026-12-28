using Android.Content;
using Android.OS;
using Android.Provider;
using InfiniteGPU.MobileProvider;
using Microsoft.Maui.ApplicationModel;

namespace InfiniteGPU.Mobile.Bridge;

/// <summary>New, app-owned Downloads entry. Only make it visible after the entire transfer has succeeded.</summary>
internal sealed class AndroidDestination(Func<bool> visible) : IPhoneDestination
{
    public async Task<bool> SaveAsync(string filename, Func<Stream, long, Task> write, CancellationToken ct)
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(29) || !visible()) return false;
        bool confirmed = await MainThread.InvokeOnMainThreadAsync(async () =>
        {
            if (!visible() || Microsoft.Maui.Controls.Application.Current?.Windows.FirstOrDefault()?.Page is not { } page)
                return false;
            return await page.DisplayAlertAsync("Save to Downloads?", filename, "Save", "Cancel");
        }).WaitAsync(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (!confirmed || !visible()) return false;

        using var root = Android.App.Application.Context.GetExternalFilesDir(null);
        using var disk = new StatFs(root?.AbsolutePath ?? throw new IOException());
        long budget = disk.AvailableBytes / 2;
        if (budget < 1) throw new IOException();
        var resolver = Android.App.Application.Context.ContentResolver ?? throw new IOException();
        var collection = MediaStore.Downloads.ExternalContentUri ?? throw new IOException();
        using var metadata = new ContentValues();
        metadata.Put("_display_name", filename);
        metadata.Put("mime_type", "application/octet-stream");
        metadata.Put("is_pending", 1);
        using var destination = resolver.Insert(collection, metadata) ?? throw new IOException();
        bool published = false;
        try
        {
            await using (var stream = resolver.OpenOutputStream(destination, "w") ?? throw new IOException())
                await write(stream, budget).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            metadata.Clear();
            metadata.Put("is_pending", 0);
            if (resolver.Update(destination, metadata, null, null) != 1) throw new IOException();
            published = true;
            return true;
        }
        finally
        {
            if (!published) resolver.Delete(destination, null, null);
        }
    }
}
