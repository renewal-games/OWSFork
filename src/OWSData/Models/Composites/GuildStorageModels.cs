using System;
using System.Collections.Generic;

namespace OWSData.Models.Composites
{
    /// <summary>
    /// The character a guild storage call acts for, as the authenticated session resolved it: the session's user and the
    /// CharacterID of its selected character (GetUserSession matches the name exactly and the user). Never built from a
    /// name in the request.
    /// </summary>
    public sealed class GuildStorageCaller
    {
        public Guid CustomerGUID { get; set; }
        public Guid UserGUID { get; set; }
        public int CharacterID { get; set; }
    }

    /// <summary>One stack the caller asks to move. A stack is identified by ItemIDTag and CustomData together.</summary>
    public class GuildStorageTransferItem
    {
        public string ItemIDTag { get; set; }
        public int Quantity { get; set; }

        /// <summary>"" and null both mean "no custom data".</summary>
        public string CustomData { get; set; }
    }

    /// <summary>What guild storage holds of one ItemIDTag + CustomData, summed over its stored stacks.</summary>
    public class GuildStorageEntry
    {
        public string ItemIDTag { get; set; }
        public int Quantity { get; set; }
        public string CustomData { get; set; }
    }

    public class GuildStorageMember
    {
        public int CharacterID { get; set; }
        public string CharName { get; set; }
        public int GuildRank { get; set; }
    }

    /// <summary>A guild's storage and members as one transaction read them.</summary>
    public class GuildStorageSnapshot
    {
        public Guid GuildGuid { get; set; }

        /// <summary>Guild.StorageVersion: one more with every transfer, so a later snapshot always has a larger one.</summary>
        public long StorageVersion { get; set; }

        public List<GuildStorageEntry> StoredItems { get; set; } = new List<GuildStorageEntry>();

        /// <summary>The guild's members as the database lists them; the only recipients of a storage update.</summary>
        public List<GuildStorageMember> Members { get; set; } = new List<GuildStorageMember>();
    }

    public class GuildStorageTransferResult
    {
        public bool Success { get; set; }

        /// <summary>
        /// "" on success. Otherwise nothing was written:
        /// "bad_request" (empty list, quantity &lt;= 0, missing item ID, totals past int range, empty TransferID),
        /// "not_owner" (the character does not exist or is not the session user's),
        /// "transfer_id_reused" (this account already committed a different transfer, or one for another of its characters,
        /// under that TransferID),
        /// "in_world" (a zone server may hold the character: its owner is live or handing over, it is on a map
        /// instance, or it sent a position in the last minute),
        /// "first_login_pending" (the character was created but has not finished its first login, which replaces its bag),
        /// "not_member" (the character is not in the named guild),
        /// "no_inventory" (the character has no bag row),
        /// "multiple_inventories" (the character has more than one CharInventory row, which the bag saves refuse too),
        /// "insufficient_items" (deposit: the bag holds less than asked),
        /// "item_locked" (deposit: the player locked those items),
        /// "insufficient_storage" (withdraw: guild storage holds less than asked),
        /// "inventory_full" (withdraw: not enough empty slots among the BagLayout.BagSlots bag slots for the withdrawn stacks
        /// plus one per equipped item, which the zone server may have to move into the bag),
        /// "bag_displaced" (withdraw: the bag has rows outside its slots and the equipment slots that the zone server has yet
        /// to move into it),
        /// "storage_full" (deposit: the stored total of the stack would pass int range).
        /// </summary>
        public string ReasonCode { get; set; } = "";

        /// <summary>
        /// True when this TransferID had already committed with the same request: nothing moved this time, no version
        /// changed, and <see cref="Snapshot"/> is null (the original commit already published its update).
        /// </summary>
        public bool Replayed { get; set; }

        /// <summary>The guild's storage and members after the transfer, read in its transaction. Null for a replay.</summary>
        public GuildStorageSnapshot Snapshot { get; set; }

        /// <summary>The character's Characters.EconomyRevision after the transfer bumped it (for a replay, as it committed).</summary>
        public long NewEconomyRevision { get; set; }
    }
}
