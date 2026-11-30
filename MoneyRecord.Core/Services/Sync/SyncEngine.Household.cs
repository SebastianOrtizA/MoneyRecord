using System.Text.Json;
using MoneyRecord.Models;

namespace MoneyRecord.Services.Sync
{
    /// <summary>
    /// The household channel (Stage 26.5): what is shared with a partner. <paramref name="BaseCurrency"/> is sent for an account that has
    /// no currency of its own, because the partner's base currency may differ.
    /// </summary>
    public sealed record HouseholdChannel(string BaseCurrency);

    /// <summary>
    /// What may leave on the household channel. Allow lists: a column added later stays private until it is listed here (a test makes
    /// sure every column of these tables is decided).
    /// </summary>
    public static class HouseholdSchema
    {
        /// <summary>Sent in place of a private account; whoever applies it keeps its own value.</summary>
        public const string PrivateAccount = "household-private-account";

        /// <summary>Sent in place of a private category; whoever applies it keeps its own value.</summary>
        public const string PrivateCategory = "household-private-category";

        public static readonly IReadOnlyDictionary<string, string[]> Shared = new Dictionary<string, string[]>
        {
            [nameof(Account)] =
            [
                nameof(Account.Name), nameof(Account.InitialBalanceCents), nameof(Account.IconCode), nameof(Account.CreatedDate),
                nameof(Account.AllowNegativeBalance), nameof(Account.CurrencyCode), nameof(Account.IsShared)
            ],
            [nameof(Category)] = [nameof(Category.Name), nameof(Category.Type), nameof(Category.IconCode), nameof(Category.IsShared)],
            [nameof(Payee)] = [nameof(Payee.Name)],
            [nameof(Transaction)] =
            [
                nameof(Transaction.Date), nameof(Transaction.Description), nameof(Transaction.AmountCents), nameof(Transaction.CategoryId),
                nameof(Transaction.Type), nameof(Transaction.AccountId), nameof(Transaction.PayeeId), nameof(Transaction.SplitId)
            ],
            [nameof(Transfer)] =
            [
                nameof(Transfer.Date), nameof(Transfer.AmountCents), nameof(Transfer.DestinationAmountCents),
                nameof(Transfer.SourceAccountId), nameof(Transfer.DestinationAccountId), nameof(Transfer.Description)
            ]
        };
    }

    public sealed partial class SyncEngine
    {
        private const string HouseholdPeerPrefix = "household:";

        private void RequirePersonalChannel()
        {
            if (household != null)
                throw new NotSupportedException("The household channel cannot apply changes yet.");
        }

        private sealed partial class Session
        {
            private const string SharedAccounts = "SELECT Id FROM Account WHERE IsShared = 1 AND IFNULL(IsDebt, 0) = 0";

            /// <summary>The global ids of the rows that are shared right now.</summary>
            private HashSet<string> SharedRows()
            {
                var rows = new HashSet<string>();
                void Add(string table, string where) => rows.UnionWith(db.QueryScalars<string>(
                    $"SELECT m.GlobalId FROM SyncMeta m JOIN \"{table}\" r ON r.Id = m.LocalId WHERE m.TableName = '{table}' AND m.Deleted = 0 AND {where}"));

                Add(nameof(Account), $"r.Id IN ({SharedAccounts})");
                Add(nameof(Category), "r.IsShared = 1");
                Add(nameof(Transaction), $"r.AccountId IN ({SharedAccounts})");
                Add(nameof(Transfer), $"(r.SourceAccountId IN ({SharedAccounts}) OR r.DestinationAccountId IN ({SharedAccounts}))");
                Add(nameof(Payee), $"r.Id IN (SELECT PayeeId FROM \"Transaction\" WHERE AccountId IN ({SharedAccounts}))");
                return rows;
            }

