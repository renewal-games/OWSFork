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
        /// "bad_request" (empty list, quantity &lt;= 0, missing item ID, totals past int range),
        /// "not_owner" (the character does not exist or is not the session user's),
        /// "not_member" (the character is not in the named guild),
        /// "no_inventory" (the character has no bag row),
        /// "insufficient_items" (deposit: the bag holds less than asked),
        /// "insufficient_storage" (withdraw: guild storage holds less than asked),
        /// "inventory_full" (withdraw: not enough empty slots below CharInventory.InventorySize for the withdrawn stacks),
        /// "storage_full" (deposit: the stored total of the stack would pass int range).
        /// </summary>
        public string ReasonCode { get; set; } = "";

        /// <summary>The guild's storage and members after the transfer, read in its transaction.</summary>
        public GuildStorageSnapshot Snapshot { get; set; }

        /// <summary>The character's Characters.EconomyRevision after the transfer bumped it.</summary>
        public long NewEconomyRevision { get; set; }
    }
}
