using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Dapper;
using Microsoft.Extensions.Options;
using Npgsql;
using OWSData.Models.Composites;
using OWSData.Repositories.Interfaces;
using OWSData.SQL;
using OWSShared.Options;

namespace OWSData.Repositories.Implementations.Postgres
{
    /// <summary>
    /// Guild storage as a transfer the server owns (code issue #188). The caller names only what to move; the
    /// character, its membership, the bag it comes from or goes to, and the stored balance are all read and changed
    /// here, under the same locks, in one transaction. A transfer is only for a character no zone server holds (the bag a
    /// zone server holds in memory would overwrite it), and it fences off any older copy by revoking its owner token. Each
    /// transfer carries a TransferID, and its receipt commits with it, so a retry never moves the items twice.
    /// </summary>
    public class GuildStorageRepository : IGuildStorageRepository
    {
        // The game caps a bag stack at the item's MaxStacks, which is a uint16.
        private const int MaxBagStack = ushort.MaxValue;

        // Same row the inventory saves and shop transactions lock (UpdateCharacterInventory, PlayerShopsRepository), so a
        // transfer serializes with every other write to this bag. The character is the session's own: its ID, and the
        // user the session belongs to. Never a name, which can differ from another account's only in case or spaces.
        private const string LockCharacter = @"SELECT CharacterID
                FROM Characters
                WHERE CustomerGUID = @CustomerGUID AND CharacterID = @CharacterID AND UserGUID = @UserGUID
                FOR UPDATE";

        // The guild row lock serializes storage writes from different members; the membership row is held shared so a
        // concurrent kick or leave waits for the transfer instead of racing it.
        private const string LockMembership = @"SELECT G.GuildID
                FROM GuildMember GM
                INNER JOIN Guild G ON G.CustomerGUID = GM.CustomerGUID AND G.GuildID = GM.GuildID
                WHERE GM.CustomerGUID = @CustomerGUID AND GM.CharacterID = @CharacterID AND G.GuildGuid = @GuildGuid
                FOR UPDATE OF G FOR SHARE OF GM";

        // The caller's own guild for a snapshot. FOR SHARE waits for a transfer holding the guild row, so the storage,
        // version and members read after it all belong to one committed state. The membership row is locked too: after a
        // wait Postgres re-checks only the rows it locks, so a membership removed meanwhile would otherwise still pass and
        // hand the guild's newer storage to someone who is no longer in it. Held, a removal waits for the snapshot. The
        // guild comes first, as in LockMembership.
        private const string ShareOwnGuild = @"SELECT G.GuildID, G.GuildGuid, G.StorageVersion
                FROM Characters C
                INNER JOIN GuildMember GM ON GM.CustomerGUID = C.CustomerGUID AND GM.CharacterID = C.CharacterID
                INNER JOIN Guild G ON G.CustomerGUID = GM.CustomerGUID AND G.GuildID = GM.GuildID
                WHERE C.CustomerGUID = @CustomerGUID AND C.CharacterID = @CharacterID AND C.UserGUID = @UserGUID
                FOR SHARE OF G, GM";

        // What the game saves about a character as one JSON object; creation writes it in the transaction that adds the bag.
        private const string GetPersistentData = @"SELECT FieldValue
                FROM CustomCharacterData
                WHERE CustomerGUID = @CustomerGUID AND CharacterID = @CharacterID AND CustomFieldName = 'CharacterPersistentData'";

        // The bag is slots 0 to BagLayout.BagSlots - 1, as the zone server lays it out; rows outside it (equipped items
        // at BagLayout.EquipmentSlotBase and up) are never taken or filled here. CharInventory.InventorySize is not read:
        // character creation seeds it with a legacy 16 that the zone server ignores. Every row is read: the bag loads the
        // items of all of a character's CharInventory rows, so with more than one a free slot in the first row may be
        // taken in another, and the transfer is refused as the whole-bag saves refuse it.
        private const string GetInventory = @"SELECT CharInventoryID, @BagSlots AS InventorySize
                FROM CharInventory
                WHERE CustomerGUID = @CustomerGUID AND CharacterID = @CharacterID
                ORDER BY CharInventoryID";