            /// <summary>
            /// The rows to send to the partner: shared rows that changed or were never sent, and for rows the partner has that are not
            /// shared any more, a delete (a deleted row, or an entry moved to a private account) or "no longer shared" (an account or
            /// category). Unsharing an account only stops its entries: the partner keeps that history. What is picked stays marked until
            /// <see cref="MarkExported"/>, so an export that stops half way picks it again.
            /// </summary>
            private List<SyncChange> HouseholdChanges()
            {
                var (shared, sent, metas) = ReadHousehold();
                var changes = new List<SyncChange>();
                foreach (var meta in metas.Values.OrderBy(m => m.Clock))
                {
                    var known = sent.GetValueOrDefault(meta.GlobalId);
                    if (shared.Contains(meta.GlobalId))
                    {
                        if (known != null && !meta.HouseholdDirty)
                            continue;
                        changes.Add(SendShared(meta, shared));
                        meta.HouseholdDirty = true;
                        db.Update(meta);
                    }
                    else if (known != null && meta.HouseholdDirty && Retraction(meta, known, shared, metas) is { } gone)
                    {
                        known.Removed = true;
                        known.RemovedClock = meta.Clock;
                        db.Update(known);
                        changes.Add(gone);
                    }
                }
                return changes;
            }

            /// <summary>Every shared row, for a partner who joins; it counts as sent, so a later delete reaches them.</summary>
            private List<SyncChange> HouseholdSnapshot()
            {
                var (shared, sent, metas) = ReadHousehold();
                var changes = new List<SyncChange>();
                foreach (var meta in metas.Values.Where(m => shared.Contains(m.GlobalId)).OrderBy(m => m.Clock))
                {
                    changes.Add(SendShared(meta, shared));
                    if (!sent.ContainsKey(meta.GlobalId))
                    {
                        // The partners that already joined get it with the next file too
                        meta.HouseholdDirty = true;
                        db.Update(meta);
                    }
                }
                return changes;
            }

            private (HashSet<string> Shared, Dictionary<string, HouseholdSent> Sent, Dictionary<string, SyncMeta> Metas) ReadHousehold()
            {
                var shared = SharedRows();
                var sent = db.Table<HouseholdSent>().ToDictionary(s => s.GlobalId);
                var metas = db.Query<SyncMeta>("SELECT * FROM SyncMeta").ToDictionary(m => m.GlobalId);
                TickRevealed(shared, sent, metas);
                return (shared, sent, metas);
            }

            /// <summary>
            /// A row that the partner must get again although it did not change: it was taken away from them and is shared again, or an
            /// account or category it showed as "Private" is shared now. It gets a new clock, or their copy (same clock) would win.
            /// </summary>
            private void TickRevealed(HashSet<string> shared, Dictionary<string, HouseholdSent> sent, Dictionary<string, SyncMeta> metas)
            {
                foreach (var known in sent.Values.Where(s => shared.Contains(s.GlobalId)))
                {
                    if (!known.Removed && !Ids(known.Hidden).Any(shared.Contains))
                        continue;
                    var meta = metas[known.GlobalId];
                    Touch(meta);
                    db.Update(meta);
                    known.Removed = false;
                    known.Hidden = "";
                    db.Update(known);
                }
            }

            private static string[] Ids(string list) => list.Split(' ', StringSplitOptions.RemoveEmptyEntries);

