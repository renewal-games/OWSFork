using System;
using System.Threading.Tasks;
using Dapper;
using Npgsql;

namespace OWSTests.Database
{
    /// <summary>
    /// Seeds a ready (Status 2) map instance with a zone name. AddCharacterToMapInstanceByCharName refuses a destination
    /// instance that is missing, not starting or ready, or whose map has no zone name, so a test handoff needs one.
    /// </summary>
    internal static class LiveMapInstanceSeed
    {
        public const string ZoneName = "Destination";

        public static async Task SeedAsync(string connectionString, Guid customerGUID, int mapInstanceID)
        {
            await using var connection = new NpgsqlConnection(connectionString);
            int mapID = await connection.ExecuteScalarAsync<int>(@"INSERT INTO Maps (CustomerGUID, MapName, Width, Height, ZoneName)
                VALUES (@CustomerGUID, '/Game/Maps/Destination', 1, 1, @ZoneName) RETURNING MapID",
                new { CustomerGUID = customerGUID, ZoneName });
            await connection.ExecuteAsync(@"INSERT INTO MapInstances (CustomerGUID, MapInstanceID, WorldServerID, MapID, Port, Status, LastUpdateFromServer)
                VALUES (@CustomerGUID, @MapInstanceID, 7, @MapID, 7777, 2, NOW())",
                new { CustomerGUID = customerGUID, MapInstanceID = mapInstanceID, MapID = mapID });
        }
    }
}
