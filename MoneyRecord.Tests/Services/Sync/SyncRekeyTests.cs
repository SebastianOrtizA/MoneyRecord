using System.Security.Cryptography;
using AwesomeAssertions;
using MoneyRecord.Services.Sync;
using Xunit;

namespace MoneyRecord.Tests.Services.Sync;

/// <summary>Stage 26.4d: after a device is removed, the files that stay behind are sealed again under a new key.</summary>
public sealed class SyncRekeyTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), $"moneyrecord-rekey-{Guid.NewGuid():N}");
    private readonly byte[] _old = SyncCrypto.NewKey();
    private readonly byte[] _new = SyncCrypto.NewKey();

    public void Dispose()
    {
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public void AFileOpensWithAnyKeyOfTheList_AndFailsWithNone()
    {
        var data = SyncCrypto.Seal(_old, "A/00000001", [1, 2, 3]);

        SyncCrypto.Open([_new, _old], "A/00000001", data).Should().Equal(1, 2, 3);
        ((Action)(() => SyncCrypto.Open([_new, SyncCrypto.NewKey()], "A/00000001", data))).Should().Throw<CryptographicException>();
    }

    [Fact]
    public async Task ResealingFiles_MovesThemToTheNewKey_KeepsTheirNames_AndCanRunAgain()
    {
        var store = new DirectorySyncStore(_folder);
        await store.WriteAsync("A", 1, SyncCrypto.Seal(_old, "A/00000001", [1]));
        await store.WriteAsync("B", 7, SyncCrypto.Seal(_old, "B/00000007", [7]));
        await store.WriteAsync("B", 8, SyncCrypto.Seal(_new, "B/00000008", [8])); // already new
        await store.WriteAsync("B", 9, [0, 0, 0]);                                // unreadable: left alone

        (await SyncRekey.ResealFilesAsync(store, [_new, _old])).Should().Be(2);
        (await SyncRekey.ResealFilesAsync(store, [_new, _old])).Should().Be(0);

        SyncCrypto.Open(_new, "A/00000001", (await store.ReadAsync("A", 1))!).Should().Equal(1);
        SyncCrypto.Open(_new, "B/00000007", (await store.ReadAsync("B", 7))!).Should().Equal(7);
        ((Action)(() => SyncCrypto.Open(_old, "A/00000001", store.ReadAsync("A", 1).Result!))).Should().Throw<CryptographicException>();
        (await store.ReadAsync("B", 9)).Should().Equal(0, 0, 0);
    }

    [Fact]
    public async Task ResealingBlobs_MovesThemToTheNewKey()
    {
        var store = new DirectorySyncStore(_folder);
        byte[] plain = [5, 5, 5];
        var hash = SyncBlobs.HashOf(plain);
        await store.WriteBlobAsync(hash, SyncBlobs.Seal(_old, hash, plain));

        (await SyncRekey.ResealBlobsAsync(store, [_new, _old])).Should().Be(1);
        (await SyncRekey.ResealBlobsAsync(store, [_new, _old])).Should().Be(0);

        SyncBlobs.Open(_new, hash, (await store.ReadBlobAsync(hash))!).Should().Equal(plain);
        SyncBlobs.Open(_old, hash, (await store.ReadBlobAsync(hash))!).Should().BeNull();
        (await store.HashesAsync()).Should().Equal(hash);
    }
}