        private const string GetBagStacks = @"SELECT InSlotNumber, Quantity, InstanceId, CustomData
                FROM CharInventoryItems
                WHERE CustomerGUID = @CustomerGUID AND CharInventoryID = @CharInventoryID
                  AND InSlotNumber >= 0 AND InSlotNumber < @InventorySize
                  AND ItemIDTag = @ItemIDTag AND COALESCE(CustomData, '') = @CustomData AND Quantity > 0
                ORDER BY InSlotNumber";

        private const string DeleteBagSlot = @"DELETE FROM CharInventoryItems
                WHERE CustomerGUID = @CustomerGUID AND CharInventoryID = @CharInventoryID AND InSlotNumber = @InSlotNumber";

        private const string DebitBagSlot = @"UPDATE CharInventoryItems
                SET Quantity = Quantity - @Take
                WHERE CustomerGUID = @CustomerGUID AND CharInventoryID = @CharInventoryID AND InSlotNumber = @InSlotNumber";

        // The lowest empty bag slots, at most @Needed of them.
        private const string FreeSlots = @"SELECT s
                FROM generate_series(0, @InventorySize - 1) AS s
                WHERE NOT EXISTS (SELECT 1 FROM CharInventoryItems
                        WHERE CustomerGUID = @CustomerGUID AND CharInventoryID = @CharInventoryID AND InSlotNumber = s)
                ORDER BY s
                LIMIT @Needed";

        // One new stack in an empty slot. The whole-bag writes go through InventoryItemsWriter, which would need every row.
        private const string InsertBagRow = @"INSERT INTO CharInventoryItems
                (CustomerGUID, CharInventoryID, ItemIDTag, Quantity, InSlotNumber, CustomData, InstanceId)
                VALUES (@CustomerGUID, @CharInventoryID, @ItemIDTag, @Quantity, @InSlotNumber, @CustomData, @InstanceId)";

        private const string GetStoredRows = @"SELECT GuildStorageID, Quantity, InstanceId, SourceStackQuantity
                FROM GuildStorage
                WHERE CustomerGUID = @CustomerGUID AND GuildID = @GuildID AND ItemIDTag = @ItemIDTag
                  AND md5(CustomData) = md5(@CustomData) AND CustomData = @CustomData
                ORDER BY GuildStorageID";

        private const string InsertStoredRow = @"INSERT INTO GuildStorage
                (CustomerGUID, GuildID, ItemIDTag, Quantity, CustomData, InstanceId, SourceStackQuantity)
                VALUES (@CustomerGUID, @GuildID, @ItemIDTag, @Quantity, @CustomData, @InstanceId, @SourceStackQuantity)";

        private const string SetStoredQuantity = @"UPDATE GuildStorage SET Quantity = @Quantity
                WHERE CustomerGUID = @CustomerGUID AND GuildStorageID = @GuildStorageID";

        private const string DeleteStoredRow = @"DELETE FROM GuildStorage
                WHERE CustomerGUID = @CustomerGUID AND GuildStorageID = @GuildStorageID";

        // The character's committed transfers; CharacterRestoreRepository refuses a backup with fewer.
        private const string BumpTransferSeq = @"UPDATE Characters SET GuildStorageTransferSeq = GuildStorageTransferSeq + 1
                WHERE CustomerGUID = @CustomerGUID AND CharacterID = @CharacterID";

        private const string BumpStorageVersion = @"UPDATE Guild SET StorageVersion = StorageVersion + 1
                WHERE CustomerGUID = @CustomerGUID AND GuildID = @GuildID
                RETURNING StorageVersion";

        // A deposit keeps each stack's total within int range, so the sum fits.
        private const string GetStorageByGuildID = @"SELECT ItemIDTag, CustomData, SUM(Quantity)::INT AS Quantity
                FROM GuildStorage
                WHERE CustomerGUID = @CustomerGUID AND GuildID = @GuildID
                GROUP BY ItemIDTag, CustomData
                ORDER BY ItemIDTag, CustomData";

