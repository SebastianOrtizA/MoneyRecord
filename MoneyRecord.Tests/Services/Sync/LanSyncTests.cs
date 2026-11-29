using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using MoneyRecord.Models;
using MoneyRecord.Services.Sync;
using MoneyRecord.Services.Sync.Lan;
using Xunit;

namespace MoneyRecord.Tests.Services.Sync;

/// <summary>Stage 26.3a-1: the local-network link over real loopback sockets and TLS, between two real databases.</summary>
public sealed class LanSyncTests : IAsyncLifetime
{
    private static readonly string[] Loopback = ["127.0.0.1"];
    private readonly byte[] _key = SyncCrypto.NewKey();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 14, 12, 0, 0, TimeSpan.Zero));
    private readonly List<IAsyncDisposable> _disposables = [];
    private readonly MemoryRegistry _registry = new();
    private SyncTestDevice _a = null!;
    private LanSyncServer _server = null!;

    public async Task InitializeAsync()
    {
        _a = await SyncTestDevice.CreateAsync(_key, TimeProvider.System);
        _disposables.Add(_a);
        var (certificate, _) = LanCertificate.Create();
        _server = new LanSyncServer(certificate, _key, _a.DeviceId, "Test PC", _a.Store, _a.Engine.CreateSnapshotAsync, _registry, _time);
        _server.Start();
        _disposables.Add(_server);
    }

    public async Task DisposeAsync()
    {
        foreach (var disposable in _disposables.AsEnumerable().Reverse())
            await disposable.DisposeAsync();
    }

    private LanPairingInfo Offer(TimeSpan? validFor = null) => _server.CreatePairingOffer(Loopback, validFor ?? TimeSpan.FromMinutes(5));

    [Fact]
    public void PairingCode_SurvivesBeingTypedAsText_AndBadTextIsRefused()
    {
        var info = Offer();

        LanPairingInfo.TryParse(info.ToText()).Should().BeEquivalentTo(info);
        LanPairingInfo.TryParse("hello").Should().BeNull();
        LanPairingInfo.TryParse(null).Should().BeNull();
        LanPairingInfo.TryParse("moneyrecord-sync:1:%%%").Should().BeNull();
        LanPairingInfo.TryParse(info.ToText()[..^8]).Should().BeNull();
    }

    [Fact]
    public async Task ScanningTheCode_HandsOverTheSyncKey()
    {
        var (session, key, _) = await LanSyncSession.PairAsync(Offer(), "phone", "Phone", default);
        await using var _ = session;

        key.Should().Equal(_key);
        session.PeerDeviceId.Should().Be(_a.DeviceId);
    }

    [Fact]
    public async Task TheSession_KnowsHowFarTheOtherClockIsOff()
    {
        _time.SetUtcNow(DateTimeOffset.UtcNow.AddMinutes(10)); // the computer's clock runs ten minutes fast

        var (session, _, _) = await LanSyncSession.PairAsync(Offer(), "phone", "Phone", default);
        await using var _ = session;

        session.ClockOffset.Should().NotBeNull();
        session.ClockOffset!.Value.TotalSeconds.Should().BeApproximately(600, 5);
        SyncClock.IsSkewed((int)session.ClockOffset.Value.TotalSeconds).Should().BeTrue();
        SyncClock.IsSkewed(90).Should().BeFalse();
        SyncClock.IsSkewed(-121).Should().BeTrue();
    }

    [Fact]
    public async Task AnOpenSession_StopsBeingServed_WhenItsDeviceIsRemoved_AndNeverGetsTheNewKey()
    {
        var (session, _, _) = await LanSyncSession.PairAsync(Offer(), "phone", "Phone", default);
        await using var _ = session;
        (await session.KeysAsync()).Should().ContainSingle().Which.Should().Equal(_key);

        _registry.Devices.Clear(); // removed at the computer, while the connection is open
        _server.SetKeys([SyncCrypto.NewKey(), _key]);

        (await session.KeysAsync()).Should().BeNull("the removed device is refused, not told the new key");
        var list = () => session.DevicesAsync();
        await list.Should().ThrowAsync<LanSyncException>();
    }

    [Fact]
    public async Task ACode_WorksOnce()
    {
        var info = Offer();
        var (first, _, _) = await LanSyncSession.PairAsync(info, "phone", "Phone", default);
        await first.DisposeAsync();

        var again = () => LanSyncSession.PairAsync(info, "another-phone", "Phone", default);

        (await again.Should().ThrowAsync<LanSyncException>()).Which.Failure.Should().Be(LanFailure.Rejected);
    }

    [Fact]
    public async Task AnExpiredCode_IsRefused()
    {
        var info = Offer(TimeSpan.FromMinutes(5));
        _time.Advance(TimeSpan.FromMinutes(6));

        var act = () => LanSyncSession.PairAsync(info, "phone", "Phone", default);

        (await act.Should().ThrowAsync<LanSyncException>()).Which.Failure.Should().Be(LanFailure.Rejected);
    }

    [Fact]
    public async Task AWrongSecret_IsRefused()
    {
        var info = Offer() with { Secret = Convert.ToBase64String(new byte[16]) };

        var act = () => LanSyncSession.PairAsync(info, "phone", "Phone", default);

        (await act.Should().ThrowAsync<LanSyncException>()).Which.Failure.Should().Be(LanFailure.Rejected);
    }

    [Fact]
    public async Task AnotherCertificateThanTheCodeNames_IsNotTrusted()
    {
        var info = Offer() with { Fingerprint = new string('A', 64) };

        var act = () => LanSyncSession.PairAsync(info, "phone", "Phone", default);

        (await act.Should().ThrowAsync<LanSyncException>()).Which.Failure.Should().Be(LanFailure.CertificateMismatch);
    }

    [Fact]
    public async Task APairedDevice_ConnectsWithTheKey_AnotherKeyIsRefused()
    {
        var info = Offer();
        var (first, _, secret) = await LanSyncSession.PairAsync(info, "phone", "Phone", default);
        await first.DisposeAsync();

        await using (var session = await LanSyncSession.ConnectAsync(Loopback, info.Port, info.Fingerprint, "phone", secret))
            session.PeerDeviceId.Should().Be(_a.DeviceId);

        var wrong = () => LanSyncSession.ConnectAsync(Loopback, info.Port, info.Fingerprint, "phone", SyncCrypto.NewKey());
        (await wrong.Should().ThrowAsync<LanSyncException>()).Which.Failure.Should().Be(LanFailure.Rejected);
    }

    [Fact]
    public async Task APairedDevice_IsRegisteredWithItsName_AndRemovingItLocksItOutAtOnce()
    {
        var info = Offer();
        var (first, _, secret) = await LanSyncSession.PairAsync(info, "phone", "Ana Phone", default);
        await first.DisposeAsync();
        _registry.Devices["phone"].Name.Should().Be("Ana Phone");

        await using (await LanSyncSession.ConnectAsync(Loopback, info.Port, info.Fingerprint, "phone", secret)) { }
        _registry.Seen.Should().Contain("phone");

        _registry.Devices.Remove("phone");
        var again = () => LanSyncSession.ConnectAsync(Loopback, info.Port, info.Fingerprint, "phone", secret);
        (await again.Should().ThrowAsync<LanSyncException>()).Which.Failure.Should().Be(LanFailure.Rejected);
    }

    [Fact]
    public async Task TheSharedKeyAlone_DoesNotSignADeviceIn()
    {
        var info = Offer();
        var (first, _, _) = await LanSyncSession.PairAsync(info, "phone", "Phone", default);
        await first.DisposeAsync();

        var withTheKey = () => LanSyncSession.ConnectAsync(Loopback, info.Port, info.Fingerprint, "phone", _key);

        (await withTheKey.Should().ThrowAsync<LanSyncException>()).Which.Failure.Should().Be(LanFailure.Rejected);
    }
    [Fact]
    public async Task NobodyListening_IsReportedAsUnreachable()
    {
        var info = Offer();
        await _server.DisposeAsync();

        var act = () => LanSyncSession.ConnectAsync(Loopback, info.Port, info.Fingerprint, "phone", _key);

        (await act.Should().ThrowAsync<LanSyncException>()).Which.Failure.Should().Be(LanFailure.Unreachable);
    }

    [Fact]
    public async Task AFileNamedLikeAPath_IsNotWrittenOutsideTheStore()
    {
        var info = Offer();
        var (session, _, _) = await LanSyncSession.PairAsync(info, "phone", "Phone", default);
        await using var _ = session;

        var act = () => session.WriteAsync("../evil", 1, [1, 2, 3]);

        await act.Should().ThrowAsync<LanSyncException>();
        Directory.Exists(Path.Combine(Path.GetTempPath(), "evil")).Should().BeFalse();
    }

    [Fact]
    public async Task TwoDevices_KeepInStepThroughTheLink_BothWays()
    {
        _a.AddCategoryAsync("Test Pets").Wait();
        var b = await SyncTestDevice.CreateAsync(_key, TimeProvider.System);
        _disposables.Add(b);

        // Pairing: scan, take the other device's data
        var info = Offer();
        var (pairing, key, secret) = await LanSyncSession.PairAsync(info, b.DeviceId, "Phone", default);
        await b.Engine.ApplySnapshotAsync(await pairing.SnapshotAsync(), replaceLocalData: true);
        await pairing.DisposeAsync();
        key.Should().Equal(_key);

        // Both change things, then B connects and exchanges files; A applies what arrived
        var storeChanged = new TaskCompletionSource();
        _server.StoreChanged += () => storeChanged.TrySetResult();
        await _a.AddCategoryAsync("Test From PC");
        await b.AddCategoryAsync("Test From Phone");
        await _a.Engine.ExportAsync(_a.Store);
        await b.Engine.ExportAsync(b.Store);

        await using (var session = await LanSyncSession.ConnectAsync(Loopback, info.Port, info.Fingerprint, b.DeviceId, secret))
        {
            await SyncStores.CopyMissingAsync(b.Store, session);
            await SyncStores.CopyMissingAsync(session, b.Store);
        }
        await storeChanged.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await b.Engine.ApplyAsync(b.Store);
        await _a.Engine.ApplyAsync(_a.Store);

        (await b.DescribeAsync()).Should().Be(await _a.DescribeAsync());
        (await _a.Db.Table<Category>().ToListAsync()).Select(c => c.Name).Should().Contain(["Test From Phone", "Test From PC", "Test Pets"]);
    }

    [Fact]
    public async Task GetWithAPathLikeName_IsRefused()
    {
        var (session, _, _) = await LanSyncSession.PairAsync(Offer(), "phone", "Phone", default);
        await using var _ = session;

        var act = () => session.ReadAsync("..", 1);

        (await act.Should().ThrowAsync<LanSyncException>()).Which.Failure.Should().Be(LanFailure.Rejected);
    }

    [Fact]
    public async Task AClientNotSignedInYet_CannotMakeTheServerReadAHugeBody()
    {
        var info = Offer();
        using (var raw = new TcpClient())
        {
            await raw.ConnectAsync("127.0.0.1", info.Port);
            await using var tls = new SslStream(raw.GetStream(), false, (_, _, _, _) => true);
            await tls.AuthenticateAsClientAsync("moneyrecord-sync");
            var header = System.Text.Encoding.UTF8.GetBytes("{\"op\":\"hello\",\"protocol\":\"1\"}");
            var frame = new byte[4 + header.Length + 4];
            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(frame, header.Length);
            header.CopyTo(frame, 4);
            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(4 + header.Length), 50_000_000);
            await tls.WriteAsync(frame);

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            (await tls.ReadAsync(new byte[16], timeout.Token)).Should().Be(0, "the server closes the connection");
        }

        await using var session = (await LanSyncSession.PairAsync(info, "phone", "Phone", default)).Session; // and still serves others
    }

    [Fact]
    public async Task AnotherMachineAtTheFirstAddress_DoesNotStopTheNextAddressFromBeingTried()
    {
        var (certificate, _) = LanCertificate.Create();
        await using var real = new LanSyncServer(certificate, _key, _a.DeviceId, "Real PC", _a.Store, _a.Engine.CreateSnapshotAsync, _registry);
        var port = real.Start(0, IPAddress.Loopback);
        var (otherCertificate, _) = LanCertificate.Create();
        await using var impostor = new LanSyncServer(otherCertificate, _key, "someoneelse", "Other PC", _a.Store, _a.Engine.CreateSnapshotAsync, _registry);
        impostor.Start(port, IPAddress.Parse("127.0.0.2"));

        var info = real.CreatePairingOffer(["127.0.0.2", "127.0.0.1"], TimeSpan.FromMinutes(5));
        var (session, key, _) = await LanSyncSession.PairAsync(info, "phone", "Phone", default);
        await session.DisposeAsync();
        key.Should().Equal(_key);

        var onlyImpostor = () => LanSyncSession.PairAsync(info with { Addresses = ["127.0.0.2"] }, "phone", "Phone", default);
        (await onlyImpostor.Should().ThrowAsync<LanSyncException>()).Which.Failure.Should().Be(LanFailure.CertificateMismatch);
    }

    [Fact]
    public async Task Frames_AreBigEndian_AndRefuseBodiesOverTheLimit()
    {
        var stream = new MemoryStream();
        await LanFrames.WriteAsync(stream, LanMessage.Of("x"), default);
        stream.ToArray()[..4].Should().Equal(0, 0, 0, (byte)(stream.Length - 8));

        var big = new MemoryStream();
        await LanFrames.WriteAsync(big, new LanMessage(LanMessage.Of("x").Header, new byte[1000]), default);
        big.Position = 0;
        var act = () => LanFrames.ReadAsync(big, default, maxBody: 100);
        await act.Should().ThrowAsync<InvalidDataException>();
    }

    [Fact]
    public async Task Frames_RefuseABadLength()
    {
        var bad = new MemoryStream(BitConverter.GetBytes(int.MaxValue));

        var act = () => LanFrames.ReadAsync(bad, default);

        await act.Should().ThrowAsync<InvalidDataException>();
    }

    /// <summary>The devices the test server has paired with, in memory.</summary>
    internal sealed class MemoryRegistry : ILanDeviceRegistry
    {
        public Dictionary<string, (string Name, byte[] Secret)> Devices { get; } = [];
        public List<string> Seen { get; } = [];

        public Task<byte[]?> SecretOfAsync(string deviceId) => Task.FromResult(Devices.TryGetValue(deviceId, out var d) ? d.Secret : null);

        public Task<byte[]> RegisterAsync(string deviceId, string name)
        {
            var secret = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
            Devices[deviceId] = (name, secret);
            return Task.FromResult(secret);
        }

        public Task SeenAsync(string deviceId)
        {
            Seen.Add(deviceId);
            return Task.CompletedTask;
        }
    }}
