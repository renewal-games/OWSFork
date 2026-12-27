using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Linq;
using System.Threading.Tasks;
using Dapper;
using OWSData.Models.StoredProcs;
using OWSData.SQL;

namespace OWSData.Repositories.Implementations.Postgres
{
    /// <summary>The one whole-bag write, shared by the character saves and the shop economy.</summary>
    internal static class InventoryItemsWriter
    {
        /// <summary>
        /// Makes the items of one CharInventory row equal to <paramref name="items"/>, writing only the slots that
        /// differ. An empty list empties the bag, so callers decide beforehand what a missing one means. Call it with
        /// the Characters row locked by <paramref name="tx"/>. A slot listed twice throws a unique violation.
        /// </summary>
        public static Task ReplaceItems(DbConnection conn, DbTransaction tx, Guid customerGUID, int charInventoryID,
            IEnumerable<UpdateCharacterInventory> items)
        {
            List<UpdateCharacterInventory> bag = items.ToList();

            return conn.ExecuteAsync(PostgresQueries.ReplaceInventoryItems,
                new
                {
                    CustomerGUID = customerGUID,
                    CharInventoryID = charInventoryID,
                    InSlotNumbers = bag.Select(i => i.InSlotNumber).ToArray(),
                    ItemIDTags = bag.Select(i => i.ItemIDTag).ToArray(),
                    Quantities = bag.Select(i => i.Quantity).ToArray(),
                    CustomDatas = bag.Select(i => i.CustomData).ToArray(),
                    InstanceIds = bag.Select(i => i.ParsedInstanceId).ToArray()
                },
                transaction: tx, commandType: CommandType.Text);
        }
    }
}