        private const string GetMembers = @"SELECT C.CharacterID, C.CharName, GM.GuildRank
                FROM GuildMember GM
                INNER JOIN Characters C ON C.CustomerGUID = GM.CustomerGUID AND C.CharacterID = GM.CharacterID
                WHERE GM.CustomerGUID = @CustomerGUID AND GM.GuildID = @GuildID
                ORDER BY C.CharName";

        // The rows outside the bag, by what the zone server does with them on load. What finds no free bag slot then is
        // lost with the next bag save.
        // Displaced: neither a bag slot nor an equipment slot, so it always moves into free bag slots (more than one when
        // its quantity passes the item's MaxStacks, which only the game knows).
        // Equipped: in an equipment slot. It stays there unless its item no longer fits that slot (the item's equipment
        // type changed, for example); then it moves into the bag too. Only the game knows the types, so any of them may.
        // The row is one stack the game made, so it needs at most one slot.
        private const string GetRowsOutsideBag = @"SELECT
                    COUNT(*) FILTER (WHERE InSlotNumber < @EquipmentSlotBase OR InSlotNumber >= @EquipmentSlotEnd)::INT AS Displaced,
                    COUNT(*) FILTER (WHERE InSlotNumber >= @EquipmentSlotBase AND InSlotNumber < @EquipmentSlotEnd)::INT AS Equipped
                FROM CharInventoryItems
                WHERE CustomerGUID = @CustomerGUID AND CharInventoryID = @CharInventoryID AND Quantity > 0
                  AND (InSlotNumber < 0 OR InSlotNumber >= @InventorySize)";

        // A committed transfer's receipt, keyed by the caller's account and the TransferID it chose, with the character
        // it moved items for. Keyed by account, not character: a session can select another character between a transfer
        // and its retry, and the retry must still find the receipt. A retry for the same character waits for the attempt
        // it repeats on the character row lock and then sees its receipt; one racing it for another character of the
        // account runs into the primary key (ReceiptKey) when it writes its own.
        private const string GetReceipt = @"SELECT CharacterID, RequestDigest, EconomyRevision
                FROM GuildStorageTransferReceipts
                WHERE CustomerGUID = @CustomerGUID AND UserGUID = @UserGUID AND TransferID = @TransferID";

        private const string ReceiptKey = "pk_guildstoragetransferreceipts";

        private const string InsertReceipt = @"INSERT INTO GuildStorageTransferReceipts
                (CustomerGUID, UserGUID, TransferID, CharacterID, RequestDigest, GuildID, StorageVersion, EconomyRevision)
                VALUES (@CustomerGUID, @UserGUID, @TransferID, @CharacterID, @RequestDigest, @GuildID, @StorageVersion, @EconomyRevision)";

        // Receipts outlive any retry by far; older ones of this account are dropped as it makes new transfers.
        private const string PruneReceipts = @"DELETE FROM GuildStorageTransferReceipts
                WHERE CustomerGUID = @CustomerGUID AND UserGUID = @UserGUID
                  AND CreatedAt < NOW() - make_interval(days => @ReceiptDays)";

        /// <summary>How long a transfer's receipt is kept, so how long a retry of it is recognised.</summary>
        public const int ReceiptRetentionDays = 7;

        private readonly IOptions<StorageOptions> _storageOptions;

        public GuildStorageRepository(IOptions<StorageOptions> storageOptions)
        {
            _storageOptions = storageOptions;
        }

        private DbConnection CreateConnection() =>
            new NpgsqlConnection(PostgresConnectionString.WithPoolDefaults(_storageOptions.Value.OWSDBConnectionString));

        private sealed class InventoryRow
        {
            public int CharInventoryID { get; set; }
            public int InventorySize { get; set; }
        }

        private sealed class SlotRow
        {
            public int InSlotNumber { get; set; }
            public int Quantity { get; set; }
            public Guid? InstanceId { get; set; }
            public string CustomData { get; set; }
        }

        private sealed class OutsideBagRow
        {
            public int Displaced { get; set; }
            public int Equipped { get; set; }
        }

