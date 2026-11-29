using System.Security.Cryptography;

namespace MoneyRecord.Services.Sync
{
    /// <summary>
    /// Key rotation (Stage 26.4d): when a device is removed it still holds the sync key, so the files a shared folder or the computer
    /// keeps are sealed again under a new one. The name of a file does not change, so nothing else has to.
    /// </summary>
    public static class SyncRekey
    {
        /// <summary>
        /// Seals every change file in <paramref name="store"/> under <c>keys[0]</c>; a file that already opens with it is left alone, so
        /// a rotation that was interrupted can simply run again. A file that opens with no key is left as it is. Returns how many were re-sealed.
        /// The store must replace a file it already has, as <see cref="DirectorySyncStore"/> does (atomically); the Android folder store never
        /// replaces a file, so it is not re-sealed on a phone (only the computer, which keeps directory stores, re-seals).
        /// </summary>
        public static async Task<int> ResealFilesAsync(IPrunableSyncStore store, IReadOnlyList<byte[]> keys)
        {
            var count = 0;
            foreach (var device in await store.DevicesAsync())
            {
                foreach (var seq in await store.SeqsAsync(device))
                {
                    var name = $"{device}/{seq:D8}";
                    if (await store.ReadAsync(device, seq) is not { } data)
                        continue;
                    var plain = PlainIfOld(keys, name, data);
                    if (plain == null)
                        continue;
                    await store.WriteAsync(device, seq, SyncCrypto.Seal(keys[0], name, plain));
                    count++;
                }
            }
            return count;
        }

        /// <summary>The same for receipt blobs (named by their hash).</summary>
        public static async Task<int> ResealBlobsAsync(IListableBlobStore store, IReadOnlyList<byte[]> keys)
        {
            var count = 0;
            foreach (var hash in await store.HashesAsync())
            {
                if (await store.ReadBlobAsync(hash) is not { } data || SyncBlobs.Open(keys[0], hash, data) != null)
                    continue;
                if (SyncBlobs.Open(keys, hash, data) is not { } plain)
                    continue;
                await store.WriteBlobAsync(hash, SyncBlobs.Seal(keys[0], hash, plain));
                count++;
            }
            return count;
        }

        /// <summary>The file's content when it is sealed under an older key; null when it is already under the new one (or opens with none).</summary>
        private static byte[]? PlainIfOld(IReadOnlyList<byte[]> keys, string name, byte[] data)
        {
            try
            {
                SyncCrypto.Open(keys[0], name, data);
                return null;
            }
            catch (CryptographicException)
            {
            }
            try
            {
                return SyncCrypto.Open(keys, name, data);
            }
            catch (CryptographicException)
            {
                return null;
            }
        }
    }
}