            /// <summary>The shared columns of a row, with private accounts and categories replaced; records it as sent.</summary>
            private SyncChange SendShared(SyncMeta meta, HashSet<string> shared)
            {
                var fields = SharedFields(meta.TableName, meta.LocalId);
                var accounts = new List<string>();
                var hidden = new List<string>();

                foreach (var (column, parent) in SyncSchema.ForeignKeys[meta.TableName])
                {
                    if (!fields.TryGetValue(column, out var value) || value.ValueKind != JsonValueKind.String)
                        continue;
                    var gid = value.GetString()!;
                    if (shared.Contains(gid))
                    {
                        if (parent == nameof(Account))
                            accounts.Add(gid);
                    }
                    else if (parent is nameof(Account) or nameof(Category))
                    {
                        hidden.Add(gid);
                        fields[column] = JsonSerializer.SerializeToElement(
                            parent == nameof(Account) ? HouseholdSchema.PrivateAccount : HouseholdSchema.PrivateCategory);
                    }
                }

                // The amount on a private end is in that account's currency: the partner gets the shared end's amount for both
                if (meta.TableName == nameof(Transfer))
                {
                    if (IsPrivate(fields, nameof(Transfer.SourceAccountId)))
                        fields[nameof(Transfer.AmountCents)] = fields[nameof(Transfer.DestinationAmountCents)];
                    else if (IsPrivate(fields, nameof(Transfer.DestinationAccountId)))
                        fields[nameof(Transfer.DestinationAmountCents)] = fields[nameof(Transfer.AmountCents)];
                }

                db.InsertOrReplace(new HouseholdSent
                {
                    GlobalId = meta.GlobalId, Accounts = string.Join(' ', accounts), Hidden = string.Join(' ', hidden)
                });
                return new SyncChange(meta.TableName, meta.GlobalId, meta.Clock, meta.DeviceId, false, fields);
            }

            private static bool IsPrivate(Dictionary<string, JsonElement> fields, string column) =>
                fields[column].ValueKind == JsonValueKind.String && fields[column].GetString() == HouseholdSchema.PrivateAccount;

            private Dictionary<string, JsonElement> SharedFields(string table, int localId)
            {
                var all = ToWire(table, RawFields(table, localId)!);
                var fields = HouseholdSchema.Shared[table].Where(all.ContainsKey).ToDictionary(c => c, c => all[c]);
                if (table == nameof(Account) && (fields[nameof(Account.CurrencyCode)] is var code)
                    && (code.ValueKind == JsonValueKind.Null || code.GetString()!.Length == 0))
                    fields[nameof(Account.CurrencyCode)] = JsonSerializer.SerializeToElement(household!.BaseCurrency);
                return fields;
            }

            /// <summary>What to tell the partner about a row they have that is not shared (any more); null = nothing, they keep it as it is.</summary>
            private SyncChange? Retraction(SyncMeta meta, HouseholdSent known, HashSet<string> shared, Dictionary<string, SyncMeta> metas)
            {
                // Told already: said again only while it is about the same change (the file may not have been written)
                if (known.Removed && known.RemovedClock != meta.Clock)
                    return null;

                var delete = new SyncChange(meta.TableName, meta.GlobalId, meta.Clock, meta.DeviceId, true, null);
                switch (meta.TableName)
                {
                    case nameof(Account) or nameof(Category):
                        if (meta.Deleted)
                            return known.Removed || WasShared(meta) ? delete : null;
                        var fields = SharedFields(meta.TableName, meta.LocalId);
                        fields[nameof(Account.IsShared)] = JsonSerializer.SerializeToElement(0);
                        return new SyncChange(meta.TableName, meta.GlobalId, meta.Clock, meta.DeviceId, false, fields);

                    case nameof(Transaction) or nameof(Transfer):
                        // Deleted, or moved away from an account that is still shared (or was when it was deleted)
                        return known.Removed || Ids(known.Accounts).Any(a => shared.Contains(a)
                            || (metas.GetValueOrDefault(a) is { Deleted: true } account && WasShared(account)))
                            ? delete
                            : null;

                    default:
                        return meta.Deleted ? delete : null; // a payee no shared entry uses any more stays with the partner
                }
            }

            /// <summary>A deleted account or category was shared when it was deleted (its kept values say).</summary>
            private static bool WasShared(SyncMeta deleted)
            {
                if (deleted.Payload == null)
                    return false;
                var kept = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(deleted.Payload)!;
                bool Is(string column) => kept.TryGetValue(column, out var v) && v.ValueKind == JsonValueKind.Number && v.GetInt64() != 0;
                return Is(nameof(Account.IsShared)) && !Is(nameof(Account.IsDebt));
            }
        }
    }
}