        private sealed class StoredRow
        {
            public long GuildStorageID { get; set; }
            public int Quantity { get; set; }
            public Guid? InstanceId { get; set; }
            public int SourceStackQuantity { get; set; }
        }

        private sealed class GuildRow
        {
            public int GuildID { get; set; }
            public Guid GuildGuid { get; set; }
            public long StorageVersion { get; set; }
        }

        private sealed class ReceiptRow
        {
            public int CharacterID { get; set; }
            public string RequestDigest { get; set; }
            public long EconomyRevision { get; set; }
        }

        public async Task<GuildStorageSnapshot> GetSnapshotForCharacter(GuildStorageCaller caller)
        {
            if (caller == null || caller.CharacterID <= 0 || caller.UserGUID == Guid.Empty)
            {
                return null;
            }

            await using DbConnection conn = CreateConnection();
            await conn.OpenAsync();
            await using DbTransaction tx = await conn.BeginTransactionAsync();
            GuildRow guild = await conn.QuerySingleOrDefaultAsync<GuildRow>(ShareOwnGuild,
                new { caller.CustomerGUID, caller.CharacterID, caller.UserGUID },
                transaction: tx, commandType: CommandType.Text);
            if (guild == null)
            {
                await tx.RollbackAsync();
                return null;
            }

            GuildStorageSnapshot snapshot = await ReadSnapshot(conn, tx, caller.CustomerGUID, guild.GuildID, guild.GuildGuid, guild.StorageVersion);
            await tx.CommitAsync();
            return snapshot;
        }

