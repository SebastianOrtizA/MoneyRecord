using SQLite;

namespace MoneyRecord.Models
{
    /// <summary>
    /// One synced row's sync data (Stage 26): the global id other devices know it by, and when and where it last changed. Kept in
    /// this side table so the data tables stay as they are. Empty while sync is off.
    /// </summary>
    public class SyncMeta
    {
        [PrimaryKey]
        public string GlobalId { get; set; } = string.Empty;

        [Indexed(Name = "IX_SyncMeta_Row", Order = 1)]
        public string TableName { get; set; } = string.Empty;

        /// <summary>The row's ID in its table (0 = a delete of a row this device never had).</summary>
        [Indexed(Name = "IX_SyncMeta_Row", Order = 2)]
        public int LocalId { get; set; }

        /// <summary>Hybrid logical clock of the last change (milliseconds since 1970 shifted by 16 bits, plus a counter).</summary>
        public long Clock { get; set; }

        public string DeviceId { get; set; } = string.Empty;

        public bool Deleted { get; set; }

        /// <summary>Changed here and not sent to the other devices yet.</summary>
        [Indexed(Name = "IX_SyncMeta_Dirty")]
        public bool Dirty { get; set; }

        /// <summary>The last values of a deleted row as JSON (column name to value, foreign keys still local IDs), so a delete that turns out wrong can be undone.</summary>
        public string? Payload { get; set; }

        /// <summary>Changed since it was last looked at for the household channel (a second "to send" mark, see <see cref="HouseholdSent"/>).</summary>
        public bool HouseholdDirty { get; set; }
    }

    /// <summary>
    /// What the household channel has sent to the partner (Stage 26.5): a row that leaves what is shared goes out as a delete (or, for an
    /// account or category, as "no longer shared") only because it is known here that the partner has it.
    /// </summary>
    public class HouseholdSent
    {
        [PrimaryKey]
        public string GlobalId { get; set; } = string.Empty;

        /// <summary>The shared accounts a transaction or transfer was sent with, as global ids separated by spaces.</summary>
        public string Accounts { get; set; } = string.Empty;

        /// <summary>The private accounts and categories that were sent as "Private", as global ids separated by spaces.</summary>
        public string Hidden { get; set; } = string.Empty;

        /// <summary>The partner was told that it is gone or no longer shared.</summary>
        public bool Removed { get; set; }

        /// <summary>The row's clock when <see cref="Removed"/> was set: the same clock means that message may have to be written again.</summary>
        public long RemovedClock { get; set; }
    }

    /// <summary>What the triggers saw change since the last <c>SyncStateService.MaterializeAsync</c>.</summary>
    public class SyncDirty
    {
        [PrimaryKey, AutoIncrement]
        public int Id { get; set; }

        public string TableName { get; set; } = string.Empty;

        public int LocalId { get; set; }

        public bool Deleted { get; set; }

        /// <summary>When the write happened (milliseconds since 1970 by this device's clock): the change's clock is taken from here, not from when it is collected, so a late sync does not make an old edit look new.</summary>
        public long At { get; set; }

        /// <summary>For a delete: the row as it was, as JSON.</summary>
        public string? Payload { get; set; }
    }

    /// <summary>The last change file of another device that was applied here.</summary>
    public class SyncPeerState
    {
        [PrimaryKey]
        public string DeviceId { get; set; } = string.Empty;

        public long LastSeq { get; set; }

        /// <summary>The base file (a full state, see compaction) of this device that was applied; its older files are no longer needed. 0 = none.</summary>
        public long BaseSeq { get; set; }
    }

    /// <summary>The single row (Id 1) with this database's sync settings.</summary>
    public class SyncState
    {
        [PrimaryKey]
        public int Id { get; set; } = 1;

        public bool Enabled { get; set; }

        /// <summary>Set while the sync engine writes other devices' changes, so the triggers don't count them as local edits.</summary>
        public bool Applying { get; set; }

        /// <summary>Random per database, new after a restore, so two devices never share one.</summary>
        public string DeviceId { get; set; } = string.Empty;

        public long LastClock { get; set; }

        /// <summary>Hash of the trigger SQL installed, to reinstall them when a column is added.</summary>
        public string TriggerHash { get; set; } = string.Empty;
    }
}
