using AwesomeAssertions;
using MoneyRecord.Models;
using MoneyRecord.Resources.Strings;
using MoneyRecord.Services.Interfaces;
using MoneyRecord.Services.Sync;
using NSubstitute;
using Xunit;

namespace MoneyRecord.Tests.Services.Sync;

public sealed class ReceiptDownloaderTests
{
    private readonly ISyncService _sync = Substitute.For<ISyncService>();
    private readonly IDialogService _dialogs = Substitute.For<IDialogService>();
    private readonly IErrorHandler _errors = Substitute.For<IErrorHandler>();
    private readonly ReceiptDownloader _sut;

    public ReceiptDownloaderTests() => _sut = new ReceiptDownloader(_sync, _dialogs, _errors);

    private static TransactionAttachment Missing(long size = 10) => new() { Id = 7, Path = "", ContentHash = new string('a', 64), SizeBytes = size };

    [Fact]
    public async Task AFileThatIsHere_IsNotFetched()
    {
        var attachment = new TransactionAttachment { Id = 1, Path = "/r/a.jpg" };

        (await _sut.EnsureAsync(attachment)).Should().Be("/r/a.jpg");

        await _sync.DidNotReceive().FetchReceiptAsync(Arg.Any<int>());
    }

    [Fact]
    public async Task ATooLargeFile_IsExplained_WithoutAsking()
    {
        (await _sut.EnsureAsync(Missing(SyncBlobs.MaxBytes + 1))).Should().BeNull();

        await _dialogs.Received().ToastAsync(AppResources.ReceiptTooLarge);
        await _sync.DidNotReceive().FetchReceiptAsync(Arg.Any<int>());
    }

    [Fact]
    public async Task ADownload_SetsThePath()
    {
        _sync.FetchReceiptAsync(7).Returns(new ReceiptFetch(ReceiptFetchResult.Done, "/r/new.pdf"));
        var attachment = Missing();

        (await _sut.EnsureAsync(attachment)).Should().Be("/r/new.pdf");

        attachment.Path.Should().Be("/r/new.pdf");
    }

    [Theory]
    [InlineData(ReceiptFetchResult.Off, "ReceiptSyncOff")]
    [InlineData(ReceiptFetchResult.Unavailable, "ReceiptUnavailable")]
    public async Task AFailedDownload_SaysWhy(ReceiptFetchResult result, string key)
    {
        _sync.FetchReceiptAsync(7).Returns(new ReceiptFetch(result, null));

        (await _sut.EnsureAsync(Missing())).Should().BeNull();

        var message = key == "ReceiptSyncOff" ? AppResources.ReceiptSyncOff : AppResources.ReceiptUnavailable;
        await _dialogs.Received().ToastAsync(message);
    }

    [Fact]
    public async Task AnException_IsHandled()
    {
        _sync.FetchReceiptAsync(7).Returns<ReceiptFetch>(_ => throw new IOException("x"));

        (await _sut.EnsureAsync(Missing())).Should().BeNull();

        await _errors.Received().HandleAsync(Arg.Any<Exception>(), AppResources.ReceiptUnavailable);
    }
}