        public async Task<GuildStorageTransferResult> Transfer(GuildStorageCaller caller, Guid transferID, Guid guildGuid, bool deposit,
            IReadOnlyList<GuildStorageTransferItem> items)
        {
            List<GuildStorageTransferItem> stacks = Normalize(items);
            if (stacks == null || caller == null || caller.CharacterID <= 0 || caller.UserGUID == Guid.Empty || transferID == Guid.Empty)
            {
                return Fail("bad_request");
            }

            Guid customerGUID = caller.CustomerGUID;
            string digest = RequestDigest(guildGuid, deposit, stacks);
            await using DbConnection conn = CreateConnection();
            await conn.OpenAsync();
            await using DbTransaction tx = await conn.BeginTransactionAsync();
            try
            {
                int? characterID = await conn.QuerySingleOrDefaultAsync<int?>(LockCharacter,
                    new { CustomerGUID = customerGUID, caller.CharacterID, caller.UserGUID },
                    transaction: tx, commandType: CommandType.Text);
                if (characterID == null)
                {
                    await tx.RollbackAsync();
                    return Fail("not_owner");
                }

                var characterArgs = new { CustomerGUID = customerGUID, CharacterID = characterID.Value };

                // A retry of a transfer that already committed (its response was lost, or its deadline passed) gets that
                // outcome back and moves nothing. The same TransferID for a different transfer, or for another character of
                // the account (the session switched characters before retrying), is refused.
                ReceiptRow receipt = await conn.QuerySingleOrDefaultAsync<ReceiptRow>(GetReceipt,
                    new { CustomerGUID = customerGUID, caller.UserGUID, TransferID = transferID },
                    transaction: tx, commandType: CommandType.Text);
                if (receipt != null)
                {
                    await tx.RollbackAsync();
                    return receipt.CharacterID == characterID.Value && receipt.RequestDigest == digest
                        ? new GuildStorageTransferResult { Success = true, Replayed = true, NewEconomyRevision = receipt.EconomyRevision }
                        : Fail("transfer_id_reused");
                }

                // A zone server holding this character has its bag in memory and saves it whole, so a transfer then would
                // be undone by its next save, or by a shop write built from that bag. Storage is for a character no zone
                // server holds; one that may still hold an older copy is fenced off below. The owner row stays locked
                // from this check to the commit: CheckOwners renews a lease without the character row lock, and a
                // renewal landing after an expired lease was read would let that zone server trade or drop from its
                // in-memory bag while this transfer changes the persisted one. Held, the renewal waits for the fence and
                // then finds its token replaced.
                await conn.ExecuteAsync(CharacterOwnersRepository.LockOwnerSql, characterArgs,
                    transaction: tx, commandType: CommandType.Text);
                bool inWorld = await conn.ExecuteScalarAsync<bool>(CharacterOwnersRepository.HeldInWorldSql,
                    new { CustomerGUID = customerGUID, CharacterID = characterID.Value, LeaseSeconds = CharacterOwnersRepository.OwnershipLeaseSeconds },
                    transaction: tx, commandType: CommandType.Text);
                if (inWorld)
                {
                    await tx.RollbackAsync();
                    return Fail("in_world");
                }

                // The bag creation wrote is a placeholder: the first login builds a new bag and saves it over this one
                // without reading it. Items withdrawn before that would be lost, and deposited ones would be free.
                string persistentData = await conn.ExecuteScalarAsync<string>(GetPersistentData, characterArgs,
                    transaction: tx, commandType: CommandType.Text);
                if (IsAwaitingFirstLogin(persistentData))
                {
                    await tx.RollbackAsync();
                    return Fail("first_login_pending");
                }

                int? guildID = await conn.QuerySingleOrDefaultAsync<int?>(LockMembership,
                    new { CustomerGUID = customerGUID, CharacterID = characterID.Value, GuildGuid = guildGuid },
                    transaction: tx, commandType: CommandType.Text);
                if (guildID == null)
                {
                    await tx.RollbackAsync();
                    return Fail("not_member");
                }

                List<InventoryRow> bags = (await conn.QueryAsync<InventoryRow>(GetInventory,
                    new { CustomerGUID = customerGUID, CharacterID = characterID.Value, BagLayout.BagSlots },
                    transaction: tx, commandType: CommandType.Text)).AsList();
                if (bags.Count != 1)
                {
                    await tx.RollbackAsync();
                    return Fail(bags.Count == 0 ? "no_inventory" : "multiple_inventories");
                }
                InventoryRow bag = bags[0];

                // A withdrawal could take the slot a displaced row needs. The backend cannot tell how many slots that is,
                // so it waits until the zone server has loaded the bag and saved every row inside it. An equipped row may
                // need one too, so a withdrawal leaves one slot free for each. A deposit only frees slots.
                int reservedSlots = 0;
                if (!deposit)
                {
                    OutsideBagRow outside = await conn.QuerySingleAsync<OutsideBagRow>(GetRowsOutsideBag,
                        new
                        {
                            CustomerGUID = customerGUID,
                            bag.CharInventoryID,
                            bag.InventorySize,
                            BagLayout.EquipmentSlotBase,
                            EquipmentSlotEnd = BagLayout.EquipmentSlotBase + BagLayout.EquipmentSlots
                        },
                        transaction: tx, commandType: CommandType.Text);
                    if (outside.Displaced > 0)
                    {
                        await tx.RollbackAsync();
                        return Fail("bag_displaced");
                    }
                    reservedSlots = outside.Equipped;
                }

                foreach (GuildStorageTransferItem stack in stacks)
                {
                    string refusal = deposit
                        ? await Deposit(conn, tx, customerGUID, guildID.Value, bag, stack)
                        : await Withdraw(conn, tx, customerGUID, guildID.Value, bag, reservedSlots, stack);
                    if (refusal != null)
                    {
                        await tx.RollbackAsync();
                        return Fail(refusal);
                    }
                }

                // The bag changed outside any zone server. A copy loaded before this (a session that logged out but
                // whose token still writes, a zone server that stopped confirming) would save its older bag, wallet or shop
                // over it, whatever revision it had adopted since. Its owner token is replaced by one nobody holds, so
                // every write it sends is refused as stale_owner; the next claim loads this bag. The revision bump also
                // tells any revision-carrying save that the bag moved.
                await conn.ExecuteAsync(CharacterOwnersRepository.FenceOwnerSql,
                    new { CustomerGUID = customerGUID, CharacterID = characterID.Value, UnheldToken = Guid.NewGuid() },
                    transaction: tx, commandType: CommandType.Text);
                long newRevision = await conn.ExecuteScalarAsync<long>(PlayerShopQueries.BumpRevision,
                    characterArgs, transaction: tx, commandType: CommandType.Text);
                // A restore from a backup taken before this would undo the bag side only; it compares this count.
                await conn.ExecuteAsync(BumpTransferSeq, characterArgs, transaction: tx, commandType: CommandType.Text);

                long storageVersion = await conn.ExecuteScalarAsync<long>(BumpStorageVersion,
                    new { CustomerGUID = customerGUID, GuildID = guildID.Value },
                    transaction: tx, commandType: CommandType.Text);

                await conn.ExecuteAsync(PruneReceipts,
                    new { CustomerGUID = customerGUID, caller.UserGUID, ReceiptDays = ReceiptRetentionDays },
                    transaction: tx, commandType: CommandType.Text);
                await conn.ExecuteAsync(InsertReceipt,
                    new
                    {
                        CustomerGUID = customerGUID,
                        caller.UserGUID,
                        TransferID = transferID,
                        CharacterID = characterID.Value,
                        RequestDigest = digest,
                        GuildID = guildID.Value,
                        StorageVersion = storageVersion,
                        EconomyRevision = newRevision
                    },
                    transaction: tx, commandType: CommandType.Text);

                var result = new GuildStorageTransferResult
                {
                    Success = true,
                    NewEconomyRevision = newRevision,
                    Snapshot = await ReadSnapshot(conn, tx, customerGUID, guildID.Value, guildGuid, storageVersion)
                };

                await tx.CommitAsync();
                return result;
            }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation
                && string.Equals(ex.ConstraintName, ReceiptKey, StringComparison.OrdinalIgnoreCase))
            {
                // Another character of this account committed this TransferID after the receipt read above.
                await tx.RollbackAsync();
                return Fail("transfer_id_reused");
            }
            catch
            {
                try { await tx.RollbackAsync(); } catch { /* connection already gone */ }
                throw;
            }
        }

