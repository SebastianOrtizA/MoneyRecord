using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text.Json;

namespace MoneyRecord.Services.Sync.Lan
{
    public enum LanFailure
    {
        /// <summary>No address answered (the PC is off, not on this network, or a firewall / guest Wi-Fi blocks it).</summary>
        Unreachable,

        /// <summary>Something answered with another certificate than the pairing code named.</summary>
        CertificateMismatch,

        /// <summary>The other device does not know this device (not paired, or the code expired or was used).</summary>
        Rejected,

        /// <summary>The other device speaks another version of the protocol.</summary>
        VersionMismatch
    }

    public sealed class LanSyncException(LanFailure failure, string message, Exception? inner = null) : Exception(message, inner)
    {
        public LanFailure Failure { get; } = failure;
    }

    /// <summary>
    /// A connection to the listening device. As an <see cref="ISyncStore"/> it is the other device's store, so
    /// <see cref="SyncStores.CopyMissingAsync"/> moves change files both ways, and the engine then applies them from the local store.
    /// </summary>
    public sealed class LanSyncSession : ISyncStore, IBlobStore, IAsyncDisposable
    {
        private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(4);
        private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(60);

        private readonly TcpClient _client;
        private readonly SslStream _tls;
        private readonly SemaphoreSlim _turn = new(1, 1);
        private Dictionary<string, long>? _list;
        private bool _broken;

        private LanSyncSession(TcpClient client, SslStream tls, string peerDeviceId, TimeSpan? clockOffset)
        {
            _client = client;
            _tls = tls;
            PeerDeviceId = peerDeviceId;
            ClockOffset = clockOffset;
        }

        public string PeerDeviceId { get; }

        /// <summary>How far the other device's clock is ahead of this one's (negative: behind), judged at the middle of the hello round trip; null from a device that does not say.</summary>
        public TimeSpan? ClockOffset { get; }

        /// <summary>Connects to a device this one is already paired with (the secret it was given when it paired proves it).</summary>
        public static async Task<LanSyncSession> ConnectAsync(IEnumerable<string> addresses, int port, string fingerprint,
            string deviceId, byte[] authSecret, CancellationToken cancellation = default)
        {
            var (session, _) = await OpenAsync(addresses, port, fingerprint, deviceId, null, nonce => ("auth", LanSyncServer.Mac(authSecret, "auth", nonce, deviceId)), cancellation);
            return session;
        }

        /// <summary>
        /// Pairs with the device that showed the code: returns the connection, the sync key all devices share, and this device's own
        /// secret for signing in later (the other device can revoke it).
        /// </summary>
        public static async Task<(LanSyncSession Session, byte[] SyncKey, byte[] AuthSecret)> PairAsync(LanPairingInfo info, string deviceId,
            string deviceName, CancellationToken cancellation = default)
        {
            var secret = Convert.FromBase64String(info.Secret);
            var (session, handover) = await OpenAsync(info.Addresses, info.Port, info.Fingerprint, deviceId, deviceName,
                nonce => ("pair", LanSyncServer.Mac(secret, "pair", nonce, deviceId)), cancellation);
            if (handover is not { Length: 64 })
            {
                await session.DisposeAsync();
                throw new LanSyncException(LanFailure.Rejected, "No key was handed over.");
            }
            return (session, handover[..32], handover[32..]);
        }
        private static async Task<(LanSyncSession, byte[]?)> OpenAsync(IEnumerable<string> addresses, int port, string fingerprint, string deviceId, string? deviceName,
            Func<byte[], (string Op, byte[] Mac)> credentials, CancellationToken cancellation)
        {
            Exception? last = null;
            LanSyncException? mismatch = null; // another machine at one of the addresses (another network, the same private range): the next one may be the real device
            foreach (var address in addresses)
            {
                var client = new TcpClient();
                try
                {
                    using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation))
                    {
                        timeout.CancelAfter(ConnectTimeout);
                        await client.ConnectAsync(address, port, timeout.Token);
                    }
                    var tls = new SslStream(client.GetStream(), false, (_, certificate, _, _) =>
                        certificate != null && LanCertificate.FingerprintOf(certificate) == fingerprint);
                    await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                    {
                        TargetHost = "moneyrecord-sync",
                        EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
                    }, cancellation);

                    using var step = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                    step.CancelAfter(RequestTimeout);
                    var sent = DateTimeOffset.UtcNow;
                    await LanFrames.WriteAsync(tls, LanMessage.Of("hello", ("protocol", LanSyncServer.Protocol.ToString()), ("device", deviceId)), step.Token);
                    var hello = await LanFrames.ReadAsync(tls, step.Token);
                    var received = DateTimeOffset.UtcNow;
                    if (!hello.Ok)
                        throw new LanSyncException(hello["error"] == "version" ? LanFailure.VersionMismatch : LanFailure.Rejected, "The device refused the connection.");

