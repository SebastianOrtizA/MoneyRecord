using MoneyRecord.Models;
using MoneyRecord.Resources.Strings;
using MoneyRecord.Services.Interfaces;

namespace MoneyRecord.Services.Sync
{
    /// <summary>
    /// Opening a receipt that arrived by sync (Stage 26.4c-3): brings its file onto this device first and tells the user when that
    /// cannot be done. The row is updated in place so the screen can show the file.
    /// </summary>
    public interface IReceiptDownloader
    {
        /// <summary>
        /// The path of the receipt's file on this device, fetching it when it is not here; null when it could not be (the user has been told).
        /// </summary>
        Task<string?> EnsureAsync(TransactionAttachment attachment);
    }

    public sealed class ReceiptDownloader(ISyncService sync, IDialogService dialogs, IErrorHandler errors) : IReceiptDownloader
    {
        public async Task<string?> EnsureAsync(TransactionAttachment attachment)
        {
            if (!attachment.IsMissingHere)
                return attachment.Path;
            if (attachment.IsTooLarge)
            {
                await dialogs.ToastAsync(AppResources.ReceiptTooLarge);
                return null;
            }

            try
            {
                await dialogs.ToastAsync(AppResources.ReceiptDownloading);
                var fetch = await sync.FetchReceiptAsync(attachment.Id);
                if (fetch is { Result: ReceiptFetchResult.Done, Path: { Length: > 0 } path })
                {
                    attachment.Path = path;
                    return path;
                }
                await dialogs.ToastAsync(fetch.Result switch
                {
                    ReceiptFetchResult.Off => AppResources.ReceiptSyncOff,
                    ReceiptFetchResult.TooLarge => AppResources.ReceiptTooLarge,
                    _ => AppResources.ReceiptUnavailable
                });
            }
            catch (Exception ex)
            {
                await errors.HandleAsync(ex, AppResources.ReceiptUnavailable);
            }
            return null;
        }
    }
}