        /// <summary>
        /// Whether the character has yet to finish its first login. Creation sets bIsNewCharacter (CreateCharacterRequest) and
        /// the zone server clears it once it has built the character. Read as the zone server reads it: the key in any case,
        /// and missing or unreadable data is not a new character, so its stored bag is the one that loads.
        /// </summary>
        private static bool IsAwaitingFirstLogin(string persistentData)
        {
            if (string.IsNullOrWhiteSpace(persistentData))
            {
                return false;
            }

            try
            {
                using JsonDocument data = JsonDocument.Parse(persistentData);
                return data.RootElement.ValueKind == JsonValueKind.Object
                    && data.RootElement.EnumerateObject().Any(p => p.Value.ValueKind == JsonValueKind.True
                        && string.Equals(p.Name, "bIsNewCharacter", StringComparison.OrdinalIgnoreCase));
            }
            catch (JsonException)
            {
                return false;
            }
        }

        private static async Task<GuildStorageSnapshot> ReadSnapshot(DbConnection conn, DbTransaction tx, Guid customerGUID,
            int guildID, Guid guildGuid, long storageVersion)
        {
            var args = new { CustomerGUID = customerGUID, GuildID = guildID };
            return new GuildStorageSnapshot
            {
                GuildGuid = guildGuid,
                StorageVersion = storageVersion,
                StoredItems = (await conn.QueryAsync<GuildStorageEntry>(GetStorageByGuildID, args,
                    transaction: tx, commandType: CommandType.Text)).ToList(),
                Members = (await conn.QueryAsync<GuildStorageMember>(GetMembers, args,
                    transaction: tx, commandType: CommandType.Text)).ToList()
            };
        }