                    var (op, mac) = credentials(Convert.FromBase64String(hello["nonce"]));
                    await LanFrames.WriteAsync(tls, LanMessage.Of(op, ("device", deviceId), ("name", deviceName ?? ""), ("mac", Convert.ToBase64String(mac))), step.Token);
                    var accepted = await LanFrames.ReadAsync(tls, step.Token);
                    if (!accepted.Ok)
                        throw new LanSyncException(LanFailure.Rejected, "The device does not know this one.");

                    TimeSpan? offset = long.TryParse(hello["time"], out var remoteMs)
                        ? TimeSpan.FromMilliseconds(remoteMs - (sent + (received - sent) / 2).ToUnixTimeMilliseconds())
                        : null;
                    return (new LanSyncSession(client, tls, hello["device"], offset), accepted.Body);
                }
                catch (LanSyncException)
                {
                    client.Dispose();
                    throw;
                }
                catch (AuthenticationException ex)
                {
                    client.Dispose();
                    mismatch ??= new LanSyncException(LanFailure.CertificateMismatch, "The certificate is not the one in the pairing code.", ex);
                }
                catch (Exception ex) when (ex is SocketException or IOException or OperationCanceledException or InvalidDataException or FormatException)
                {
                    client.Dispose();
                    cancellation.ThrowIfCancellationRequested();
                    last = ex;
                }
            }
            throw mismatch ?? new LanSyncException(LanFailure.Unreachable, "The other device did not answer.", last);
        }

        private async Task<LanMessage> AskAsync(LanMessage request)
        {
            await _turn.WaitAsync();
            try
            {
                // After a lost or half-read frame the stream is out of step: fail at once instead of reading garbage
                if (_broken)
                    throw new LanSyncException(LanFailure.Unreachable, "The connection was lost.");
                using var timeout = new CancellationTokenSource(RequestTimeout);
                await LanFrames.WriteAsync(_tls, request, timeout.Token);
                var reply = await LanFrames.ReadAsync(_tls, timeout.Token);
                if (!reply.Ok)
                    throw new LanSyncException(LanFailure.Rejected, $"The device refused: {reply["error"]}.");
                return reply;
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or InvalidDataException or ObjectDisposedException)
            {
                _broken = true;
                throw new LanSyncException(LanFailure.Unreachable, "The connection was lost.", ex);
            }
            finally
            {
                _turn.Release();
            }
        }

        private async Task<Dictionary<string, long>> ListAsync() =>
            _list ??= JsonSerializer.Deserialize<Dictionary<string, string>>((await AskAsync(LanMessage.Of("list")))["devices"])!
                .ToDictionary(d => d.Key, d => long.Parse(d.Value));

        public async Task<IReadOnlyList<string>> DevicesAsync() => [.. (await ListAsync()).Keys];

        public async Task<long> LastSeqAsync(string deviceId) => (await ListAsync()).GetValueOrDefault(deviceId);

        public async Task<byte[]?> ReadAsync(string deviceId, long seq)
        {
            var reply = await AskAsync(LanMessage.Of("get", ("device", deviceId), ("seq", seq.ToString())));
            return reply["found"] == "1" ? reply.Body : null;
        }

        public async Task WriteAsync(string deviceId, long seq, byte[] data)
        {
            await AskAsync(new LanMessage(LanMessage.Of("put", ("device", deviceId), ("seq", seq.ToString())).Header, data));
            _list = null;
        }

        public async Task<bool> HasAsync(string hash) =>
            (await AskAsync(LanMessage.Of("blob-has", ("hash", hash))))["found"] == "1";

        public async Task<byte[]?> ReadBlobAsync(string hash)
        {
            var reply = await AskAsync(LanMessage.Of("blob-get", ("hash", hash)));
            return reply["found"] == "1" ? reply.Body : null;
        }

        public async Task WriteBlobAsync(string hash, byte[] sealedBlob) =>
            await AskAsync(new LanMessage(LanMessage.Of("blob-put", ("hash", hash)).Header, sealedBlob));

        /// <summary>The keys the computer uses now (first) and the ones before a rotation: how a phone learns of a new key. Null from a computer that does not say.</summary>
        public async Task<IReadOnlyList<byte[]>?> KeysAsync()
        {
            try
            {
                var body = (await AskAsync(LanMessage.Of("keys"))).Body;
                return body is { Length: > 0 } && body.Length % 32 == 0 ? [.. body.Chunk(32)] : null;
            }
            catch (LanSyncException ex) when (ex.Failure == LanFailure.Rejected)
            {
                return null; // an older computer that does not know the question
            }
        }

        /// <summary>The other device's whole data, for a device that is new or replaces its own (see <see cref="SyncEngine.ApplySnapshotAsync"/>).</summary>
        public async Task<byte[]> SnapshotAsync() =>
            (await AskAsync(LanMessage.Of("snapshot"))).Body ?? throw new LanSyncException(LanFailure.Rejected, "No snapshot.");

        public async ValueTask DisposeAsync()
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await LanFrames.WriteAsync(_tls, LanMessage.Of("bye"), timeout.Token);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
            {
                // Already gone
            }
            await _tls.DisposeAsync();
            _client.Dispose();
            _turn.Dispose();
        }
    }
}
