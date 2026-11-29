using System.Security.Cryptography;
using MoneyRecord.Helpers;
using MoneyRecord.Models;
using MoneyRecord.Services.Interfaces;
using MoneyRecord.Services.Repositories;
using MoneyRecord.Services.Sync.Lan;

namespace MoneyRecord.Services.Sync
{
    /// <summary>
    /// Where receipt files are kept while they travel (Stage 26.4c): sealed blobs named by the SHA-256 of the plain file, so equal files
    /// are one blob. A blob is only ever the sealed bytes: whoever holds the store (a shared folder, the computer) cannot read it.
    /// </summary>
    public interface IBlobStore
    {
        Task<bool> HasAsync(string hash);

        /// <summary>The sealed blob, or null when there is none.</summary>
        Task<byte[]?> ReadBlobAsync(string hash);

        /// <summary>Writes a blob; one that is already there is replaced with the same content.</summary>
        Task WriteBlobAsync(string hash, byte[] sealedBlob);
    }

    /// <summary>A blob store that can say what it holds (re-sealing after a key rotation); its <c>WriteBlobAsync</c> replaces a blob.</summary>
    public interface IListableBlobStore : IBlobStore
    {
        Task<IReadOnlyList<string>> HashesAsync();

        /// <summary>Removes a blob; one that is not there is no error.</summary>
        Task DeleteBlobAsync(string hash);

        /// <summary>When the blob was last written (the store's own clock), or null when it is not there.</summary>
        Task<DateTimeOffset?> WrittenAsync(string hash);
    }

    public static class SyncBlobs
    {
        /// <summary>The largest receipt file that travels; a larger one stays on its device (the owner's choice).</summary>
        public const long MaxBytes = 10 * 1024 * 1024;

        /// <summary>How long an unreferenced blob is kept before the computer deletes it.</summary>
        public static readonly TimeSpan CollectGrace = TimeSpan.FromDays(1);

        /// <summary>What a sealed blob can weigh at most: the file (it may not compress) plus the seal's header.</summary>
        public const int MaxSealedBytes = (int)MaxBytes + 1024;