        // Bag -> storage. Takes from the matching bag stacks in slot order; refuses if the bag holds less than asked, or if
        // the player locked those stacks: the game never trades, sells or drops a locked item, and storage hands it to others.
        // Each bag stack taken becomes its own stored row: a whole stack keeps its InstanceId, a part split off one gets
        // none (the bag row keeps it). SourceStackQuantity records how large the bag stack was.
        private static async Task<string> Deposit(DbConnection conn, DbTransaction tx, Guid customerGUID, int guildID,
            InventoryRow bag, GuildStorageTransferItem stack)
        {
            int inventoryID = bag.CharInventoryID;
            List<SlotRow> slots = (await conn.QueryAsync<SlotRow>(GetBagStacks,
                new { CustomerGUID = customerGUID, CharInventoryID = inventoryID, bag.InventorySize, stack.ItemIDTag, stack.CustomData },
                transaction: tx, commandType: CommandType.Text)).ToList();

            if (slots.Sum(s => (long)s.Quantity) < stack.Quantity)
            {
                return "insufficient_items";
            }

            // The lock is part of the row's CustomData, and every row here has the CustomData asked for: all or none are locked.
            if (slots.Any(s => IsLocked(s.CustomData)))
            {
                return "item_locked";
            }

            List<StoredRow> stored = (await conn.QueryAsync<StoredRow>(GetStoredRows,
                new { CustomerGUID = customerGUID, GuildID = guildID, stack.ItemIDTag, stack.CustomData },
                transaction: tx, commandType: CommandType.Text)).ToList();
            if (stored.Sum(s => (long)s.Quantity) + stack.Quantity > int.MaxValue)
            {
                return "storage_full";
            }

            int remaining = stack.Quantity;
            foreach (SlotRow slot in slots)
            {
                if (remaining == 0)
                {
                    break;
                }

                int take = Math.Min(slot.Quantity, remaining);
                bool whole = take == slot.Quantity;
                await conn.ExecuteAsync(whole ? DeleteBagSlot : DebitBagSlot,
                    new { CustomerGUID = customerGUID, CharInventoryID = inventoryID, slot.InSlotNumber, Take = take },
                    transaction: tx, commandType: CommandType.Text);
                await conn.ExecuteAsync(InsertStoredRow,
                    new
                    {
                        CustomerGUID = customerGUID,
                        GuildID = guildID,
                        stack.ItemIDTag,
                        Quantity = take,
                        stack.CustomData,
                        InstanceId = whole ? slot.InstanceId : null,
                        SourceStackQuantity = slot.Quantity
                    },
                    transaction: tx, commandType: CommandType.Text);
                remaining -= take;
            }

            return null;
        }

        // The item state the game packed into CustomData (FInventorySlotPersistedData), read as the console reads it.
        private static bool IsLocked(string customData)
        {
            var item = new ConsoleItem { CustomData = customData };
            ConsoleQueriesRepository.DecodeItemState(item);
            return item.Locked;
        }

