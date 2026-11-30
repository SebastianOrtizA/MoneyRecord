using System.Text.Json;
using AwesomeAssertions;
using MoneyRecord.Services.Sync;
using Xunit;

namespace MoneyRecord.Tests.Services.Sync;

/// <summary>Stage 26.5a: what the household channel sends, and above all what it never does.</summary>
public sealed class HouseholdExportTests : IAsyncLifetime
{
    private readonly byte[] _personalKey = SyncCrypto.NewKey();
    private readonly byte[] _householdKey = SyncCrypto.NewKey();
    private readonly string _folder = Path.Combine(Path.GetTempPath(), $"moneyrecord-household-{Guid.NewGuid():N}");
    private readonly Clock _time = new() { Now = new DateTimeOffset(2026, 11, 29, 12, 0, 0, TimeSpan.Zero) };
    private SyncTestDevice _device = null!;
    private SyncEngine _household = null!;
    private DirectorySyncStore _store = null!;
    private int _joint, _private, _food, _secret;

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; }
        public override DateTimeOffset GetUtcNow() => Now;
    }

    public async Task InitializeAsync()
    {
        _device = await SyncTestDevice.CreateAsync(_personalKey, _time);
        _household = _device.Household(_householdKey, "COP");
        _store = new DirectorySyncStore(_folder);
        _joint = await _device.AddAccountAsync("Joint");
        _private = await _device.AddAccountAsync("MyStash");
        _food = await _device.AddCategoryAsync("Groceries");
        _secret = await _device.AddCategoryAsync("SecretHobby");
        await ShareAsync("Account", _joint);
        await ShareAsync("Category", _food);
    }

    public async Task DisposeAsync()
    {
        await _device.DisposeAsync();
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { }
    }

    private Task ShareAsync(string table, int id, bool shared = true) => _device.UpdateAsync(table, id, "IsShared", shared ? 1 : 0);

    /// <summary>One household export (a second after the last), and the changes of the file it wrote; none when nothing was sent.</summary>
    private async Task<List<SyncChange>> ExportAsync()
    {
        _time.Now += TimeSpan.FromSeconds(1);
        if (await _household.ExportAsync(_store) == 0)
            return [];
        var device = (await _store.DevicesAsync()).Single();
        var seq = await _store.LastSeqAsync(device);
        var data = (await _store.ReadAsync(device, seq))!;
        return JsonSerializer.Deserialize<SyncBatch>(SyncCrypto.Open(_householdKey, $"{device}/{seq:D8}", data))!.Changes;
    }

    private Task<string> GidAsync(string table, int id) =>
        _device.Db.ExecuteScalarAsync<string>("SELECT GlobalId FROM SyncMeta WHERE TableName = ? AND LocalId = ?", table, id);

    private static string Text(SyncChange change, string column) => change.Fields![column].ToString();

    [Fact]
    public async Task OnlySharedRowsAndColumnsLeave()
    {
        var payee = await _device.AddPayeeAsync("Market");
        var privatePayee = await _device.AddPayeeAsync("SecretShop");
        var shared = await _device.AddTransactionAsync(_food, _joint, 100, payee);
        await _device.Db.ExecuteAsync(
            "UPDATE \"Transaction\" SET Tags = 'SecretTag', ReceiptPhotoPath = 'SecretPath', ExternalId = 'SecretBank', OccurrenceKey = 'SecretKey', " +
            "ConvertedAmountCents = 987654, DebtId = 41, TripId = 42, TripCategoryId = 43 WHERE Id = ?", shared);
        await _device.AddTransactionAsync(_secret, _private, 200, privatePayee);
        await _device.AddTransferAsync(_private, _private, 300);
        await _device.AddBudgetAsync(_food, 400);

        var changes = await ExportAsync();

        changes.Select(c => c.Table).Should().BeEquivalentTo("Account", "Category", "Payee", "Transaction");
        foreach (var change in changes)
            change.Fields!.Keys.Should().BeSubsetOf(HouseholdSchema.Shared[change.Table]);
        var json = JsonSerializer.Serialize(changes);
        json.Should().NotContain("Secret").And.NotContain("MyStash").And.NotContain("987654");
        json.Should().NotContain(await GidAsync("Account", _private)).And.NotContain(await GidAsync("Category", _secret));
        (await ExportAsync()).Should().BeEmpty();
    }

    [Fact]
    public void EveryColumnOfTheSharedTablesIsDecided()
    {
        string[] withheld =
        [
            "Account.IsDefault", "Account.IsDebt", "Category.IsDebtInterest", "Category.IsTravel", "Transaction.DebtId", "Transaction.TripId",
            "Transaction.TripCategoryId", "Transaction.OccurrenceKey", "Transaction.Tags", "Transaction.ReceiptPhotoPath",
            "Transaction.ExternalId", "Transaction.ConvertedAmountCents", "Transaction.ConvertedCurrencyCode"
        ];
        var db = _device.Db.GetConnection();
        var all = HouseholdSchema.Shared.Keys.SelectMany(table => db.GetMapping(SyncSchema.TypeOf(table)).Columns
            .Where(c => !c.IsPK).Select(c => $"{table}.{c.Name}"));
        var shared = HouseholdSchema.Shared.SelectMany(t => t.Value.Select(c => $"{t.Key}.{c}"));

        all.Should().BeEquivalentTo(shared.Concat(withheld), "a new column is private or shared on purpose");
    }

    [Fact]
    public async Task PrivateEndsArePlaceholders_AndAnEmptyCurrencyIsTheBase()
    {
        await _device.UpdateAsync("Account", _joint, "CurrencyCode", "");
        await _device.AddTransactionAsync(_secret, _joint, 100);
        var transfer = await _device.AddTransferAsync(_joint, _private, 500);
        await _device.UpdateAsync("Transfer", transfer, "DestinationAmountCents", 777);

        var changes = await ExportAsync();

        Text(changes.Single(c => c.Table == "Account"), "CurrencyCode").Should().Be("COP");
        Text(changes.Single(c => c.Table == "Transaction"), "CategoryId").Should().Be(HouseholdSchema.PrivateCategory);
        var sent = changes.Single(c => c.Table == "Transfer");
        Text(sent, "SourceAccountId").Should().Be(await GidAsync("Account", _joint));
        Text(sent, "DestinationAccountId").Should().Be(HouseholdSchema.PrivateAccount);
        Text(sent, "DestinationAmountCents").Should().Be("500");
    }

    [Fact]
    public async Task ADebtAccountIsNeverShared()
    {
        await _device.UpdateAsync("Account", _private, "IsDebt", 1);
        await ShareAsync("Account", _private);
        await _device.AddTransactionAsync(_food, _private, 100);

        var changes = await ExportAsync();

        changes.Select(c => c.Table).Should().BeEquivalentTo("Account", "Category");
    }

    [Fact]
    public async Task ADeletedEntry_AndOneMovedToAPrivateAccount_GoOutAsEmptyDeletes_AndComeBackNewer()
    {
        var deleted = await _device.AddTransactionAsync(_food, _joint, 100);
        var moved = await _device.AddTransactionAsync(_food, _joint, 200);
        await ExportAsync();
        var movedGid = await GidAsync("Transaction", moved);

        await _device.DeleteAsync("Transaction", deleted);
        await _device.UpdateAsync("Transaction", moved, "AccountId", _private);
        var changes = await ExportAsync();

        changes.Should().HaveCount(2).And.OnlyContain(c => c.Deleted && c.Fields == null);
        var gone = changes.Single(c => c.GlobalId == movedGid);

        await _device.UpdateAsync("Transaction", moved, "AmountCents", 201);
        (await ExportAsync()).Should().BeEmpty("it is private now");

        await _device.UpdateAsync("Transaction", moved, "AccountId", _joint);
        var back = (await ExportAsync()).Single();
        back.Deleted.Should().BeFalse();
        back.Clock.Should().BeGreaterThan(gone.Clock);
    }

    [Fact]
    public async Task UnsharingAnAccount_SaysSoOnce_AndLeavesItsHistory_UntilItIsSharedAgain()
    {
        var edited = await _device.AddTransactionAsync(_food, _joint, 100);
        var deleted = await _device.AddTransactionAsync(_food, _joint, 200);
        await ExportAsync();

        await ShareAsync("Account", _joint, false);
        var unshare = (await ExportAsync()).Single();
        unshare.Table.Should().Be("Account");
        unshare.Deleted.Should().BeFalse();
        Text(unshare, "IsShared").Should().Be("0");

        await _device.UpdateAsync("Account", _joint, "Name", "RenamedLater");
        await _device.UpdateAsync("Transaction", edited, "AmountCents", 101);
        await _device.DeleteAsync("Transaction", deleted);
        await _device.AddTransactionAsync(_food, _joint, 300);
        (await ExportAsync()).Should().BeEmpty();

        await ShareAsync("Account", _joint);
        var changes = await ExportAsync();
        changes.Should().HaveCount(4);
        changes.Where(c => c.Table == "Transaction" && !c.Deleted).Select(c => Text(c, "AmountCents")).Should().BeEquivalentTo("101", "300");
        changes.Should().ContainSingle(c => c.Deleted);
    }

    [Fact]
    public async Task ADeletedSharedAccount_AndAnEntryMovedOutOfIt_AreDeleted()
    {
        var moved = await _device.AddTransactionAsync(_food, _joint, 100);
        await ExportAsync();

        await _device.UpdateAsync("Transaction", moved, "AccountId", _private);
        await _device.DeleteAsync("Account", _joint);
        var changes = await ExportAsync();

        changes.Select(c => c.Table).Should().BeEquivalentTo("Account", "Transaction");
        changes.Should().OnlyContain(c => c.Deleted);
    }

    [Fact]
    public async Task SharingWhatWasPrivate_SendsTheEntriesThatShowedItAgain()
    {
        await _device.AddTransactionAsync(_secret, _joint, 100);
        await _device.AddTransferAsync(_joint, _private, 500);
        var first = await ExportAsync();

        await ShareAsync("Category", _secret);
        await ShareAsync("Account", _private);
        var changes = await ExportAsync();

        var transaction = changes.Single(c => c.Table == "Transaction");
        Text(transaction, "CategoryId").Should().Be(await GidAsync("Category", _secret));
        transaction.Clock.Should().BeGreaterThan(first.Single(c => c.Table == "Transaction").Clock);
        Text(changes.Single(c => c.Table == "Transfer"), "DestinationAccountId").Should().Be(await GidAsync("Account", _private));
        (await ExportAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task AFileWrittenButNotRecorded_CountsAsSent()
    {
        var transaction = await _device.AddTransactionAsync(_food, _joint, 100);
        await ExportAsync();
        await _device.DeleteAsync("Transaction", transaction);
        await ExportAsync();
        // As if the app stopped after writing the second file: the delete still marked, the file number not moved on
        await _device.Db.ExecuteAsync("UPDATE SyncMeta SET HouseholdDirty = 1 WHERE Deleted = 1");
        await _device.Db.ExecuteAsync("UPDATE SyncPeerState SET LastSeq = 1 WHERE DeviceId LIKE 'household:%'");

        (await _household.ExportAsync(_store)).Should().Be(0);
        (await _store.LastSeqAsync((await _store.DevicesAsync()).Single())).Should().Be(2);
    }

    [Fact]
    public async Task TheChannelsKeepTheirOwnMarksAndFileNumbers()
    {
        await _device.AddTransactionAsync(_secret, _private, 100);
        var personal = await _device.Engine.ExportAsync(_device.Store);
        var household = await ExportAsync();

        household.Should().HaveCount(2);
        personal.Should().BeGreaterThan(household.Count);
        await _device.AddTransactionAsync(_food, _joint, 200);
        (await ExportAsync()).Should().ContainSingle();
        (await _device.Engine.ExportAsync(_device.Store)).Should().Be(1, "the household export took nothing from the personal one");
        var device = (await _store.DevicesAsync()).Single();
        (await _store.LastSeqAsync(device)).Should().Be(2);
        (await _device.Store.LastSeqAsync(device)).Should().Be(2);
    }

    [Fact]
    public async Task ASnapshotHoldsOnlyWhatIsShared_AndALaterDeleteFollowsIt()
    {
        var transaction = await _device.AddTransactionAsync(_food, _joint, 100);
        await _device.AddTransactionAsync(_secret, _private, 200);

        var snapshot = await _household.CreateSnapshotAsync();
        var batch = JsonSerializer.Deserialize<SyncBatch>(SyncCrypto.Open(_householdKey, "snapshot", snapshot))!;

        batch.Changes.Select(c => c.Table).Should().BeEquivalentTo("Account", "Category", "Transaction");
        JsonSerializer.Serialize(batch).Should().NotContain("MyStash").And.NotContain("SecretHobby");
        await _device.DeleteAsync("Transaction", transaction);
        (await ExportAsync()).Should().ContainSingle(c => c.Deleted);
    }

    [Fact]
    public async Task TheChannelCannotApplyYet()
    {
        await FluentActions.Awaiting(() => _household.ApplyAsync(_store)).Should().ThrowAsync<NotSupportedException>();
    }
}