        /// <summary>A blob name is the lowercase hex SHA-256; the store turns it into a file name, so nothing else is let through.</summary>
        public static bool IsHash(string? name) => name is { Length: 64 } && name.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));

        public static string HashOf(byte[] plain) => Convert.ToHexString(SHA256.HashData(plain)).ToLowerInvariant();

        private static string NameOf(string hash) => "blob/" + hash;

        /// <summary>Seals a file; its name is bound into the seal, so a blob stored under another name does not open.</summary>
        public static byte[] Seal(byte[] key, string hash, byte[] plain) => SyncCrypto.Seal(key, NameOf(hash), plain);

        /// <summary>The file, or null when the blob is not what its name says (another key, another name, damaged, a different file).</summary>
        public static byte[]? Open(byte[] key, string hash, byte[] sealedBlob) => Open([key], hash, sealedBlob);

        /// <summary>As <see cref="Open(byte[], string, byte[])"/>, with the current key first and the keys from before a rotation after it.</summary>
        public static byte[]? Open(IReadOnlyList<byte[]> keys, string hash, byte[] sealedBlob)
        {
            try
            {
                var plain = SyncCrypto.Open(keys, NameOf(hash), sealedBlob);
                return plain.Length <= MaxBytes && HashOf(plain) == hash ? plain : null;
            }
            catch (CryptographicException)
            {
                return null;
            }
            catch (InvalidDataException)
            {
                return null;
            }
        }

        /// <summary>
        /// Puts the receipt files on this device into every store that lacks them; returns how many blobs were written. Files larger
        /// than <see cref="MaxBytes"/>, files that are gone and files that changed since they were hashed are left out. A failing
        /// store throws (the caller reports a folder or a link that cannot be reached); the stores before it have what was sent.
        /// </summary>
        public static async Task<int> UploadAsync(DatabaseInitializer database, byte[] key, IReadOnlyList<IBlobStore> targets, IReceiptStore? receipts = null)
        {
            if (targets.Count == 0)
                return 0;
            var db = await database.GetConnectionAsync();
            var rows = await db.QueryAsync<TransactionAttachment>(
                "SELECT * FROM \"TransactionAttachment\" WHERE ContentHash IS NOT NULL AND Path IS NOT NULL AND Path <> '' AND SizeBytes <= ?", MaxBytes);

            var sent = 0;
            foreach (var group in rows.Where(r => IsHash(r.ContentHash)).GroupBy(r => r.ContentHash!))
            {
                var hash = group.Key;
                var missing = new List<IBlobStore>();
                foreach (var target in targets)
                {
                    if (!await target.HasAsync(hash))
                        missing.Add(target);
                }
                if (missing.Count == 0)
                    continue;

                byte[]? sealedBlob = null;
                foreach (var row in group) // the same file attached twice: any copy will do
                {
                    sealedBlob = await TrySealAsync(key, hash, row.Path, receipts);
                    if (sealedBlob != null)
                        break;
                }
                if (sealedBlob == null)
                    continue;

                foreach (var target in missing)
                {
                    await target.WriteBlobAsync(hash, sealedBlob);
                    sent++;
                }
            }
            return sent;
        }

        private static async Task<byte[]?> TrySealAsync(byte[] key, string hash, string path, IReceiptStore? receipts)
        {
            try
            {
                byte[] plain;
                if (File.Exists(path))
                {
                    if (new FileInfo(path).Length > MaxBytes)
                        return null;
                    plain = await File.ReadAllBytesAsync(path);
                }
                else if (receipts != null && File.Exists(path + ReceiptFiles.EncryptedSuffix))
                {
                    await using var stream = await receipts.OpenReadAsync(path); // decrypted in memory
                    using var memory = new MemoryStream();
                    await stream.CopyToAsync(memory);
                    plain = memory.ToArray();
                }
                else
                {
                    return null;
                }
                return plain.Length <= MaxBytes && HashOf(plain) == hash ? Seal(key, hash, plain) : null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
            {
                return null;
            }
        }

        /// <summary>
        /// Deletes the blobs no attachment row names any more (the receipt or its transaction was deleted); returns how many. Only the
        /// computer calls it, after applying what the phones sent. Only blobs written more than <see cref="CollectGrace"/> ago go: a
        /// blob can arrive before its row (a folder tool delivers in any order, a batch waits for a missing file, a phone syncs between
        /// the apply and the collect), and a row that is not here yet must not cost its blob. Whatever is still lost the device that
        /// holds the file uploads again at its next sync.
        /// </summary>
        public static async Task<int> CollectAsync(DatabaseInitializer database, IListableBlobStore store, DateTimeOffset now)
        {
            var db = await database.GetConnectionAsync();
            var used = (await db.QueryScalarsAsync<string>("SELECT DISTINCT ContentHash FROM \"TransactionAttachment\" WHERE ContentHash IS NOT NULL"))
                .ToHashSet(StringComparer.Ordinal);
            var removed = 0;
            foreach (var hash in await store.HashesAsync())
            {
                if (used.Contains(hash) || await store.WrittenAsync(hash) is not { } written || now - written < CollectGrace)
                    continue;
                await store.DeleteBlobAsync(hash);
                removed++;
            }
            return removed;
        }

        /// <summary>
        /// The receipt file with this hash from the first store that has it, or null. A store that cannot be reached or holds something
        /// that is not the file is passed over.
        /// </summary>
        public static Task<byte[]?> FetchAsync(byte[] key, string hash, IEnumerable<IBlobStore> sources) => FetchAsync([key], hash, sources);

        public static async Task<byte[]?> FetchAsync(IReadOnlyList<byte[]> keys, string hash, IEnumerable<IBlobStore> sources)
        {
            if (!IsHash(hash))
                return null;
            foreach (var source in sources)
            {
                try
                {
                    if (await source.ReadBlobAsync(hash) is { } sealedBlob && Open(keys, hash, sealedBlob) is { } plain)
                        return plain;
                }
                catch (Exception ex) when (ex is LanSyncException or IOException or UnauthorizedAccessException)
                {
                    // Unreachable or unreadable source: try the next
                }
            }
            return null;
        }
    }
}