        // Storage -> bag. Refuses if storage holds less than asked or the bag lacks the empty slots, beyond reservedSlots
        // that must stay empty; the caller rolls back on any refusal, so a list that only partly fits moves nothing. Stored
        // rows are taken oldest first. A whole row with an InstanceId goes back into a slot of its own with that identity. Everything else of the stack is
        // unidentified and is packed into the lowest empty slots, none larger than the largest bag stack of this item
        // that storage holds a row from (SourceStackQuantity): the game made that stack, so it fits the item's MaxStacks.
        private static async Task<string> Withdraw(DbConnection conn, DbTransaction tx, Guid customerGUID, int guildID,
            InventoryRow bag, int reservedSlots, GuildStorageTransferItem stack)
        {
            List<StoredRow> stored = (await conn.QueryAsync<StoredRow>(GetStoredRows,
                new { CustomerGUID = customerGUID, GuildID = guildID, stack.ItemIDTag, stack.CustomData },
                transaction: tx, commandType: CommandType.Text)).ToList();
            if (stored.Sum(s => (long)s.Quantity) < stack.Quantity)
            {
                return "insufficient_storage";
            }

            int slotLimit = Math.Clamp(stored.Max(s => s.SourceStackQuantity), 1, MaxBagStack);

            var identified = new List<(int Quantity, Guid InstanceId)>();
            long unidentified = 0;
            int remaining = stack.Quantity;
            foreach (StoredRow row in stored)
            {
                if (remaining == 0)
                {
                    break;
                }

                int take = Math.Min(row.Quantity, remaining);
                bool whole = take == row.Quantity;
                await conn.ExecuteAsync(whole ? DeleteStoredRow : SetStoredQuantity,
                    new { CustomerGUID = customerGUID, row.GuildStorageID, Quantity = row.Quantity - take },
                    transaction: tx, commandType: CommandType.Text);

                if (whole && row.InstanceId.HasValue)
                {
                    identified.Add((take, row.InstanceId.Value));
                }
                else
                {
                    unidentified += take;
                }
                remaining -= take;
            }

            var newStacks = identified.Select(i => (i.Quantity, (Guid?)i.InstanceId)).ToList();
            for (long left = unidentified; left > 0; left -= slotLimit)
            {
                newStacks.Add(((int)Math.Min(left, slotLimit), null));
            }

            List<int> free = (await conn.QueryAsync<int>(FreeSlots,
                new { CustomerGUID = customerGUID, bag.CharInventoryID, bag.InventorySize, Needed = newStacks.Count + reservedSlots },
                transaction: tx, commandType: CommandType.Text)).ToList();
            if (free.Count < newStacks.Count + reservedSlots)
            {
                return "inventory_full";
            }

            for (int i = 0; i < newStacks.Count; i++)
            {
                await conn.ExecuteAsync(InsertBagRow,
                    new
                    {
                        CustomerGUID = customerGUID,
                        bag.CharInventoryID,
                        stack.ItemIDTag,
                        Quantity = newStacks[i].Item1,
                        InSlotNumber = free[i],
                        stack.CustomData,
                        InstanceId = newStacks[i].Item2
                    },
                    transaction: tx, commandType: CommandType.Text);
            }

            return null;
        }

        /// <summary>
        /// Validates the request and merges entries for the same stack, so a list naming one stack twice is checked
        /// against its total. Null when the request is malformed.
        /// </summary>
        private static List<GuildStorageTransferItem> Normalize(IReadOnlyList<GuildStorageTransferItem> items)
        {
            if (items == null || items.Count == 0)
            {
                return null;
            }

            var totals = new Dictionary<(string, string), long>();
            foreach (GuildStorageTransferItem item in items)
            {
                // ItemIDTag is VARCHAR(50) in both tables.
                if (item == null || item.Quantity <= 0 || string.IsNullOrWhiteSpace(item.ItemIDTag) || item.ItemIDTag.Length > 50)
                {
                    return null;
                }

                var key = (item.ItemIDTag, item.CustomData ?? "");
                totals[key] = totals.GetValueOrDefault(key) + item.Quantity;
                if (totals[key] > int.MaxValue)
                {
                    return null;
                }
            }

            return totals
                .OrderBy(t => t.Key.Item1, StringComparer.Ordinal)
                .ThenBy(t => t.Key.Item2, StringComparer.Ordinal)
                .Select(t => new GuildStorageTransferItem { ItemIDTag = t.Key.Item1, CustomData = t.Key.Item2, Quantity = (int)t.Value })
                .ToList();
        }

        /// <summary>
        /// What a transfer asked for, as its receipt records it: the guild, the direction and the normalized stacks. Each
        /// text field is length-prefixed, so no two different requests share a digest.
        /// </summary>
        private static string RequestDigest(Guid guildGuid, bool deposit, IEnumerable<GuildStorageTransferItem> stacks)
        {
            var text = new StringBuilder();
            text.Append(guildGuid.ToString("N")).Append(deposit ? "|deposit" : "|withdraw");
            foreach (GuildStorageTransferItem stack in stacks)
            {
                text.Append('|').Append(stack.ItemIDTag.Length).Append(':').Append(stack.ItemIDTag)
                    .Append('|').Append(stack.CustomData.Length).Append(':').Append(stack.CustomData)
                    .Append('|').Append(stack.Quantity);
            }
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
        }

        private static GuildStorageTransferResult Fail(string reasonCode) =>
            new GuildStorageTransferResult { Success = false, ReasonCode = reasonCode };
    }
}
