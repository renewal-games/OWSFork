using Dapper;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Linq;
using Npgsql;
using System.Threading;
using System.Threading.Tasks;
using Dapper.Transaction;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OWSData.Models;
using OWSData.Models.Composites;
using OWSData.Models.StoredProcs;
using OWSData.Repositories.Interfaces;
using OWSData.Models.Tables;
using OWSData.SQL;
using OWSShared;
using OWSShared.Options;
using PartyServiceApp.Protos;
using GuildServiceApp.Protos;
using System.Text.Json;

namespace OWSData.Repositories.Implementations.Postgres
{
    public class CharactersRepository : ICharactersRepository
    {
        // Sent to the client in GuildError instead of the exception, so Npgsql/Postgres error text never reaches it.
        public const string LoadGuildFailedMessage = "Guild information could not be loaded. Please try again.";

        private readonly IOptions<StorageOptions> _storageOptions;
        private readonly ILogger<CharactersRepository> _logger;

        public CharactersRepository(IOptions<StorageOptions> storageOptions, ILogger<CharactersRepository> logger)
        {
            _storageOptions = storageOptions;
            _logger = logger;
        }

        private readonly AsyncLocal<ScopedDbConnection> _scopedConnection = new AsyncLocal<ScopedDbConnection>();

        // Debounce state for instance cleanup. Cleanup used to run inline (and awaited) on
        // every zone join, holding row locks on the critical path. It only needs to run
        // periodically, so we now trigger it at most once per interval per customer and do
        // not block the join on it. Shared across all (transient) repo instances.
        private static readonly ConcurrentDictionary<Guid, long> _lastInstanceCleanupTicks = new();

        private static int InstanceCleanupIntervalSeconds =>
            int.TryParse(Environment.GetEnvironmentVariable("OWS_INSTANCE_CLEANUP_INTERVAL_SECONDS"), out int value) && value > 0
                ? value
                : 60;

        private DbConnection CreateConnection()
        {
            return new NpgsqlConnection(PostgresConnectionString.WithPoolDefaults(_storageOptions.Value.OWSDBConnectionString));
        }

        // Runs CleanUpInstances off the request path: skips if it ran within the interval,
        // claims the slot atomically so concurrent joins don't double-fire, and runs the
        // cleanup without awaiting so the join isn't blocked. Best-effort — the Instance
        // Launcher health monitor independently reaps idle/stale zone servers as a backstop.
        private void TriggerInstanceCleanupIfDue(Guid customerGUID)
        {
            long nowTicks = DateTime.UtcNow.Ticks;
            long intervalTicks = TimeSpan.FromSeconds(InstanceCleanupIntervalSeconds).Ticks;
            long last = _lastInstanceCleanupTicks.GetOrAdd(customerGUID, 0);

            if (nowTicks - last < intervalTicks)
            {
                return;
            }

            // Only the caller that wins this CAS fires; a concurrent join that lost it skips.
            if (!_lastInstanceCleanupTicks.TryUpdate(customerGUID, nowTicks, last))
            {
                return;
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    await CleanUpInstances(customerGUID);
                }
                catch
                {
                    // Best-effort maintenance; deliberately swallowed so a cleanup failure
                    // never surfaces on a player's join. The health monitor is the backstop.
                }
            });
        }

        private DbConnection Connection => _scopedConnection.Value ??= new ScopedDbConnection(CreateConnection(), () => _scopedConnection.Value = null);

        private sealed class PartyStateRow
        {
            public string PartyGuid { get; set; }
            public bool RaidingParty { get; set; }
            public string PartyName { get; set; }
            public string PartyDescription { get; set; }
            public int ExpDistributionMode { get; set; }
            public int LootDistributionMode { get; set; }
            public string CharGuid { get; set; }
            public string CharName { get; set; }
            public bool PartyLeader { get; set; }
        }

        private static Guid? TryParseGuid(string value)
        {
            return Guid.TryParse(value, out Guid parsed) ? parsed : null;
        }

        private static PartyMemberInfo GetActorMember(PartyToSend partyRequest)
        {
            return partyRequest.PartyMembers.FirstOrDefault(member => member.PartyLeader)
                ?? partyRequest.PartyMembers.FirstOrDefault();
        }

        private static PartyToSend BuildPartyToSend(Guid customerGUID, PartyAction action, IEnumerable<PartyStateRow> rows)
        {
            PartyToSend party = new PartyToSend
            {
                CustomerGuid = customerGUID.ToString(),
                PartyAction = action,
                PartyInfo = new PartyInfo()
            };

            PartyStateRow firstRow = rows.FirstOrDefault();
            if (firstRow == null)
            {
                return party;
            }

            party.PartyInfo.PartyGuid = firstRow.PartyGuid;
            party.PartyInfo.RaidingParty = firstRow.RaidingParty;
            party.PartyInfo.PartyName = firstRow.PartyName ?? string.Empty;
            party.PartyInfo.PartyDescription = firstRow.PartyDescription ?? string.Empty;
            party.PartyInfo.ExpDistributionMode = firstRow.ExpDistributionMode;
            party.PartyInfo.LootDistributionMode = firstRow.LootDistributionMode;

            foreach (PartyStateRow row in rows)
            {
                party.PartyMembers.Add(new PartyMemberInfo
                {
                    CharGuid = row.CharGuid ?? string.Empty,
                    CharName = row.CharName ?? string.Empty,
                    PartyLeader = row.PartyLeader
                });
            }

            return party;
        }

        private static async Task<IEnumerable<PartyStateRow>> GetPartyState(DbConnection connection, IDbTransaction transaction, Guid customerGUID, Guid partyGuid)
        {
            return await connection.QueryAsync<PartyStateRow>(
                @"SELECT
                    p.PartyGuid::TEXT AS PartyGuid,
                    p.RaidingParty AS RaidingParty,
                    p.PartyName AS PartyName,
                    p.PartyDescription AS PartyDescription,
                    p.ExpDistributionMode AS ExpDistributionMode,
                    p.LootDistributionMode AS LootDistributionMode,
                    c.CharGuid::TEXT AS CharGuid,
                    c.CharName::TEXT AS CharName,
                    pm.PartyLeader AS PartyLeader
                FROM Party p
                INNER JOIN PartyMember pm ON pm.CustomerGUID = p.CustomerGUID AND pm.PartyID = p.PartyID
                INNER JOIN Characters c ON c.CustomerGUID = pm.CustomerGUID AND c.CharacterID = pm.CharacterID
                WHERE p.CustomerGUID = @CustomerGUID AND p.PartyGuid = @PartyGuid
                ORDER BY pm.PartyLeader DESC, c.CharName",
                new { CustomerGUID = customerGUID, PartyGuid = partyGuid },
                transaction);
        }

        private static async Task<int?> GetCharacterId(DbConnection connection, IDbTransaction transaction, Guid customerGUID, Guid? charGuid, string charName)
        {
            return await connection.QuerySingleOrDefaultAsync<int?>(
                @"SELECT CharacterID
                FROM Characters
                WHERE CustomerGUID = @CustomerGUID
                    AND (
                        (@CharGuid IS NOT NULL AND CharGuid = @CharGuid)
                        OR (@CharName IS NOT NULL AND CharName = @CharName)
                    )
                LIMIT 1",
                new { CustomerGUID = customerGUID, CharGuid = charGuid, CharName = charName },
                transaction);
        }

        // Lock before reading party state so the checks see the previous writer's commit at READ COMMITTED.
        private static async Task<int?> LockParty(DbConnection connection, IDbTransaction transaction, Guid customerGUID, Guid partyGuid)
        {
            return await connection.QuerySingleOrDefaultAsync<int?>(
                @"SELECT PartyID
                FROM Party
                WHERE CustomerGUID = @CustomerGUID AND PartyGuid = @PartyGuid
                FOR UPDATE",
                new { CustomerGUID = customerGUID, PartyGuid = partyGuid },
                transaction);
        }

        // excludePartyId lets a rename keep its own current name; PartyID is a positive serial, so the
        // default 0 excludes nothing.
        private static async Task<bool> IsPartyNameAvailable(DbConnection connection, IDbTransaction transaction, Guid customerGUID, string partyName, int excludePartyId = 0)
        {
            string normalizedPartyName = PartyNameGenerator.Normalize(partyName);
            if (!PartyNameGenerator.IsValid(normalizedPartyName))
            {
                return false;
            }

            int existingNameCount = await connection.QuerySingleAsync<int>(
                @"SELECT COUNT(*)
                FROM Party
                WHERE CustomerGUID = @CustomerGUID
                    AND LOWER(PartyName) = LOWER(@PartyName)
                    AND DisbandedAt IS NULL
                    AND PartyID <> @ExcludePartyID",
                new { CustomerGUID = customerGUID, PartyName = normalizedPartyName, ExcludePartyID = excludePartyId },
                transaction);

            return existingNameCount == 0;
        }

        private static async Task<string> GenerateAvailablePartyName(DbConnection connection, IDbTransaction transaction, Guid customerGUID)
        {
            for (int attempt = 0; attempt < 40; attempt++)
            {
                string candidate = PartyNameGenerator.CreateCandidate(attempt);
                if (await IsPartyNameAvailable(connection, transaction, customerGUID, candidate))
                {
                    return candidate;
                }
            }

            string fallback = PartyNameGenerator.CreateFallback();
            if (await IsPartyNameAvailable(connection, transaction, customerGUID, fallback))
            {
                return fallback;
            }

            throw new InvalidOperationException("Unable to generate a unique party name.");
        }

        public async Task AddCharacterToMapInstanceByCharName(Guid customerGUID, string characterName, int mapInstanceID)
        {
            using IDbConnection conn = CreateConnection();
            conn.Open();
            using IDbTransaction transaction = conn.BeginTransaction();
            try
            {
                var parameters = new DynamicParameters();
                parameters.Add("@CustomerGUID", customerGUID);
                parameters.Add("@CharName", characterName);
                parameters.Add("@MapInstanceID", mapInstanceID);

                var outputCharacter = await conn.QuerySingleOrDefaultAsync<int?>(LockCharacterIdByNameSql,
                    parameters,
                    transaction: transaction,
                    commandType: CommandType.Text);

                var outputZone = await conn.QuerySingleOrDefaultAsync<Maps>(GenericQueries.GetZoneName,
                    parameters,
                    transaction: transaction,
                    commandType: CommandType.Text);

                if (outputCharacter.HasValue)
                {
                    parameters.Add("@CharacterID", outputCharacter.Value);
                    parameters.Add("@ZoneName", outputZone?.ZoneName);

                    await conn.ExecuteAsync(GenericQueries.RemoveCharacterFromAllInstances,
                        parameters,
                        transaction: transaction,
                        commandType: CommandType.Text);

                    await conn.ExecuteAsync(GenericQueries.AddCharacterToInstance,
                        parameters,
                        transaction: transaction,
                        commandType: CommandType.Text);

                    await conn.ExecuteAsync(GenericQueries.UpdateCharacterZone,
                        parameters,
                        transaction: transaction,
                        commandType: CommandType.Text);
                }
                transaction.Commit();
            }
            catch
            {
                transaction.Rollback();
                throw new Exception("Database Exception in AddCharacterToMapInstanceByCharName!");
            }
        }

        public async Task ReleaseCharacterMapReservation(Guid customerGUID, string characterName, int mapInstanceID)
        {
            using IDbConnection conn = CreateConnection();
            conn.Open();
            using IDbTransaction transaction = conn.BeginTransaction();

            var parameters = new DynamicParameters();
            parameters.Add("@CustomerGUID", customerGUID);
            parameters.Add("@CharName", characterName);
            parameters.Add("@MapInstanceID", mapInstanceID);

            var outputCharacter = await conn.QuerySingleOrDefaultAsync<int?>(LockCharacterIdByNameSql,
                parameters,
                transaction: transaction,
                commandType: CommandType.Text);

            if (outputCharacter.HasValue)
            {
                parameters.Add("@CharacterID", outputCharacter.Value);

                await conn.ExecuteAsync(GenericQueries.RemoveCharacterFromInstance,
                    parameters,
                    transaction: transaction,
                    commandType: CommandType.Text);
            }
            transaction.Commit();
        }

        public async Task<bool> RemoveUnstartedMapInstance(Guid customerGUID, int mapInstanceID)
        {
            using IDbConnection conn = CreateConnection();
            conn.Open();
            using IDbTransaction transaction = conn.BeginTransaction();

            try
            {
                var parameters = new { CustomerGUID = customerGUID, MapInstanceID = mapInstanceID };

                //The lock JoinMapByCharName holds while it picks an instance and reserves a character on it, so no join
                //can reserve on this row between the delete and the reservation cleanup below.
                await conn.ExecuteAsync(PostgresQueries.AcquireMapAllocationLock,
                    parameters,
                    transaction: transaction,
                    commandType: CommandType.Text);

                bool removed = (await conn.QueryAsync<int>(PostgresQueries.RemoveUnstartedMapInstance,
                    parameters,
                    transaction: transaction,
                    commandType: CommandType.Text)).Any();

                if (removed)
                {
                    //Joiners already reserved on the row wait on a server that will never start; drop their rows too,
                    //or they would point at a deleted instance (there is no foreign key) and count toward occupancy.
                    await conn.ExecuteAsync(PostgresQueries.RemoveAllCharactersFromMapInstance,
                        parameters,
                        transaction: transaction,
                        commandType: CommandType.Text);
                }

                transaction.Commit();
                return removed;
            }
            catch
            {
                transaction.Rollback();
                throw;
            }
        }

        public async Task AddOrUpdateCustomCharacterData(Guid customerGUID, AddOrUpdateCustomCharacterData addOrUpdateCustomCharacterData)
        {
            using (Connection)
            {
                var parameters = new DynamicParameters();
                parameters.Add("@CustomerGUID", customerGUID);
                parameters.Add("@CharName", addOrUpdateCustomCharacterData.CharacterName);
                parameters.Add("@CustomFieldName", addOrUpdateCustomCharacterData.CustomFieldName);
                parameters.Add("@FieldValue", addOrUpdateCustomCharacterData.FieldValue);

                var outputCharacter = await Connection.QuerySingleOrDefaultAsync<Characters>(GenericQueries.GetCharacterIDByName,
                    parameters,
                    commandType: CommandType.Text);

                if (outputCharacter?.CharacterId > 0)
                {
                    parameters.Add("@CharacterID", outputCharacter.CharacterId);

                    await Connection.ExecuteAsync(PostgresQueries.AddOrUpdateCharacterCustomDataField,
                        parameters,
                        commandType: CommandType.Text);
                }
            }
        }

        public Task<string> AddOrUpdateOwnedCustomCharacterData(Guid customerGUID, AddOrUpdateCustomCharacterData addOrUpdateCustomCharacterData, Guid? ownerToken) =>
            WriteAsCharacterOwner(customerGUID, addOrUpdateCustomCharacterData.CharacterName, ownerToken, null, (conn, tx, characterID) =>
                conn.ExecuteAsync(PostgresQueries.AddOrUpdateCharacterCustomDataField,
                    new
                    {
                        CustomerGUID = customerGUID,
                        CharacterID = characterID,
                        addOrUpdateCustomCharacterData.CustomFieldName,
                        addOrUpdateCustomCharacterData.FieldValue
                    },
                    transaction: tx, commandType: CommandType.Text));

        public async Task<MapInstances> CheckMapInstanceStatus(Guid customerGUID, int mapInstanceID)
        {
            using (Connection)
            {
                var parameters = new DynamicParameters();
                parameters.Add("@CustomerGUID", customerGUID);
                parameters.Add("@MapInstanceID", mapInstanceID);

                var outputObject = await Connection.QuerySingleOrDefaultAsync<MapInstances>(GenericQueries.GetMapInstanceStatus,
                    parameters,
                    commandType: CommandType.Text);

                if (outputObject == null)
                {
                    return new MapInstances();
                }

                return outputObject;
            }
        }

        public async Task CleanUpInstances(Guid customerGUID)
        {
            using IDbConnection conn = CreateConnection();
            conn.Open();
            using IDbTransaction transaction = conn.BeginTransaction();
            try
            {
                var parameters = new DynamicParameters();
                parameters.Add("@CustomerGUID", customerGUID);
                parameters.Add("@CharacterMinutes", 1); // TODO Add Configuration Parameter
                parameters.Add("@MapMinutes", 2); // TODO Add Configuration Parameter

                await transaction.ExecuteAsync(PostgresQueries.RemoveCharactersFromAllInactiveInstances,
                    parameters,
                    commandType: CommandType.Text);

                var outputMapInstances = await transaction.QueryAsync<int>(PostgresQueries.GetAllInactiveMapInstances,
                    parameters,
                    commandType: CommandType.Text);

                if (outputMapInstances.Any())
                {
                    parameters.Add("@MapInstances", outputMapInstances);

                    // Detach characters from the reaped instances themselves. An earlier copy-paste re-ran
                    // the LastAccess-based delete here, which left CharOnMapInstance rows pointing at deleted
                    // MapInstances orphaned forever (no FK), permanently inflating HardPlayerCap occupancy.
                    // Must use the PostgresQueries "= ANY(@MapInstances)" variants: the GenericQueries
                    // "IN @MapInstances" form only works on providers where Dapper text-expands the list.
                    await transaction.ExecuteAsync(PostgresQueries.RemoveCharacterFromInstances,
                        parameters,
                        commandType: CommandType.Text);

                    await transaction.ExecuteAsync(PostgresQueries.RemoveMapInstances,
                        parameters,
                        commandType: CommandType.Text);

                }
                transaction.Commit();
            }
            catch (Exception ex)
            {
                transaction.Rollback();
                //Keep the provider error attached. Discarding it made a SQL syntax error, a deadlock and a
                //constraint violation all surface identically as a bare 500 with no detail, which is exactly
                //how the broken "IN @MapInstances" form above stayed hidden.
                throw new Exception("Database Exception in CleanUpInstances!", ex);
            }
        }

        public async Task<GetCharByCharName> GetCharByCharName(Guid customerGUID, string characterName)
        {
            IEnumerable<GetCharByCharName> outputCharacter;

            using (Connection)
            {
                var parameters = new DynamicParameters();
                parameters.Add("@CustomerGUID", customerGUID);
                parameters.Add("@CharName", characterName);

                outputCharacter = await Connection.QueryAsync<GetCharByCharName>(GenericQueries.GetCharByCharName,
                    parameters,
                    commandType: CommandType.Text);
            }

            return outputCharacter.FirstOrDefault();
        }

        public async Task<IEnumerable<CustomCharacterData>> GetCustomCharacterData(Guid customerGUID, string characterName)
        {
            IEnumerable<CustomCharacterData> outputCustomCharacterDataRows;

            using (Connection)
            {
                var parameters = new DynamicParameters();
                parameters.Add("@CustomerGUID", customerGUID);
                parameters.Add("@CharName", characterName);

                outputCustomCharacterDataRows = await Connection.QueryAsync<CustomCharacterData>(GenericQueries.GetCharacterCustomDataByName,
                    parameters,
                    commandType: CommandType.Text);
            }

            return outputCustomCharacterDataRows;
        }

        public async Task<JoinMapByCharName> JoinMapByCharName(Guid customerGUID, string characterName, string zoneName, int playerGroupType)
        {
            // Runs periodically off the request path instead of inline on every join.
            TriggerInstanceCleanupIfDue(customerGUID);

            using (DbConnection conn = CreateConnection())
            {
                await conn.OpenAsync();

                var parameters = new DynamicParameters();
                parameters.Add("@CustomerGUID", customerGUID);
                parameters.Add("@CharName", characterName);
                parameters.Add("@ZoneName", zoneName);
                parameters.Add("@PlayerGroupType", playerGroupType);

                Maps outputMap = await conn.QuerySingleOrDefaultAsync<Maps>(GenericQueries.GetMapByZoneName,
                    parameters,
                    commandType: CommandType.Text);

                if (outputMap == null)
                {
                    return new JoinMapByCharName()
                    {
                        Success = false,
                        ErrorMessage = $"Error finding Zone: {zoneName}",
                        ServerIP = "",
                        Port = 0,
                        WorldServerID = -1,
                        WorldServerIP = "",
                        WorldServerPort = 0,
                        MapInstanceID = 0,
                        MapNameToStart = "",
                        MapInstanceStatus = -1,
                        NeedToStartupMap = false,
                        EnableAutoLoopback = false,
                        NoPortForwarding = false
                    };
                }

                Characters outputCharacter = await conn.QuerySingleOrDefaultAsync<Characters>(GenericQueries.GetCharacterByName,
                    parameters,
                    commandType: CommandType.Text);

                if (outputCharacter == null)
                {
                    return new JoinMapByCharName()
                    {
                        Success = false,
                        ErrorMessage = $"Error finding Character: {characterName}",
                        ServerIP = "",
                        Port = 0,
                        WorldServerID = -1,
                        WorldServerIP = "",
                        WorldServerPort = 0,
                        MapInstanceID = 0,
                        MapNameToStart = "",
                        MapInstanceStatus = -1,
                        NeedToStartupMap = false,
                        EnableAutoLoopback = false,
                        NoPortForwarding = false
                    };
                }

                //Region is a property of the account. Characters carries UserGUID, so this is one extra
                //PK lookup rather than a join - GetCharacterByName is SELECT * and nothing else needs Users.
                //A character with no owner (legacy rows) and a user who never picked a server both fall back
                //to the default region, so existing players keep landing exactly where they always did.
                string serverRegion = ServerRegions.Default;
                bool accountIsNetworkTestUser = false;

                if (outputCharacter.UserGuid.HasValue)
                {
                    (string PreferredServerRegion, bool IsInternalNetworkTestUser) account = await conn.QuerySingleOrDefaultAsync<(string, bool)>(GenericQueries.GetJoinSettingsByUserGUID,
                        new { CustomerGUID = customerGUID, UserGUID = outputCharacter.UserGuid.Value },
                        commandType: CommandType.Text);

                    serverRegion = ServerRegions.Normalize(account.PreferredServerRegion);
                    accountIsNetworkTestUser = account.IsInternalNetworkTestUser;
                }

                //Bound before the group lookup, which filters on it. Left unbound, Npgsql passes "@CharacterID" through
                //and Postgres reads it as abs(CharacterID), so the lookup matched every member of every group of the type.
                parameters.Add("@CharacterID", outputCharacter.CharacterId);

                PlayerGroup outputPlayerGroup = new PlayerGroup();

                if (playerGroupType > 0)
                {
                    outputPlayerGroup = await conn.QuerySingleOrDefaultAsync<PlayerGroup>(GenericQueries.GetPlayerGroupIDByType,
                        parameters,
                        commandType: CommandType.Text);

                    //Refuse rather than fall back to group 0: the type comes from the client, and a type the
                    //character has no group of is not a request for a public instance.
                    if (outputPlayerGroup == null || outputPlayerGroup.PlayerGroupId < 1)
                    {
                        return new JoinMapByCharName()
                        {
                            Success = false,
                            ErrorMessage = $"Character {characterName} is not in a player group of type {playerGroupType}.",
                            ServerIP = "",
                            Port = 0,
                            WorldServerID = -1,
                            WorldServerIP = "",
                            WorldServerPort = 0,
                            MapInstanceID = 0,
                            MapNameToStart = "",
                            MapInstanceStatus = -1,
                            NeedToStartupMap = false,
                            EnableAutoLoopback = false,
                            NoPortForwarding = false
                        };
                    }
                }
                else
                {
                    outputPlayerGroup.PlayerGroupId = 0;
                }

                parameters.Add("@IsInternalNetworkTestUser", outputCharacter.IsInternalNetworkTestUser);
                parameters.Add("@HardPlayerCap", outputMap.HardPlayerCap);
                parameters.Add("@PlayerGroupID", outputPlayerGroup.PlayerGroupId);
                parameters.Add("@MapID", outputMap.MapId);
                parameters.Add("@ServerRegion", serverRegion);

                using IDbTransaction transaction = conn.BeginTransaction();

                try
                {
                    await conn.ExecuteAsync(CharacterOwnersRepository.LockCharacterSql,
                        new { CustomerGUID = customerGUID, CharacterID = outputCharacter.CharacterId }, transaction);

                    await conn.ExecuteAsync(PostgresQueries.AcquireMapAllocationLock,
                        parameters,
                        transaction: transaction,
                        commandType: CommandType.Text);

                    JoinMapByCharName outputObject = await conn.QuerySingleOrDefaultAsync<JoinMapByCharName>(PostgresQueries.GetZoneInstancesByZoneAndGroup,
                        parameters,
                        transaction: transaction,
                        commandType: CommandType.Text);

                    if (outputObject != null)
                    {
                        outputObject.NeedToStartupMap = false;
                        outputObject.MapNameToStart = outputMap.MapName;
                        outputObject.Success = true;
                        outputObject.ErrorMessage = "";
                    }
                    else
                    {
                        MapInstances outputMapInstance = await SpinUpInstance(conn, transaction, customerGUID, outputMap, outputPlayerGroup.PlayerGroupId, serverRegion);

                        if (outputMapInstance.MapInstanceId < 1)
                        {
                            transaction.Rollback();
                            return new JoinMapByCharName()
                            {
                                Success = false,
                                ErrorMessage = $"No active World Servers or available instance ports were found in region {serverRegion}.",
                                WorldServerID = -1,
                                MapInstanceStatus = -1,
                                NeedToStartupMap = false
                            };
                        }

                        var worldServerParameters = new
                        {
                            CustomerGUID = customerGUID,
                            WorldServerID = outputMapInstance.WorldServerId
                        };

                        WorldServers outputWorldServers = await conn.QuerySingleOrDefaultAsync<WorldServers>(GenericQueries.GetWorldByID,
                            worldServerParameters,
                            transaction: transaction,
                            commandType: CommandType.Text);

                        if (outputWorldServers == null)
                        {
                            transaction.Rollback();
                            return new JoinMapByCharName()
                            {
                                Success = false,
                                ErrorMessage = $"Error finding World Server: {outputMapInstance.WorldServerId}",
                                WorldServerID = -1,
                                MapInstanceStatus = -1,
                                NeedToStartupMap = false
                            };
                        }

                        outputObject = new JoinMapByCharName()
                        {
                            Success = true,
                            ErrorMessage = "",
                            NeedToStartupMap = true,
                            WorldServerID = outputMapInstance.WorldServerId,
                            ServerIP = outputWorldServers.ServerIp,
                            WorldServerIP = outputWorldServers.InternalServerIp,
                            WorldServerPort = outputWorldServers.Port,
                            Port = outputMapInstance.Port,
                            MapInstanceID = outputMapInstance.MapInstanceId,
                            MapInstanceStatus = outputMapInstance.Status,
                            MapNameToStart = outputMap.MapName
                        };
                    }

                    await ReserveCharacterMapInstance(conn, transaction, customerGUID, outputCharacter.CharacterId, outputObject.MapInstanceID);

                    transaction.Commit();

                    outputObject.ServerIP = GetClientServerIp(outputObject, outputCharacter, accountIsNetworkTestUser);
                    return outputObject;
                }
                catch
                {
                    transaction.Rollback();
                    throw;
                }
            }
        }

        public async Task<MapInstances> SpinUpInstance(Guid customerGUID, string zoneName, int playerGroupId = 0)
        {
            using (DbConnection conn = CreateConnection())
            {
                await conn.OpenAsync();

                var parameters = new DynamicParameters();
                parameters.Add("@CustomerGUID", customerGUID);
                parameters.Add("@ZoneName", zoneName);

                Maps outputMap = await conn.QuerySingleOrDefaultAsync<Maps>(GenericQueries.GetMapByZoneName,
                    parameters,
                    commandType: CommandType.Text);

                if (outputMap == null)
                {
                    return new MapInstances { MapInstanceId = -1 };
                }

                using IDbTransaction transaction = conn.BeginTransaction();

                try
                {
                    await conn.ExecuteAsync(PostgresQueries.AcquireMapAllocationLock,
                        parameters,
                        transaction: transaction,
                        commandType: CommandType.Text);

                    //No player context on this path (no caller today), so it can only target the default region.
                    MapInstances outputMapInstance = await SpinUpInstance(conn, transaction, customerGUID, outputMap, playerGroupId, ServerRegions.Default);
                    transaction.Commit();
                    return outputMapInstance;
                }
                catch
                {
                    transaction.Rollback();
                    throw;
                }
            }
        }

        private async Task<MapInstances> SpinUpInstance(IDbConnection conn, IDbTransaction transaction, Guid customerGUID, Maps outputMap, int playerGroupId, string serverRegion)
        {
            var worldServerParameters = new
            {
                CustomerGUID = customerGUID,
                ZoneName = outputMap.ZoneName,
                PlayerGroupId = playerGroupId,
                ServerRegion = ServerRegions.Normalize(serverRegion),
                PostgresQueries.LauncherHeartbeatTimeoutSeconds
            };

            List<WorldServers> outputWorldServers = (List<WorldServers>)await conn.QueryAsync<WorldServers>(PostgresQueries.GetActiveWorldServersByLoad,
                worldServerParameters,
                transaction: transaction,
                commandType: CommandType.Text);

            foreach (var worldServer in outputWorldServers)
            {
                var portsInUse = await conn.QueryAsync<int>(GenericQueries.GetPortsInUseByWorldServer,
                    new
                    {
                        CustomerGUID = customerGUID,
                        WorldServerID = worldServer.WorldServerId
                    },
                    transaction: transaction,
                    commandType: CommandType.Text);

                int firstAvailable = Enumerable.Range(worldServer.StartingMapInstancePort, worldServer.MaxNumberOfInstances)
                    .Except(portsInUse)
                    .FirstOrDefault();

                if (firstAvailable >= worldServer.StartingMapInstancePort)
                {
                    int outputMapInstanceID = await conn.QuerySingleOrDefaultAsync<int>(PostgresQueries.AddMapInstance,
                        new
                        {
                            CustomerGUID = customerGUID,
                            WorldServerID = worldServer.WorldServerId,
                            MapID = outputMap.MapId,
                            Port = firstAvailable,
                            PlayerGroupID = playerGroupId
                        },
                        transaction: transaction,
                        commandType: CommandType.Text);

                    MapInstances outputMapInstances = await conn.QuerySingleOrDefaultAsync<MapInstances>(GenericQueries.GetMapInstance,
                        new
                        {
                            CustomerGUID = customerGUID,
                            MapInstanceID = outputMapInstanceID
                        },
                        transaction: transaction,
                        commandType: CommandType.Text);

                    return outputMapInstances ?? new MapInstances { MapInstanceId = -1 };
                }
            }

            return new MapInstances { MapInstanceId = -1 };
        }

        private static async Task ReserveCharacterMapInstance(IDbConnection conn, IDbTransaction transaction, Guid customerGUID, int characterID, int mapInstanceID)
        {
            var parameters = new DynamicParameters();
            parameters.Add("@CustomerGUID", customerGUID);
            parameters.Add("@CharacterID", characterID);
            parameters.Add("@MapInstanceID", mapInstanceID);

            await conn.ExecuteAsync(GenericQueries.RemoveCharacterFromInstance,
                parameters,
                transaction: transaction,
                commandType: CommandType.Text);

            await conn.ExecuteAsync(GenericQueries.AddCharacterToInstance,
                parameters,
                transaction: transaction,
                commandType: CommandType.Text);
        }

        private static string GetClientServerIp(JoinMapByCharName outputObject, Characters outputCharacter, bool accountIsNetworkTestUser)
        {
            if ((outputCharacter.Email?.Contains("@localhost") ?? false) || outputCharacter.IsInternalNetworkTestUser || accountIsNetworkTestUser)
            {
                return "127.0.0.1";
            }

            return outputObject.ServerIP;
        }

        // A zone server that no longer owns this character must not write to it. A join only reserves the
        // destination's CharOnMapInstance row beside the source's, and a zone that still has its own row is
        // not refused. The handoff deletes the source's row inside AddCharacterToMapInstanceByCharName's
        // transaction, so this flips the moment the destination takes ownership. A character owned by nobody
        // (logout, instance cleanup) is still writable, so a late save from the last zone is not lost.
        private static async Task<bool> IsStaleZoneWriteUnderLock(DbConnection conn, DbTransaction tx, Guid customerGUID, string characterName, int? callerZoneInstanceId)
        {
            if (!callerZoneInstanceId.HasValue || callerZoneInstanceId.Value <= 0)
            {
                return false;
            }

            var p = new DynamicParameters();
            p.Add("@CustomerGUID", customerGUID);
            p.Add("@CharName", characterName);
            p.Add("@CallerZoneInstanceID", callerZoneInstanceId.Value);

            return await conn.ExecuteScalarAsync<bool>(PostgresQueries.IsCharacterOwnedByOtherZoneInstance, p, transaction: tx);
        }

        // A standalone zone save. The character row stays locked through the write, as in UpdateCharacterInventory, so a
        // save that passed the controller's check cannot land after a claim or a restore that replaced the owner.
        // Null when written, else why not: "character_not_found", "stale_owner", "stale_zone" or, for an ordered save
        // (saveOrder set), "save_sequence_required".
        private Task<string> WriteAsCharacterOwner(Guid customerGUID, string characterName, Guid? ownerToken, int? callerZoneInstanceId,
            Func<DbConnection, DbTransaction, int, Task> write) =>
            WriteAsCharacterOwner(customerGUID, characterName, ownerToken, callerZoneInstanceId, null, (conn, tx, characterID, _) => write(conn, tx, characterID));

        // An ordered save gets the order it is written with (see SaveOrderForTokenUnderLock); an unordered one gets null.
        private async Task<string> WriteAsCharacterOwner(Guid customerGUID, string characterName, Guid? ownerToken, int? callerZoneInstanceId,
            SaveOrder saveOrder, Func<DbConnection, DbTransaction, int, SaveOrder, Task> write)
        {
            using DbConnection conn = CreateConnection();
            await conn.OpenAsync();
            using DbTransaction tx = await conn.BeginTransactionAsync();
            try
            {
                int? characterID = await conn.QuerySingleOrDefaultAsync<int?>(LockCharacterIdByNameSql,
                    new { CustomerGUID = customerGUID, CharName = characterName },
                    transaction: tx, commandType: CommandType.Text);

                string refusal = null;
                SaveOrder writeOrder = null;
                if (characterID == null)
                {
                    refusal = "character_not_found";
                }
                else if (await IsStaleOwnerUnderLock(conn, tx, customerGUID, characterID.Value, ownerToken))
                {
                    refusal = "stale_owner";
                }
                else if (await IsStaleZoneWriteUnderLock(conn, tx, customerGUID, characterName, callerZoneInstanceId))
                {
                    refusal = "stale_zone";
                }
                else if (saveOrder != null
                    && (writeOrder = await SaveOrderForTokenUnderLock(conn, tx, customerGUID, characterID.Value, ownerToken, saveOrder)) == null)
                {
                    refusal = "save_sequence_required";
                }

                if (refusal != null)
                {
                    await tx.RollbackAsync();
                    return refusal;
                }

                await write(conn, tx, characterID.Value, writeOrder);
                await tx.CommitAsync();
                return null;
            }
            catch
            {
                try { await tx.RollbackAsync(); } catch { /* connection already gone */ }
                throw;
            }
        }

        public Task<string> UpdateCharacterStats(Guid customerGUID, string characterName, IEnumerable<UpdateCharacterStats> updateCharacterStats, Guid? ownerToken,
            int? callerZoneInstanceId = null, SaveOrder saveOrder = null)
        {
            saveOrder ??= SaveOrder.Now();
            return WriteAsCharacterOwner(customerGUID, characterName, ownerToken, callerZoneInstanceId, saveOrder, (conn, tx, characterID, writeOrder) =>
                UpsertStats(conn, tx, customerGUID, characterID, updateCharacterStats, ownerToken, writeOrder));
        }

        private static async Task UpsertStats(DbConnection conn, DbTransaction tx, Guid customerGUID, int characterID,
            IEnumerable<UpdateCharacterStats> updateCharacterStats, Guid? ownerToken, SaveOrder saveOrder)
        {
            string[] statIdentifiers = updateCharacterStats.Select(s => s.StatIdentifier).ToArray();
            var p = new DynamicParameters();
            p.Add("@CustomerGUID", customerGUID);
            p.Add("@CharacterID", characterID);
            p.Add("@StatIdentifiers", statIdentifiers, dbType: DbType.Object, direction: ParameterDirection.Input);
            p.Add("@StatValues", updateCharacterStats.Select(s => s.Value).ToArray(), dbType: DbType.Object, direction: ParameterDirection.Input);
            AddSaveOrder(p, ownerToken, saveOrder);

            int written = await conn.ExecuteAsync(PostgresQueries.UpsertManyCharacterStatsOrdered, p, transaction: tx, commandType: CommandType.Text);
            if (written < statIdentifiers.Length)
            {
                await RecordSupersededSave(PostgresQueries.RecordSupersededStatSave, conn, tx, customerGUID, characterID, statIdentifiers, ownerToken, saveOrder);
            }
        }

        // A save that lost a key to a newer one still leaves its number on the row (HighestSaveSequence). Only a combined
        // save of a receipt-ordered token needs it: the row's last writer can be a standalone save, which has no number,
        // and without this the same combined save sent again would be compared with it by receipt alone and win.
        private static async Task RecordSupersededSave(string sql, DbConnection conn, DbTransaction tx, Guid customerGUID, int characterID,
            string[] keys, Guid? ownerToken, SaveOrder saveOrder)
        {
            if (!ownerToken.HasValue || saveOrder.Sequenced || !saveOrder.Sequence.HasValue)
            {
                return;
            }

            await conn.ExecuteAsync(sql,
                new { CustomerGUID = customerGUID, CharacterID = characterID, Keys = keys, SaveOwnerToken = ownerToken, SaveSequence = saveOrder.Sequence.Value },
                transaction: tx, commandType: CommandType.Text);
        }

        // The version a stat, quest or ability save stamps on the keys it writes (PostgresQueries.SaveOrderSet). A version
        // belongs to an owner token, so a save without one (possible only while the character has no owner) writes none
        // and is last-write-wins. With a token, the save is ordered by its SaveSequence if it sent one, else by receipt.
        private static void AddSaveOrder(DynamicParameters p, Guid? ownerToken, SaveOrder saveOrder)
        {
            bool versioned = ownerToken.HasValue;
            p.Add("@SaveOwnerToken", versioned ? ownerToken : null, DbType.Guid);
            p.Add("@SaveSequence", versioned ? saveOrder.Sequence : null, DbType.Int64);
            p.Add("@SaveSequenced", versioned && saveOrder.Sequenced, DbType.Boolean);
            // timestamptz: Npgsql 8 takes a zero-offset DateTimeOffset as DbType.DateTimeOffset (DbType.DateTime would be
            // timestamp without time zone, which refuses UTC values).
            p.Add("@SaveReceivedAt", versioned ? new DateTimeOffset(saveOrder.ReceivedAt, TimeSpan.Zero) : null, DbType.DateTimeOffset);
        }

        // The order a save is written with, decided by the save mode its owner token was claimed with
        // (ClaimCharacter SequencedSaves, kept for the token's life), or null when the save is refused:
        //  - sequenced token: ordered by its SaveSequence; a save without one cannot be placed among the numbered ones;
        //  - any other token: ordered by receipt, and a SaveSequence it sends is dropped. Its combined saves and reward
        //    claims also carry the bag's SaveSeq, one counter on the zone server, so two of them are ordered by that
        //    (stored in the SaveSequence column, which such a token has no other use for): receipt could call the save
        //    with the higher SaveSeq the older one, and its quests and stats would be dropped for good.
        // The mode is fixed by the claim, never by an earlier save, so a writer that starts sending numbers cannot get
        // another writer's save already on its way refused. Run under the character row lock, which claims take too.
        private static async Task<SaveOrder> SaveOrderForTokenUnderLock(DbConnection conn, DbTransaction tx, Guid customerGUID, int characterID,
            Guid? ownerToken, SaveOrder saveOrder, long? saveSeq = null)
        {
            if (!ownerToken.HasValue)
            {
                return saveOrder;
            }

            bool sequenced = await conn.ExecuteScalarAsync<bool>(PostgresQueries.OwnerTokenHasSequencedSaves,
                new { CustomerGUID = customerGUID, CharacterID = characterID, SaveOwnerToken = ownerToken },
                transaction: tx, commandType: CommandType.Text);
            if (sequenced)
            {
                return saveOrder.Sequence.HasValue ? new SaveOrder(saveOrder.Sequence, saveOrder.ReceivedAt, sequenced: true) : null;
            }

            return new SaveOrder(saveSeq, saveOrder.ReceivedAt);
        }

        private const string LockCharacterIdByNameSql = @"SELECT CharacterID FROM Characters
                WHERE CustomerGUID = @CustomerGUID AND CharName = @CharName
                FOR UPDATE";

        // An empty MapName keeps the stored map. The owner condition is the same one IsStaleOwnerWrite applies.
        private const string UpdateOwnedCharacterPositionSql = @"UPDATE Characters C
                SET MapName = CASE WHEN @MapName = '' THEN C.MapName ELSE @MapName END,
                    X = @X, Y = @Y, Z = @Z, RX = @RX, RY = @RY, RZ = @RZ
                WHERE C.CustomerGUID = @CustomerGUID AND C.CharacterID = @CharacterID
                  AND NOT EXISTS (SELECT 1 FROM CharacterOwners CO
                      WHERE CO.CustomerGUID = C.CustomerGUID AND CO.CharacterID = C.CharacterID AND "
                    + CharacterOwnersRepository.NotOwnerSql + ")";

        public async Task<bool> UpdatePosition(Guid customerGUID, string characterName, string mapName, float X, float Y, float Z, float RX, float RY, float RZ, Guid? ownerToken = null)
        {
            // The ownership check used to be a separate statement before the UPDATE, so a claim that committed between
            // the two let the replaced zone server's save land after all. The character row is locked first, as a claim
            // locks it, so no claim can commit between the check and the write; the last-access write rides along.
            using DbConnection conn = CreateConnection();
            await conn.OpenAsync();
            using DbTransaction tx = await conn.BeginTransactionAsync();

            var p = new DynamicParameters();
            p.Add("@CustomerGUID", customerGUID);
            p.Add("@CharName", characterName);
            p.Add("@MapName", mapName);
            p.Add("@X", X);
            p.Add("@Y", Y);
            // The zone server spawns the character at the stored location as is (OWSGameMode sets
            // PlayerStartLocation from it), so this lifts the capsule clear of the floor it was standing on.
            // Every save takes the live location again, so it does not accumulate while the character is grounded.
            p.Add("@Z", Z + 1);
            p.Add("@RX", RX);
            p.Add("@RY", RY);
            p.Add("@RZ", RZ);
            p.Add("@OwnerToken", ownerToken);
            p.Add("@AllowPrevious", true);

            int? characterID = await conn.QuerySingleOrDefaultAsync<int?>(LockCharacterIdByNameSql,
                p,
                transaction: tx, commandType: CommandType.Text);

            if (characterID == null)
            {
                await tx.RollbackAsync();
                return false;
            }

            p.Add("@CharacterID", characterID.Value);

            int updated = await conn.ExecuteAsync(UpdateOwnedCharacterPositionSql,
                p,
                transaction: tx, commandType: CommandType.Text);

            if (updated == 0)
            {
                await tx.RollbackAsync();
                return false;
            }

            await conn.ExecuteAsync(PostgresQueries.UpdateUserLastAccess,
                p,
                transaction: tx, commandType: CommandType.Text);

            await tx.CommitAsync();
            return true;
        }

        public async Task<bool> PlayerLogout(Guid customerGUID, string characterName, Guid? ownerToken = null)
        {
            using DbConnection conn = CreateConnection();
            await conn.OpenAsync();
            using DbTransaction tx = await conn.BeginTransactionAsync();
            var key = new { CustomerGUID = customerGUID, CharName = characterName, OwnerToken = ownerToken };
            int? characterID = await conn.QuerySingleOrDefaultAsync<int?>(LockCharacterIdByNameSql, key, tx);
            // Unknown names remain an idempotent no-op.
            if (!characterID.HasValue)
                return true;

            if (await conn.ExecuteScalarAsync<bool>(CharacterOwnersRepository.StaleByIdSql,
                new { CustomerGUID = customerGUID, CharacterID = characterID.Value, OwnerToken = ownerToken, AllowPrevious = false }, tx))
                return false;

            // A join reservation can coexist with the source membership before the destination claims ownership.
            // Only the current owner's map belongs to this logout. Without an owner row there is no session map
            // to identify safely, so leave memberships alone (including tokenless legacy requests).
            await conn.ExecuteAsync(@"DELETE FROM CharOnMapInstance CMI USING CharacterOwners CO
                WHERE CMI.CustomerGUID = @CustomerGUID AND CMI.CharacterID = @CharacterID
                  AND CO.CustomerGUID = CMI.CustomerGUID AND CO.CharacterID = CMI.CharacterID
                  AND CO.OwnerToken = @OwnerToken::uuid AND CO.MapInstanceID = CMI.MapInstanceID",
                new { CustomerGUID = customerGUID, CharacterID = characterID.Value, OwnerToken = ownerToken }, tx);
            await conn.ExecuteAsync(CharacterOwnersRepository.EndOwnerSessionSql,
                new { CustomerGUID = customerGUID, CharacterName = characterName, OwnerToken = ownerToken }, tx);
            await tx.CommitAsync();
            return true;
        }

        public async Task AddAbilityToCharacter(Guid customerGUID, string abilityName, string characterName, int abilityLevel, string charHasAbilitiesCustomJSON)
        {
            using (Connection)
            {
                var parameters = new
                {
                    CustomerGUID = customerGUID,
                    AbilityName = abilityName,
                    CharacterName = characterName,
                    AbilityLevel = abilityLevel,
                    CharHasAbilitiesCustomJSON = charHasAbilitiesCustomJSON
                };

                var outputCharacterAbility = await Connection.QuerySingleOrDefaultAsync<GlobalData>(GenericQueries.GetCharacterAbilityByName,
                    parameters,
                    commandType: CommandType.Text);

                if (outputCharacterAbility == null)
                {
                    await Connection.ExecuteAsync(PostgresQueries.AddAbilityToCharacter,
                        parameters,
                        commandType: CommandType.Text);
                }
            }
        }

        public async Task<CharacterSaveData> GetSaveDataByCharName(Guid customerGUID, string characterName)
        {
            using (Connection)
            {
                var parameters = new DynamicParameters();
                parameters.Add("@CustomerGUID", customerGUID);
                parameters.Add("@CharName", characterName);

                // CharGuid is nullable, so check for a row even when its GUID is null.
                var outputCharacter = await Connection.QuerySingleOrDefaultAsync<CharacterSaveData>(PostgresQueries.GetCharGuidByCharName,
                    parameters,
                    commandType: CommandType.Text);

                if (outputCharacter == null)
                {
                    return new CharacterSaveData
                    {
                        Success = false,
                        ErrorMessage = "Character not found.",
                        CharStats = Array.Empty<CharacterStat>(),
                        CharQuests = Array.Empty<CharacterQuest>(),
                        CharInventory = Array.Empty<CharacterInventory>(),
                        CharCurrency = Array.Empty<CharacterCurrency>()
                    };
                }

                outputCharacter.CharStats = await Connection.QueryAsync<CharacterStat>(GenericQueries.GetCharStatsByCharName,
                    parameters,
                    commandType: CommandType.Text);

                outputCharacter.CharQuests = await Connection.QueryAsync<CharacterQuest>(GenericQueries.GetCharQuestsByCharName,
                    parameters,
                    commandType: CommandType.Text);

                outputCharacter.CharInventory = await Connection.QueryAsync<CharacterInventory>(PostgresQueries.GetCharInventoryByCharName,
                    parameters,
                    commandType: CommandType.Text);

                outputCharacter.CharCurrency = await Connection.QueryAsync<CharacterCurrency>(GenericQueries.GetCharCurrencyByCharName,
                    parameters,
                    commandType: CommandType.Text);

                outputCharacter.Success = true;
                return outputCharacter;
            }
        }

        public async Task<IEnumerable<GetCharStatsByCharName>> GetCharStatsByCharName(Guid customerGUID, string characterName)
        {
            IEnumerable<GetCharStatsByCharName> outputCharacter = new List<GetCharStatsByCharName>();

            using (Connection)
            {
                var parameters = new DynamicParameters();
                parameters.Add("@CustomerGUID", customerGUID);
                parameters.Add("@CharName", characterName);

                outputCharacter = await Connection.QueryAsync<GetCharStatsByCharName>(GenericQueries.GetCharStatsByCharName,
                    parameters,
                    commandType: CommandType.Text);
            }

            return outputCharacter;
        }
        public async Task<IEnumerable<GetCharQuestsByCharName>> GetCharQuetsByCharName(Guid customerGUID, string characterName)
        {
            IEnumerable<GetCharQuestsByCharName> outputCharacter = new List<GetCharQuestsByCharName>();

            using (Connection)
            {
                var parameters = new DynamicParameters();
                parameters.Add("@CustomerGUID", customerGUID);
                parameters.Add("@CharName", characterName);

                outputCharacter = await Connection.QueryAsync<GetCharQuestsByCharName>(GenericQueries.GetCharQuestsByCharName,
                    parameters,
                    commandType: CommandType.Text);
            }

            return outputCharacter;
        }
        public async Task<IEnumerable<GetCharInventoryByCharName>> GetCharInventoryByCharName(Guid customerGUID, string characterName)
        {
            IEnumerable<GetCharInventoryByCharName> outputCharacter = new List<GetCharInventoryByCharName>();

            using (Connection)
            {
                var parameters = new DynamicParameters();
                parameters.Add("@CustomerGUID", customerGUID);
                parameters.Add("@CharName", characterName);

                IEnumerable<int> InventoryIDs = await Connection.QueryAsync<int>(GenericQueries.GetCharInventoryIDByCharName,
                parameters,
                commandType: CommandType.Text);

                if(!InventoryIDs.Any())
                {
                    return outputCharacter;
                }

                parameters.Add("@CharInventoryID", InventoryIDs.First());

                outputCharacter = await Connection.QueryAsync<GetCharInventoryByCharName>(PostgresQueries.GetCharInventoryByCharName,
                    parameters,
                    commandType: CommandType.Text);
            }

            return outputCharacter;
        }

        private sealed class CharNameLockRow
        {
            public int CharacterID { get; set; }
            public long EconomyRevision { get; set; }
            public int Gold { get; set; }
        }

        public async Task<UpdateCharacterInventoryResponse> UpdateCharacterInventory(Guid customerGUID, string characterName,
            IEnumerable<UpdateCharacterInventory> updateCharacterInventory, Guid? ownerToken, long? expectedRevision = null, long? saveSeq = null)
        {
            // The checks, the bag write (InventoryItemsWriter) and the save order and revision that go
            // with it are one transaction: all of them are stored or none. This is the most frequent
            // write in the game.
            // The character row is locked for the duration so the save serializes with the shop
            // economy transactions (Purchase/ClaimEscrow/VendorTrade) that rewrite the same table.
            // A missing bag is refused, not treated as empty: the write below would delete every item
            // and report success. An empty list is a real empty bag and still saves. Same rule as
            // UpdateCharacterData.
            if (updateCharacterInventory == null)
            {
                return InventoryFail("bad_request");
            }

            using DbConnection conn = CreateConnection();
            await conn.OpenAsync();
            using DbTransaction tx = await conn.BeginTransactionAsync();
            try
            {
                var parameters = new DynamicParameters();
                parameters.Add("@CustomerGUID", customerGUID);
                parameters.Add("@CharName", characterName);

                CharNameLockRow character = await conn.QuerySingleOrDefaultAsync<CharNameLockRow>(
                    PlayerShopQueries.LockCharacterByNameForUpdate,
                    parameters,
                    transaction: tx, commandType: CommandType.Text);

                if (character == null)
                {
                    await tx.RollbackAsync();
                    return InventoryFail("bad_request");
                }

                if (await IsStaleOwnerUnderLock(conn, tx, customerGUID, character.CharacterID, ownerToken))
                {
                    await tx.RollbackAsync();
                    return InventoryFail("stale_owner", character.EconomyRevision);
                }

                // Order between the owner's own saves. The row lock makes two bag saves take turns in the
                // order they reach it, not the order the zone server sent them, and each one replaces the
                // whole bag: an older save still on its way when the final one commits (a disconnect, a
                // logout pre-save timeout) used to replace it. Not a failure: the newer bag is stored, so
                // the caller has nothing to redo.
                long? supersededBy = await SupersedingSaveSeq(conn, tx, customerGUID, character.CharacterID, ownerToken, saveSeq);
                if (supersededBy.HasValue)
                {
                    await tx.RollbackAsync();
                    return new UpdateCharacterInventoryResponse
                    {
                        Success = true,
                        ErrorMessage = "",
                        ReasonCode = "superseded",
                        NewEconomyRevision = character.EconomyRevision,
                        InventorySaveSeq = supersededBy.Value
                    };
                }

                // Opt-in optimistic guard. Serializing on the lock alone does not save a stale
                // caller: it would still write a pre-transaction bag over a shop op that committed
                // while it was queued. Only this check stops that, and it needs the caller to tell
                // us which revision the bag was computed from.
                if (expectedRevision.HasValue && expectedRevision.Value != character.EconomyRevision)
                {
                    await tx.RollbackAsync();
                    return InventoryFail("stale_revision", character.EconomyRevision);
                }

                // Character creation always inserts a CharInventory row, so a missing one means the
                // character is malformed. Reported rather than silently succeeding — a save that
                // writes nothing and claims success is how bag loss stays invisible. A second row is
                // refused too: see SingleCharInventoryID.
                (int charInventoryID, string inventoryRefusal) = await SingleCharInventoryID(conn, tx, parameters);
                if (inventoryRefusal != null)
                {
                    await tx.RollbackAsync();
                    return InventoryFail(inventoryRefusal, character.EconomyRevision);
                }

                await InventoryItemsWriter.ReplaceItems(conn, tx, customerGUID, charInventoryID, updateCharacterInventory);
                await StoreSaveSeq(conn, tx, customerGUID, character.CharacterID, ownerToken, saveSeq);

                // Bump only for callers on the protocol. UpdateCharacterCurrency bumps
                // unconditionally and gets away with it because the zone server already reads the
                // revision back off that response; NewEconomyRevision here is a new field nothing
                // reads yet, so bumping on every autosave would strand the zone server's cached
                // revision and fail every following shop op with stale_revision.
                // Consequence, spelled out: on the default path a stale bag snapshot can still
                // overwrite a committed shop transaction. EconomyOptions.RequireExpectedRevision
                // closes that by refusing revision-less saves at the request layer, once the zone
                // server sends ExpectedRevision — see docs/mvp-hardening-spec.md item 2.
                long newRevision = character.EconomyRevision;
                if (expectedRevision.HasValue)
                {
                    newRevision = await conn.ExecuteScalarAsync<long>(PlayerShopQueries.BumpRevisionByName,
                        parameters,
                        transaction: tx, commandType: CommandType.Text);
                }

                await tx.CommitAsync();
                return new UpdateCharacterInventoryResponse
                {
                    Success = true,
                    ErrorMessage = "",
                    ReasonCode = "",
                    NewEconomyRevision = newRevision,
                    InventorySaveSeq = saveSeq ?? 0
                };
            }
            catch
            {
                try { await tx.RollbackAsync(); } catch { /* connection already gone */ }
                throw;
            }
        }

        private sealed class SaveOrderRow
        {
            public long InventorySaveSeq { get; set; }
            public Guid? InventorySaveSeqOwner { get; set; }
            public long ProgressSaveSeq { get; set; }
            public Guid? ProgressSaveSeqOwner { get; set; }
            public Guid? CurrentOwner { get; set; }
        }

        // The stored save order, or null for a save without a SaveSeq, which does not read it at all and stays
        // last-write-wins. Call after the stale-owner check, with the Characters row locked, so no save or claim can
        // change the stored order before this one commits.
        private static async Task<SaveOrderRow> ReadSaveOrder(DbConnection conn, DbTransaction tx, Guid customerGUID, int characterID,
            long? saveSeq)
        {
            if (!saveSeq.HasValue)
            {
                return null;
            }

            return await conn.QuerySingleAsync<SaveOrderRow>(PostgresQueries.GetSaveOrder,
                new { CustomerGUID = customerGUID, CharacterID = characterID },
                transaction: tx, commandType: CommandType.Text);
        }

        // Null when the save may write the part of the character one stored (SaveSeq, owner) pair orders, otherwise
        // the stored SaveSeq that outranks it. Characters.InventorySaveSeq orders bags; ProgressSaveSeq orders the
        // quests and stats of UpdateCharacterData. Null too when order is null (the save sent no SaveSeq).
        //
        // A SaveSeq orders the saves of one owner token only. Two owners are never compared by SaveSeq: each zone
        // server numbers its saves from its own counter and clock, so a new owner whose numbers start below the last
        // owner's would otherwise have every save thrown away as "superseded" until it caught up. Owners are ordered
        // by their claim instead:
        // - same owner as the stored SaveSeq: superseded when this SaveSeq is below it, and also when equal if
        //   resendSupersedes (for the bag, equal = the same save sent again);
        // - the stored SaveSeq is the current owner's and this save is not: it is the replaced owner of a running
        //   handover (the stale-owner check let nobody else through), and the owner that replaced it has already
        //   saved this part, so this one is older whatever its SaveSeq;
        // - anything else is this owner's first numbered save over another owner's: it is written and starts the order.
        private static long? Superseding(SaveOrderRow order, Guid? ownerToken, long? saveSeq, long storedSeq, Guid? storedOwner,
            bool resendSupersedes)
        {
            if (order == null || !saveSeq.HasValue)
            {
                return null;
            }

            if (storedOwner == ownerToken)
            {
                bool older = resendSupersedes ? saveSeq.Value <= storedSeq : saveSeq.Value < storedSeq;
                return older ? storedSeq : null;
            }

            bool replacedOwnerAfterCurrentOwnerSaved = storedOwner.HasValue && storedOwner == order.CurrentOwner;
            return replacedOwnerAfterCurrentOwnerSaved ? storedSeq : null;
        }

        private static long? SupersedingBag(SaveOrderRow order, Guid? ownerToken, long? saveSeq) =>
            Superseding(order, ownerToken, saveSeq, order?.InventorySaveSeq ?? 0, order?.InventorySaveSeqOwner, resendSupersedes: true);

        // Quests and stats are upserts, so the same SaveSeq sent again (a resend after a refused bag) writes the same
        // values and is let through.
        private static long? SupersedingProgress(SaveOrderRow order, Guid? ownerToken, long? saveSeq) =>
            Superseding(order, ownerToken, saveSeq, order?.ProgressSaveSeq ?? 0, order?.ProgressSaveSeqOwner, resendSupersedes: false);

        private sealed class QuestClaimOrderRow
        {
            public string QuestIDTag { get; set; }
            public long ClaimSaveSeq { get; set; }
            public Guid? ClaimSaveSeqOwner { get; set; }
        }

        // The quests a reward claim wrote that outrank this combined save, so it must not put their journals back. An
        // equal SaveSeq is outranked too, as for the bag the claim wrote: a combined save is never a claim's resend.
        private static async Task<HashSet<string>> QuestsClaimedAfter(DbConnection conn, DbTransaction tx, Guid customerGUID,
            int characterID, SaveOrderRow order, Guid? ownerToken, long? saveSeq)
        {
            if (order == null)
            {
                return new HashSet<string>();
            }

            IEnumerable<QuestClaimOrderRow> claimed = await conn.QueryAsync<QuestClaimOrderRow>(PostgresQueries.GetQuestClaimOrders,
                new { CustomerGUID = customerGUID, CharacterID = characterID },
                transaction: tx, commandType: CommandType.Text);

            return claimed
                .Where(row => Superseding(order, ownerToken, saveSeq, row.ClaimSaveSeq, row.ClaimSaveSeqOwner, resendSupersedes: true).HasValue)
                .Select(row => row.QuestIDTag)
                .ToHashSet();
        }

        // Records a claim's SaveSeq and owner on the quest rows it just wrote.
        private static async Task StoreQuestClaimSaveSeq(DbConnection conn, DbTransaction tx, Guid customerGUID, int characterID,
            Guid? ownerToken, long? saveSeq, IEnumerable<UpdateCharacterQuest> quests)
        {
            if (!saveSeq.HasValue)
            {
                return;
            }

            await conn.ExecuteAsync(PostgresQueries.SetQuestClaimOrder,
                new
                {
                    CustomerGUID = customerGUID,
                    CharacterID = characterID,
                    OwnerToken = ownerToken,
                    SaveSeq = saveSeq.Value,
                    QuestIDTags = quests.Select(quest => quest.QuestIDTag).ToArray()
                },
                transaction: tx, commandType: CommandType.Text);
        }

        // Null when the save may write the bag, otherwise the stored Characters.InventorySaveSeq that outranks it.
        private static async Task<long?> SupersedingSaveSeq(DbConnection conn, DbTransaction tx, Guid customerGUID, int characterID,
            Guid? ownerToken, long? saveSeq) =>
            SupersedingBag(await ReadSaveOrder(conn, tx, customerGUID, characterID, saveSeq), ownerToken, saveSeq);

        // Records the SaveSeq of a bag that was just written and the owner that sent it, in the same transaction: a
        // save that rolls back or whose bag is refused leaves the stored order alone, so the caller can send that
        // SaveSeq again.
        private static Task StoreSaveSeq(DbConnection conn, DbTransaction tx, Guid customerGUID, int characterID,
            Guid? ownerToken, long? saveSeq) =>
            StoreSaveOrder(PostgresQueries.SetInventorySaveOrder, conn, tx, customerGUID, characterID, ownerToken, saveSeq);

        // As StoreSaveSeq, for quests and stats UpdateCharacterData just wrote.
        private static Task StoreProgressSaveSeq(DbConnection conn, DbTransaction tx, Guid customerGUID, int characterID,
            Guid? ownerToken, long? saveSeq) =>
            StoreSaveOrder(PostgresQueries.SetProgressSaveOrder, conn, tx, customerGUID, characterID, ownerToken, saveSeq);

        private static async Task StoreSaveOrder(string sql, DbConnection conn, DbTransaction tx, Guid customerGUID, int characterID,
            Guid? ownerToken, long? saveSeq)
        {
            if (!saveSeq.HasValue)
            {
                return;
            }

            await conn.ExecuteAsync(sql,
                new { CustomerGUID = customerGUID, CharacterID = characterID, OwnerToken = ownerToken, SaveSeq = saveSeq.Value },
                transaction: tx, commandType: CommandType.Text);
        }

        // The controller checks the owner token on its own connection before the save's transaction begins, so a claim
        // that commits in between (zone handoff, second login) would otherwise let the replaced zone server overwrite the
        // new owner's data. Call this after locking the Characters row: claims lock that row before changing the owner,
        // so the answer holds until commit. Same policy as the controller: the replaced owner's saves still land during
        // the handover window. PlayerShopsRepository runs it for the shop actions that write a character.
        internal static Task<bool> IsStaleOwnerUnderLock(DbConnection conn, DbTransaction tx, Guid customerGUID, int characterID, Guid? ownerToken) =>
            conn.ExecuteScalarAsync<bool>(CharacterOwnersRepository.StaleByIdSql, new
            {
                CustomerGUID = customerGUID,
                CharacterID = characterID,
                OwnerToken = ownerToken,
                AllowPrevious = true
            }, transaction: tx, commandType: CommandType.Text);

        public async Task<UpdateCharacterDataResponse> UpdateCharacterData(Guid customerGUID, string characterName, IEnumerable<UpdateCharacterQuest> updateCharacterQuests,
            IEnumerable<UpdateCharacterInventory> updateCharacterInventory, IEnumerable<UpdateCharacterStats> updateCharacterStats, Guid? ownerToken,
            int? callerZoneInstanceId = null, long? expectedRevision = null, bool requireExpectedRevision = false, long? saveSeq = null, SaveOrder saveOrder = null)
        {
            saveOrder ??= SaveOrder.Now();

            // A missing section is refused, not skipped: the inventory write deletes every stored
            // item the bag does not have, so a null CharInventory would read as "empty bag" and wipe it.
            if (updateCharacterQuests == null || updateCharacterInventory == null || updateCharacterStats == null)
            {
                return CharacterDataFail("bad_request");
            }

            // One transaction for all three sections. These used to be three separate saves (quests
            // auto-committing one row at a time), so a failure part-way left a mix of old and new state.
            // The deliberate exceptions: a stale or revision-less bag is skipped while quests and stats
            // still commit, as when the bag was its own save, so a shop transaction racing the autosave
            // does not also cost the player their progress; and with a SaveSeq the bag and the quests and
            // stats are each skipped when a newer save already wrote them (see below).
            using DbConnection conn = CreateConnection();
            await conn.OpenAsync();
            using DbTransaction tx = await conn.BeginTransactionAsync();
            try
            {
                var parameters = new DynamicParameters();
                parameters.Add("@CustomerGUID", customerGUID);
                parameters.Add("@CharName", characterName);

                // Same row lock as UpdateCharacterInventory, so this serializes with the shop economy writes.
                CharNameLockRow character = await conn.QuerySingleOrDefaultAsync<CharNameLockRow>(
                    PlayerShopQueries.LockCharacterByNameForUpdate,
                    parameters,
                    transaction: tx, commandType: CommandType.Text);

                if (character == null)
                {
                    await tx.RollbackAsync();
                    return CharacterDataFail("bad_request");
                }

                // Same owner re-check as UpdateCharacterInventory: a stale owner writes none of the three sections.
                if (await IsStaleOwnerUnderLock(conn, tx, customerGUID, character.CharacterID, ownerToken))
                {
                    await tx.RollbackAsync();
                    return CharacterDataFail("stale_owner");
                }

                // Checked inside the transaction so the decision and the writes see the same ownership.
                if (callerZoneInstanceId.HasValue && callerZoneInstanceId.Value > 0)
                {
                    var ownerParameters = new DynamicParameters();
                    ownerParameters.Add("@CustomerGUID", customerGUID);
                    ownerParameters.Add("@CharName", characterName);
                    ownerParameters.Add("@CallerZoneInstanceID", callerZoneInstanceId.Value);

                    if (await conn.ExecuteScalarAsync<bool>(PostgresQueries.IsCharacterOwnedByOtherZoneInstance,
                        ownerParameters, transaction: tx, commandType: CommandType.Text))
                    {
                        await tx.RollbackAsync();
                        return CharacterDataFail("stale_zone");
                    }
                }

                // As in the standalone saves: a token claimed with SequencedSaves must send a SaveSequence, or nothing is
                // written. That token's zone server said every writer sends one, so this is a caller bug, not a save that
                // was on its way when ordering started.
                SaveOrder writeOrder = await SaveOrderForTokenUnderLock(conn, tx, customerGUID, character.CharacterID, ownerToken, saveOrder, saveSeq);
                if (writeOrder == null)
                {
                    await tx.RollbackAsync();
                    return CharacterDataFail("save_sequence_required");
                }

                // The bag and the quests and stats are ordered separately. A superseded bag (see
                // UpdateCharacterInventory) is skipped like a refused one; it is not a failure, so Success stays
                // true. Quests and stats follow Characters.ProgressSaveSeq instead of InventorySaveSeq: the save
                // that moved InventorySaveSeq past this one may have been a bag-only save that carried no quests
                // or stats, and this save's are then still the newest. When a newer combined save has already
                // written them, this one's are skipped too, or level, stats and quest state would go back to this
                // older snapshot. revision_required is decided first, as the request layer does for
                // UpdateCharacterInventory.
                //
                // Skipping the whole section would also lose a quest or stat the newer save did not carry, so an older
                // save of the same token is placed per key instead (writeOrder): by SaveSequence for a token claimed with
                // SequencedSaves, else by SaveSeq. The latter is known to be out of order, so its receipt time counts for
                // nothing (AsReceivedFirst): it adds missing keys and replaces the ones SaveSeq proves older, no others.
                // The section check of issue #343 stays for a save without a token, whose rows carry no version, and for
                // a replaced owner's save after the new owner has saved these sections.
                SaveOrderRow storedOrder = await ReadSaveOrder(conn, tx, customerGUID, character.CharacterID, saveSeq);
                long? progressSupersededBy = SupersedingProgress(storedOrder, ownerToken, saveSeq);
                bool olderSaveOfSameOwner = progressSupersededBy.HasValue && ownerToken.HasValue && storedOrder.ProgressSaveSeqOwner == ownerToken;
                bool writeProgress = writeOrder.Sequenced || !progressSupersededBy.HasValue || olderSaveOfSameOwner;
                if (olderSaveOfSameOwner && !writeOrder.Sequenced)
                {
                    writeOrder = writeOrder.AsReceivedFirst();
                }

                string bagRefusal = null;
                long? supersededBy = null;
                if (expectedRevision == null && requireExpectedRevision)
                {
                    bagRefusal = "revision_required";
                }
                else
                {
                    supersededBy = SupersedingBag(storedOrder, ownerToken, saveSeq);
                    if (!supersededBy.HasValue && expectedRevision.HasValue && expectedRevision.Value != character.EconomyRevision)
                    {
                        bagRefusal = "stale_revision";
                    }
                }
                bool writeBag = bagRefusal == null && !supersededBy.HasValue;

                // Each quest and stat is still ordered on its own (writeOrder): a standalone save may have written one of
                // them since this save was taken.
                if (writeProgress)
                {
                    // A newer reward claim wrote only its own quests, so it holds back those rows and nothing else. Its
                    // SaveSeq outranks an equal one here (CharQuests.ClaimSaveSeq), which the per-key order alone would
                    // let through as a later receipt. A token claimed with SequencedSaves has one order for its quests,
                    // SaveSequence, which the claim's rows carry too: the bag SaveSeq must not hold back a quest rebuilt
                    // after the claim and sent again with its original SaveSeq (see UpdateCharacterDataRequest).
                    HashSet<string> claimedQuests = writeOrder.Sequenced
                        ? new HashSet<string>()
                        : await QuestsClaimedAfter(conn, tx, customerGUID, character.CharacterID, storedOrder, ownerToken, saveSeq);

                    await UpsertQuests(conn, tx, customerGUID, character.CharacterID, characterName,
                        updateCharacterQuests.Where(q => !claimedQuests.Contains(q.QuestIDTag)), ownerToken, writeOrder);
                }

                long newRevision = character.EconomyRevision;
                if (writeBag)
                {
                    (int charInventoryID, string inventoryRefusal) = await SingleCharInventoryID(conn, tx, parameters);
                    if (inventoryRefusal != null)
                    {
                        await tx.RollbackAsync();
                        return CharacterDataFail(inventoryRefusal);
                    }

                    await InventoryItemsWriter.ReplaceItems(conn, tx, customerGUID, charInventoryID, updateCharacterInventory);
                    await StoreSaveSeq(conn, tx, customerGUID, character.CharacterID, ownerToken, saveSeq);

                    // Bump only for callers on the protocol, as in UpdateCharacterInventory.
                    if (expectedRevision.HasValue)
                    {
                        newRevision = await conn.ExecuteScalarAsync<long>(PlayerShopQueries.BumpRevisionByName,
                            parameters,
                            transaction: tx, commandType: CommandType.Text);
                    }
                }

                if (writeProgress)
                {
                    await UpsertStats(conn, tx, customerGUID, character.CharacterID, updateCharacterStats, ownerToken, writeOrder);
                    if (!progressSupersededBy.HasValue)
                    {
                        await StoreProgressSaveSeq(conn, tx, customerGUID, character.CharacterID, ownerToken, saveSeq);
                    }
                }

                await tx.CommitAsync();
                return new UpdateCharacterDataResponse
                {
                    Success = bagRefusal == null,
                    ErrorMessage = bagRefusal ?? "",
                    ReasonCode = bagRefusal ?? (supersededBy.HasValue ? "superseded" : ""),
                    NewEconomyRevision = newRevision,
                    InventorySaveSeq = supersededBy ?? (writeBag ? saveSeq ?? 0 : 0)
                };
            }
            catch
            {
                try { await tx.RollbackAsync(); } catch { /* connection already gone */ }
                throw;
            }
        }

        public async Task<UpdateCharacterDataResponse> CommitRewardClaim(Guid customerGUID, string characterName, Guid operationId,
            IEnumerable<UpdateCharacterInventory> updateCharacterInventory, IEnumerable<UpdateCharacterQuest> updateCharacterQuests,
            string customFieldName, string fieldValue, Guid? ownerToken, long? expectedRevision, long? saveSeq, SaveOrder saveOrder = null)
        {
            saveOrder ??= SaveOrder.Now();
            if (operationId == Guid.Empty || updateCharacterInventory == null || updateCharacterQuests == null
                || string.IsNullOrEmpty(customFieldName) || fieldValue == null)
            {
                return CharacterDataFail("bad_request");
            }

            using DbConnection conn = CreateConnection();
            await conn.OpenAsync();
            using DbTransaction tx = await conn.BeginTransactionAsync();
            try
            {
                var parameters = new DynamicParameters();
                parameters.Add("@CustomerGUID", customerGUID);
                parameters.Add("@CharName", characterName);

                CharNameLockRow character = await conn.QuerySingleOrDefaultAsync<CharNameLockRow>(
                    PlayerShopQueries.LockCharacterByNameForUpdate,
                    parameters,
                    transaction: tx, commandType: CommandType.Text);

                if (character == null)
                {
                    await tx.RollbackAsync();
                    return CharacterDataFail("bad_request");
                }

                // Read under the row lock, so a retry that races its own first attempt waits for it and replays it.
                OperationResultView recorded = await conn.QuerySingleOrDefaultAsync<OperationResultView>(
                    PlayerShopQueries.GetOperation,
                    new { OperationId = operationId, CustomerGUID = customerGUID },
                    transaction: tx, commandType: CommandType.Text);
                if (recorded != null)
                {
                    await tx.RollbackAsync();
                    return recorded.OpType == RewardClaimOpType && !string.IsNullOrEmpty(recorded.ResultJson)
                        ? JsonSerializer.Deserialize<UpdateCharacterDataResponse>(recorded.ResultJson)
                        : CharacterDataFail("bad_request");
                }

                if (await IsStaleOwnerUnderLock(conn, tx, customerGUID, character.CharacterID, ownerToken))
                {
                    await tx.RollbackAsync();
                    return CharacterDataFail("stale_owner");
                }

                // The quest rows are ordered like any other quest save of this token, so a claim from a token claimed
                // with SequencedSaves must carry a SaveSequence, or nothing is written.
                SaveOrder questOrder = await SaveOrderForTokenUnderLock(conn, tx, customerGUID, character.CharacterID, ownerToken, saveOrder, saveSeq);
                if (questOrder == null)
                {
                    await tx.RollbackAsync();
                    return CharacterDataFail("save_sequence_required");
                }

                if (!expectedRevision.HasValue)
                {
                    await tx.RollbackAsync();
                    return CharacterDataFail("revision_required");
                }

                // The quests have their own order: a newer combined save whose bag was refused has stored its quests
                // but not its bag, so the bag order alone would let this claim put them back. For a token claimed with
                // SequencedSaves that order is SaveSequence, per quest row, checked when the rows are written below
                // ("quest_superseded"); the bag SaveSeq orders only its bag.
                SaveOrderRow storedOrder = await ReadSaveOrder(conn, tx, customerGUID, character.CharacterID, saveSeq);
                if (SupersedingBag(storedOrder, ownerToken, saveSeq).HasValue
                    || (!questOrder.Sequenced && SupersedingProgress(storedOrder, ownerToken, saveSeq).HasValue))
                {
                    await tx.RollbackAsync();
                    return CharacterDataFail("superseded");
                }

                if (expectedRevision.Value != character.EconomyRevision)
                {
                    await tx.RollbackAsync();
                    UpdateCharacterDataResponse stale = CharacterDataFail("stale_revision");
                    stale.NewEconomyRevision = character.EconomyRevision;
                    return stale;
                }

                (int charInventoryID, string inventoryRefusal) = await SingleCharInventoryID(conn, tx, parameters);
                if (inventoryRefusal != null)
                {
                    await tx.RollbackAsync();
                    return CharacterDataFail(inventoryRefusal);
                }

                await tx.SaveAsync(RewardClaimWrites);
                await InventoryItemsWriter.ReplaceItems(conn, tx, customerGUID, charInventoryID, updateCharacterInventory);
                await StoreSaveSeq(conn, tx, customerGUID, character.CharacterID, ownerToken, saveSeq);
                long newRevision = await conn.ExecuteScalarAsync<long>(PlayerShopQueries.BumpRevisionByName,
                    parameters,
                    transaction: tx, commandType: CommandType.Text);

                // The quest rows are part of the claim: if a newer save of this token already wrote any of them, the
                // claim's journal entry would not be stored, so the whole claim is refused and none of it is written.
                // Only the refusal is, under the OperationId: if the reply is lost the zone server sends the same body
                // again, and that retry is received after the save that refused it, so ordered by receipt it would win
                // and put its older journal back. The other refusals need no record: sent again they are decided on the
                // stored revision and SaveSeq, not on when they were received.
                if (await UpsertQuests(conn, tx, customerGUID, character.CharacterID, characterName, updateCharacterQuests, ownerToken, questOrder) > 0)
                {
                    await tx.RollbackAsync(RewardClaimWrites);
                    UpdateCharacterDataResponse refusal = CharacterDataFail("quest_superseded");
                    await conn.ExecuteAsync(PlayerShopQueries.InsertRefusedOperation,
                        new
                        {
                            OperationId = operationId,
                            CustomerGUID = customerGUID,
                            OpType = RewardClaimOpType,
                            ResultJson = JsonSerializer.Serialize(refusal)
                        },
                        transaction: tx, commandType: CommandType.Text);
                    await tx.CommitAsync();
                    return refusal;
                }
                await StoreQuestClaimSaveSeq(conn, tx, customerGUID, character.CharacterID, ownerToken, saveSeq, updateCharacterQuests);

                await conn.ExecuteAsync(PostgresQueries.AddOrUpdateCharacterCustomDataField,
                    new
                    {
                        CustomerGUID = customerGUID,
                        CharacterID = character.CharacterID,
                        CustomFieldName = customFieldName,
                        FieldValue = fieldValue
                    },
                    transaction: tx, commandType: CommandType.Text);

                var result = new UpdateCharacterDataResponse
                {
                    Success = true,
                    ErrorMessage = "",
                    ReasonCode = "",
                    NewEconomyRevision = newRevision,
                    InventorySaveSeq = saveSeq ?? 0
                };
                await conn.ExecuteAsync(PlayerShopQueries.InsertOperation,
                    new
                    {
                        OperationId = operationId,
                        CustomerGUID = customerGUID,
                        OpType = RewardClaimOpType,
                        ResultJson = JsonSerializer.Serialize(result)
                    },
                    transaction: tx, commandType: CommandType.Text);

                await tx.CommitAsync();
                return result;
            }
            catch
            {
                try { await tx.RollbackAsync(); } catch { /* connection already gone */ }
                throw;
            }
        }

        private const string RewardClaimOpType = "RewardClaim";
        // Savepoint before a claim's first write, so a refusal can undo the claim and still be recorded under the row lock.
        private const string RewardClaimWrites = "reward_claim_writes";

        // The CharInventory row a whole-bag save may replace, or the reason code for refusing the save.
        // The bag is loaded (PostgresQueries.GetCharInventoryByCharName) from the items of every CharInventory
        // row the character has, but a save replaces one row's items. With two rows, the save
        // would write both rows' items into one and keep the other row's originals, so they would load twice
        // at the next login. Until load and save are scoped per CharInventoryID (a storage inventory, for
        // example), a character with more than one row is refused.
        private static async Task<(int CharInventoryID, string Refusal)> SingleCharInventoryID(DbConnection conn, DbTransaction tx,
            DynamicParameters charNameParameters)
        {
            List<int> inventoryIDs = (await conn.QueryAsync<int>(GenericQueries.GetCharInventoryIDByCharName,
                charNameParameters,
                transaction: tx, commandType: CommandType.Text)).AsList();

            return inventoryIDs.Count switch
            {
                0 => (0, "no_inventory"),
                1 => (inventoryIDs[0], null),
                _ => (0, "multiple_inventories")
            };
        }

        private static UpdateCharacterDataResponse CharacterDataFail(string reasonCode) =>
            new UpdateCharacterDataResponse
            {
                Success = false,
                ErrorMessage = reasonCode,
                ReasonCode = reasonCode
            };

        private static UpdateCharacterInventoryResponse InventoryFail(string reasonCode, long revision = 0) =>
            new UpdateCharacterInventoryResponse
            {
                Success = false,
                ErrorMessage = reasonCode,
                ReasonCode = reasonCode,
                NewEconomyRevision = revision
            };

        public async Task<UpdateCharacterCurrencyResponse> UpdateCharacterCurrency(Guid customerGUID, string characterName, int gold, Guid? ownerToken, long? expectedRevision = null)
        {
            // Participate in the economy-revision protocol instead of a blind overwrite: lock the
            // character row (serializing with shop Purchase/ClaimEscrow, which also FOR UPDATE the
            // row) and bump EconomyRevision on write, so a concurrent shop op detects this
            // out-of-band gold write via its optimistic guard rather than silently reading a
            // clobbered wallet. The new revision is returned to the zone server, which resyncs its
            // cached revision from it — without that resync every later shop op is stale_revision.
            using DbConnection conn = CreateConnection();
            conn.Open();
            using DbTransaction transaction = conn.BeginTransaction();
            try
            {
                var parameters = new DynamicParameters();
                parameters.Add("@CustomerGUID", customerGUID);
                parameters.Add("@CharName", characterName);
                parameters.Add("@Gold", gold);

                CharNameLockRow character = await conn.QuerySingleOrDefaultAsync<CharNameLockRow>(
                    PlayerShopQueries.LockCharacterByNameForUpdate,
                    parameters,
                    transaction: transaction, commandType: CommandType.Text);

                if (character == null)
                {
                    transaction.Rollback();
                    return new UpdateCharacterCurrencyResponse
                    {
                        Success = false,
                        ErrorMessage = "Character not found.",
                        ReasonCode = "bad_request"
                    };
                }

                // Same owner re-check as UpdateCharacterInventory, and the same reply as the controller's check.
                if (await IsStaleOwnerUnderLock(conn, transaction, customerGUID, character.CharacterID, ownerToken))
                {
                    transaction.Rollback();
                    return new UpdateCharacterCurrencyResponse
                    {
                        Success = false,
                        ErrorMessage = "stale_owner",
                        ReasonCode = "stale_owner"
                    };
                }

                // Opt-in optimistic guard, same reasoning as UpdateCharacterInventory. This write is
                // absolute, so without the guard a wallet computed before a purchase can be written
                // back over it: a buyer whose Purchase response was lost keeps its pre-purchase gold
                // locally, and the next save — the stale-revision resync or just the periodic
                // currency autosave — refunds the spend while the purchase row stays paid.
                if (expectedRevision.HasValue && expectedRevision.Value != character.EconomyRevision)
                {
                    transaction.Rollback();
                    return new UpdateCharacterCurrencyResponse
                    {
                        Success = true,
                        ReasonCode = "stale_revision",
                        NewEconomyRevision = character.EconomyRevision,
                        AuthoritativeGold = character.Gold
                    };
                }

                long newRevision = await transaction.ExecuteScalarAsync<long>(PlayerShopQueries.SetGoldAndBumpRevisionByName, parameters);
                transaction.Commit();
                return new UpdateCharacterCurrencyResponse
                {
                    Success = true,
                    NewEconomyRevision = newRevision,
                    AuthoritativeGold = gold
                };
            }
            catch
            {
                transaction.Rollback();
                throw;
            }
        }

        // No economy-revision check here: ClassID is not currency and is not read-modify-write.
        public Task<string> UpdateCharacterClass(Guid customerGUID, string characterName, string className, Guid? ownerToken) =>
            WriteAsCharacterOwner(customerGUID, characterName, ownerToken, null, (conn, tx, characterID) =>
            {
                var parameters = new DynamicParameters();
                parameters.Add("@CustomerGUID", customerGUID);
                parameters.Add("@CharName", characterName);
                parameters.Add("@ClassName", className);

                return conn.ExecuteAsync(GenericQueries.UpdateCharacterClass,
                    parameters,
                    transaction: tx, commandType: CommandType.Text);
            });

        public Task<string> UpdateCharacterAbilities(Guid customerGUID, string charName, string abilitiesJson, Guid? ownerToken, SaveOrder saveOrder = null)
        {
            saveOrder ??= SaveOrder.Now();
            return WriteAsCharacterOwner(customerGUID, charName, ownerToken, null, saveOrder, (conn, tx, characterID, writeOrder) =>
            {
                var p = new DynamicParameters();
                p.Add("@CustomerGUID", customerGUID);
                p.Add("@CharName", charName);
                p.Add("@AbilitiesJson", abilitiesJson);
                AddSaveOrder(p, ownerToken, writeOrder);

                return conn.ExecuteAsync(
                    PostgresQueries.UpsertCharacterAbilitiesJson,
                    p,
                    transaction: tx, commandType: CommandType.Text);
            });
        }

        public Task<string> UpdateCharacterQuests(Guid customerGUID, string characterName, IEnumerable<UpdateCharacterQuest> updateCharacterQuests, Guid? ownerToken,
            int? callerZoneInstanceId = null, SaveOrder saveOrder = null)
        {
            saveOrder ??= SaveOrder.Now();
            return WriteAsCharacterOwner(customerGUID, characterName, ownerToken, callerZoneInstanceId, saveOrder, (conn, tx, characterID, writeOrder) =>
                UpsertQuests(conn, tx, customerGUID, characterID, characterName, updateCharacterQuests, ownerToken, writeOrder));
        }

        // Returns how many of the quests were not written because a newer save already wrote them (SaveOrderSet).
        private static async Task<int> UpsertQuests(DbConnection conn, DbTransaction tx, Guid customerGUID, int characterID, string characterName,
            IEnumerable<UpdateCharacterQuest> updateCharacterQuests, Guid? ownerToken, SaveOrder saveOrder)
        {
            var superseded = new List<string>();
            // A save that lists a quest more than once keeps its last entry for it, as before saves were ordered. Each
            // entry is written with this save's version, and SaveOrderSet writes a key only for a newer version, so
            // without this every entry after the first for a quest would be skipped. Ordinal, like the QuestIDTag key.
            foreach (UpdateCharacterQuest quest in updateCharacterQuests.GroupBy(q => q.QuestIDTag, StringComparer.Ordinal).Select(g => g.Last()))
            {
                var p = new DynamicParameters();
                p.Add("@CustomerGUID", customerGUID);
                p.Add("@CharName", characterName);
                p.Add("@QuestIDTag", quest.QuestIDTag);
                p.Add("@QuestJournalTagContainer", quest.QuestJournalTagContainer);
                p.Add("@CustomData", quest.CustomData);
                AddSaveOrder(p, ownerToken, saveOrder);

                // One row inserted or updated; none when the ON CONFLICT ... WHERE of SaveOrderSet keeps a newer version.
                // The callers hold the character row lock, so the character exists.
                if (await conn.ExecuteAsync(PostgresQueries.UpdateCharacterQuest, p, transaction: tx, commandType: CommandType.Text) == 0)
                {
                    superseded.Add(quest.QuestIDTag);
                }
            }

            if (superseded.Count > 0)
            {
                await RecordSupersededSave(PostgresQueries.RecordSupersededQuestSave, conn, tx, customerGUID, characterID, superseded.ToArray(), ownerToken, saveOrder);
            }

            return superseded.Count;
        }

        public async Task<PartyToSend> CreatePartyOrAddMember(Guid customerGUID, PartyToSend partyRequest, Guid? mutationId = null, Guid? actorRegistration = null, Guid? inviteeRegistration = null, bool requiresFormIntent = false)
        {
            if (partyRequest == null)
            {
                throw new ArgumentNullException(nameof(partyRequest));
            }

            PartyMemberInfo actor = GetActorMember(partyRequest);
            if (actor == null || string.IsNullOrWhiteSpace(actor.CharName))
            {
                throw new InvalidOperationException("A party actor is required.");
            }

            using DbConnection connection = CreateConnection();
            await connection.OpenAsync();
            using IDbTransaction transaction = connection.BeginTransaction();

            try
            {
                Guid partyGuid;
                string actorName = actor.CharName;
                int? actorCharacterId = await GetCharacterId(connection, transaction, customerGUID, null, actorName);
                if (actorCharacterId == null)
                {
                    throw new InvalidOperationException("Party actor character was not found.");
                }

                PartyMemberInfo[] targets = partyRequest.PartyMembers.Where(member =>
                    !string.Equals(member.CharName, actorName, StringComparison.OrdinalIgnoreCase)).ToArray();
                var memberIds = new List<int> { actorCharacterId.Value };
                if (mutationId.HasValue)
                {
                    foreach (PartyMemberInfo member in targets)
                    {
                        int? memberId = await GetCharacterId(connection, transaction, customerGUID, null, member.CharName);
                        if (!memberId.HasValue)
                        {
                            throw new InvalidOperationException("Party member character was not found.");
                        }
                        memberIds.Add(memberId.Value);
                    }

                    await LockPartyMutation(connection, transaction, customerGUID, mutationId.Value);
                    foreach (int memberId in memberIds)
                    {
                        bool? committed = await GetPartyMutationReceipt(connection, transaction, customerGUID, mutationId.Value, memberId);
                        if (committed == true)
                        {
                            transaction.Commit();
                            return null;
                        }
                        if (committed == false)
                        {
                            throw new InvalidOperationException("Party mutation was canceled.");
                        }
                    }
                }

                if (actorRegistration.HasValue)
                {
                    if (!mutationId.HasValue || targets.Length != (inviteeRegistration.HasValue ? 1 : 0))
                    {
                        throw new InvalidOperationException("Party mutation registration is required for each participant.");
                    }

                    foreach (int memberId in memberIds.OrderBy(id => id))
                    {
                        await LockPartyMutationParticipant(connection, transaction, memberId);
                        Guid? current = await ReadPartyMutationRegistration(connection, transaction, customerGUID, memberId);
                        if (current != (memberId == actorCharacterId.Value ? actorRegistration : inviteeRegistration))
                        {
                            throw new InvalidOperationException("A party mutation participant has a newer registration.");
                        }
                    }
                }

                if (partyRequest.PartyAction == PartyAction.MessageTypeCreate)
                {
                    if (requiresFormIntent && await connection.ExecuteAsync(
                        @"DELETE FROM PartyFormCreateIntent
                          WHERE CustomerGUID = @CustomerGUID AND CharacterID = @CharacterID
                            AND MutationId = @MutationId AND RegistrationId = @RegistrationId",
                        new { CustomerGUID = customerGUID, CharacterID = actorCharacterId.Value, MutationId = mutationId, RegistrationId = actorRegistration },
                        transaction) != 1)
                    {
                        throw new InvalidOperationException("Party form create was not prepared.");
                    }

                    int existingPartyCount = await connection.QuerySingleAsync<int>(
                        @"SELECT COUNT(*) FROM PartyMember WHERE CustomerGUID = @CustomerGUID AND CharacterID = @CharacterID",
                        new { CustomerGUID = customerGUID, CharacterID = actorCharacterId.Value },
                        transaction);

                    if (existingPartyCount > 0)
                    {
                        throw new InvalidOperationException("Character is already in a party.");
                    }

                    string partyName = PartyNameGenerator.Normalize(partyRequest.PartyInfo?.PartyName);
                    if (string.IsNullOrWhiteSpace(partyName))
                    {
                        partyName = await GenerateAvailablePartyName(connection, transaction, customerGUID);
                    }
                    else if (!await IsPartyNameAvailable(connection, transaction, customerGUID, partyName))
                    {
                        throw new InvalidOperationException("Party name is already in use.");
                    }

                    string partyDescription = string.IsNullOrWhiteSpace(partyRequest.PartyInfo?.PartyDescription)
                        ? null
                        : partyRequest.PartyInfo.PartyDescription.Trim();

                    int expDistributionMode = partyRequest.PartyInfo?.ExpDistributionMode ?? 0;
                    if (expDistributionMode != 0 && expDistributionMode != 1)
                    {
                        throw new InvalidOperationException("Exp distribution mode must be 0 (Individual) or 1 (Shared).");
                    }

                    int lootDistributionMode = partyRequest.PartyInfo?.LootDistributionMode ?? 0;
                    if (lootDistributionMode < 0 || lootDistributionMode > 3)
                    {
                        throw new InvalidOperationException("Loot distribution mode must be 0 (Individual), 1 (Shared), 2 (Leader), or 3 (Keep valuables).");
                    }

                    var createdParty = await connection.QuerySingleAsync(
                        @"INSERT INTO Party (CustomerGUID, PartyGuid, RaidingParty, PartyName, PartyDescription, ExpDistributionMode, LootDistributionMode)
                        VALUES (@CustomerGUID, gen_random_uuid(), @RaidingParty, @PartyName, @PartyDescription, CAST(@ExpDistributionMode AS SMALLINT), CAST(@LootDistributionMode AS SMALLINT))
                        RETURNING PartyID, PartyGuid",
                        new { CustomerGUID = customerGUID, RaidingParty = partyRequest.PartyInfo?.RaidingParty ?? false, PartyName = partyName, PartyDescription = partyDescription, ExpDistributionMode = expDistributionMode, LootDistributionMode = lootDistributionMode },
                        transaction);

                    int partyId = createdParty.partyid;
                    partyGuid = createdParty.partyguid;

                    await connection.ExecuteAsync(
                        @"INSERT INTO PartyMember (CustomerGUID, PartyID, CharacterID, PartyLeader, PartyRole)
                        VALUES (@CustomerGUID, @PartyID, @CharacterID, TRUE, 2)",
                        new { CustomerGUID = customerGUID, PartyID = partyId, CharacterID = actorCharacterId.Value },
                        transaction);

                    for (int i = 0; i < targets.Length; ++i)
                    {
                        await AddPartyMember(connection, transaction, customerGUID, partyId, targets[i],
                            mutationId.HasValue ? memberIds[i + 1] : null);
                    }

                    IEnumerable<PartyStateRow> createRows = await GetPartyState(connection, transaction, customerGUID, partyGuid);
                    PartyToSend created = BuildPartyToSend(customerGUID, partyRequest.PartyAction, createRows);
                    await RecordPartyMutationCommit(connection, transaction, customerGUID, mutationId, memberIds);
                    transaction.Commit();
                    return created;
                }

                if (partyRequest.PartyInfo == null || !Guid.TryParse(partyRequest.PartyInfo.PartyGuid, out partyGuid))
                {
                    throw new InvalidOperationException("A valid party GUID is required.");
                }

                int? existingPartyId = await LockParty(connection, transaction, customerGUID, partyGuid);
                if (existingPartyId == null)
                {
                    throw new InvalidOperationException("Party was not found.");
                }

                int actorLeaderCount = await connection.QuerySingleAsync<int>(
                    @"SELECT COUNT(*)
                    FROM PartyMember
                    WHERE CustomerGUID = @CustomerGUID AND PartyID = @PartyID AND CharacterID = @CharacterID AND PartyLeader = TRUE",
                    new { CustomerGUID = customerGUID, PartyID = existingPartyId.Value, CharacterID = actorCharacterId.Value },
                    transaction);

                if (actorLeaderCount == 0)
                {
                    throw new InvalidOperationException("Only the party leader can add members.");
                }

                for (int i = 0; i < targets.Length; ++i)
                {
                    await AddPartyMember(connection, transaction, customerGUID, existingPartyId.Value, targets[i],
                        mutationId.HasValue ? memberIds[i + 1] : null);
                }

                IEnumerable<PartyStateRow> addRows = await GetPartyState(connection, transaction, customerGUID, partyGuid);
                PartyToSend response = BuildPartyToSend(customerGUID, partyRequest.PartyAction, addRows);
                await RecordPartyMutationCommit(connection, transaction, customerGUID, mutationId, memberIds);
                transaction.Commit();
                return response;
            }
            catch
            {
                transaction.Rollback();
                throw;
            }
        }

        private static async Task AddPartyMember(DbConnection connection, IDbTransaction transaction, Guid customerGUID, int partyId, PartyMemberInfo member, int? resolvedMemberId)
        {
            int? memberCharacterId = resolvedMemberId ?? await GetCharacterId(connection, transaction, customerGUID, TryParseGuid(member.CharGuid), member.CharName);
            if (memberCharacterId == null)
            {
                throw new InvalidOperationException("Party member character was not found.");
            }

            int? existingMemberPartyId = await connection.QuerySingleOrDefaultAsync<int?>(
                @"SELECT PartyID FROM PartyMember WHERE CustomerGUID = @CustomerGUID AND CharacterID = @CharacterID",
                new { CustomerGUID = customerGUID, CharacterID = memberCharacterId.Value },
                transaction);

            if (existingMemberPartyId != null)
            {
                if (existingMemberPartyId == partyId)
                {
                    return;
                }

                throw new InvalidOperationException("Character is already in another party.");
            }

            var partyCapacity = await connection.QuerySingleAsync(
                @"SELECT COUNT(pm.CharacterID) AS MemberCount, MAX(p.MaxMembers) AS MaxMembers
                FROM Party p
                LEFT JOIN PartyMember pm ON pm.CustomerGUID = p.CustomerGUID AND pm.PartyID = p.PartyID
                WHERE p.CustomerGUID = @CustomerGUID AND p.PartyID = @PartyID",
                new { CustomerGUID = customerGUID, PartyID = partyId },
                transaction);

            int memberCount = Convert.ToInt32(partyCapacity.membercount);
            int maxMembers = Convert.ToInt32(partyCapacity.maxmembers);
            if (memberCount >= maxMembers)
            {
                throw new InvalidOperationException("Party is full.");
            }

            await connection.ExecuteAsync(
                @"INSERT INTO PartyMember (CustomerGUID, PartyID, CharacterID, PartyLeader, PartyRole)
                VALUES (@CustomerGUID, @PartyID, @CharacterID, FALSE, 0)",
                new { CustomerGUID = customerGUID, PartyID = partyId, CharacterID = memberCharacterId.Value },
                transaction);
        }

        public async Task<long> RegisterPartyMutationParticipant(Guid customerGUID, string characterName, Guid registrationId,
            CancellationToken cancellationToken)
        {
            using DbConnection connection = CreateConnection();
            await connection.OpenAsync(cancellationToken);
            using IDbTransaction transaction = connection.BeginTransaction();
            int? characterId = await GetCharacterId(connection, transaction, customerGUID, null, characterName);
            if (!characterId.HasValue)
            {
                throw new InvalidOperationException("Party registration character was not found.");
            }

            await LockPartyMutationParticipant(connection, transaction, characterId.Value, cancellationToken);
            var parameters = new { CustomerGUID = customerGUID, CharacterID = characterId.Value, RegistrationId = registrationId };
            await connection.ExecuteAsync(new CommandDefinition(
                @"INSERT INTO PartyMutationRegistration (CustomerGUID, CharacterID, RegistrationId)
                  VALUES (@CustomerGUID, @CharacterID, @RegistrationId)
                  ON CONFLICT (CustomerGUID, CharacterID, RegistrationId) DO NOTHING",
                parameters, transaction, cancellationToken: cancellationToken));
            long? sequence = await connection.QuerySingleOrDefaultAsync<long?>(new CommandDefinition(
                @"SELECT RegistrationOrder FROM (
                      SELECT RegistrationOrder, RegistrationId FROM PartyMutationRegistration
                      WHERE CustomerGUID = @CustomerGUID AND CharacterID = @CharacterID
                      ORDER BY RegistrationOrder DESC LIMIT 1
                  ) current_registration WHERE RegistrationId = @RegistrationId",
                parameters, transaction, cancellationToken: cancellationToken));
            cancellationToken.ThrowIfCancellationRequested();
            transaction.Commit();
            return sequence ?? 0;
        }

        private static Task LockPartyMutationParticipant(DbConnection connection, IDbTransaction transaction, int characterId,
            CancellationToken cancellationToken = default)
            => connection.ExecuteAsync(new CommandDefinition(
                "SELECT pg_advisory_xact_lock(1346458196, @CharacterID)",
                new { CharacterID = characterId }, transaction, cancellationToken: cancellationToken));

        private static Task<Guid?> ReadPartyMutationRegistration(DbConnection connection, IDbTransaction transaction,
            Guid customerGUID, int characterId)
            => connection.QuerySingleOrDefaultAsync<Guid?>(
                @"SELECT RegistrationId FROM PartyMutationRegistration
                  WHERE CustomerGUID = @CustomerGUID AND CharacterID = @CharacterID
                  ORDER BY RegistrationOrder DESC LIMIT 1",
                new { CustomerGUID = customerGUID, CharacterID = characterId }, transaction);

        public async Task PreparePartyFormCreate(Guid customerGUID, string characterName, Guid registrationId, Guid mutationId)
        {
            using DbConnection connection = CreateConnection();
            await connection.OpenAsync();
            using IDbTransaction transaction = connection.BeginTransaction();
            int characterId = await GetCharacterId(connection, transaction, customerGUID, null, characterName)
                ?? throw new InvalidOperationException("Party character was not found.");

            await LockPartyMutation(connection, transaction, customerGUID, mutationId);
            await LockPartyMutationParticipant(connection, transaction, characterId);
            if (await ReadPartyMutationRegistration(connection, transaction, customerGUID, characterId) != registrationId
                || (await GetPartyMutationReceipt(connection, transaction, customerGUID, mutationId, characterId)).HasValue)
            {
                throw new InvalidOperationException("Party form create is no longer valid.");
            }

            int recorded = await connection.ExecuteAsync(
                @"INSERT INTO PartyFormCreateIntent (CustomerGUID, CharacterID, MutationId, RegistrationId)
                  VALUES (@CustomerGUID, @CharacterID, @MutationId, @RegistrationId)
                  ON CONFLICT (CustomerGUID, CharacterID, MutationId) DO UPDATE SET RegistrationId = EXCLUDED.RegistrationId
                  WHERE PartyFormCreateIntent.RegistrationId = EXCLUDED.RegistrationId",
                new { CustomerGUID = customerGUID, CharacterID = characterId, MutationId = mutationId, RegistrationId = registrationId },
                transaction);
            if (recorded != 1)
            {
                throw new InvalidOperationException("Party form create belongs to another registration.");
            }
            transaction.Commit();
        }

        public async Task<IEnumerable<Guid>> GetCanceledPartyFormCreates(Guid customerGUID, string characterName, Guid registrationId)
        {
            using DbConnection connection = CreateConnection();
            return await connection.QueryAsync<Guid>(
                @"SELECT intent.MutationId
                  FROM PartyFormCreateIntent intent
                  INNER JOIN Characters c ON c.CustomerGUID = intent.CustomerGUID AND c.CharacterID = intent.CharacterID
                  WHERE intent.CustomerGUID = @CustomerGUID AND LOWER(c.CharName) = LOWER(@CharacterName)
                    AND @RegistrationId = (
                        SELECT RegistrationId FROM PartyMutationRegistration
                        WHERE CustomerGUID = intent.CustomerGUID AND CharacterID = intent.CharacterID
                        ORDER BY RegistrationOrder DESC LIMIT 1
                    )
                    AND (intent.RegistrationId <> @RegistrationId OR EXISTS (
                        SELECT 1 FROM PartyMutationReceipt receipt
                        WHERE receipt.CustomerGUID = intent.CustomerGUID AND receipt.CharacterID = intent.CharacterID
                          AND receipt.MutationId = intent.MutationId AND NOT receipt.Committed
                    ))",
                new { CustomerGUID = customerGUID, CharacterName = characterName, RegistrationId = registrationId });
        }

        public async Task AcknowledgePartyFormCancellation(Guid customerGUID, string characterName, Guid registrationId, Guid mutationId)
        {
            using DbConnection connection = CreateConnection();
            await connection.OpenAsync();
            using IDbTransaction transaction = connection.BeginTransaction();
            int characterId = await GetCharacterId(connection, transaction, customerGUID, null, characterName)
                ?? throw new InvalidOperationException("Party character was not found.");

            await LockPartyMutation(connection, transaction, customerGUID, mutationId);
            await LockPartyMutationParticipant(connection, transaction, characterId);
            if (await ReadPartyMutationRegistration(connection, transaction, customerGUID, characterId) != registrationId)
            {
                throw new InvalidOperationException("Party form acknowledgment needs the current registration.");
            }

            bool? committed = await GetPartyMutationReceipt(connection, transaction, customerGUID, mutationId, characterId);
            int removed = await connection.ExecuteAsync(
                @"DELETE FROM PartyFormCreateIntent
                  WHERE CustomerGUID = @CustomerGUID AND CharacterID = @CharacterID AND MutationId = @MutationId
                    AND (RegistrationId <> @RegistrationId OR @Canceled)",
                new { CustomerGUID = customerGUID, CharacterID = characterId, MutationId = mutationId,
                    RegistrationId = registrationId, Canceled = committed == false }, transaction);
            if (removed == 1 && !committed.HasValue)
            {
                await RecordPartyMutationReceipt(connection, transaction, customerGUID, mutationId, characterId, false);
            }
            transaction.Commit();
        }

        public async Task<bool> ResolvePartyMutation(Guid customerGUID, Guid mutationId, string characterName)
        {
            using DbConnection connection = CreateConnection();
            await connection.OpenAsync();
            using IDbTransaction transaction = connection.BeginTransaction();
            int? characterId = await GetCharacterId(connection, transaction, customerGUID, null, characterName);
            if (!characterId.HasValue)
            {
                throw new InvalidOperationException("Party character was not found.");
            }

            await LockPartyMutation(connection, transaction, customerGUID, mutationId);
            bool? committed = await GetPartyMutationReceipt(connection, transaction, customerGUID, mutationId, characterId.Value);
            if (!committed.HasValue)
            {
                await RecordPartyMutationReceipt(connection, transaction, customerGUID, mutationId, characterId.Value, false);
            }

            transaction.Commit();
            return committed == true;
        }

        private static Task LockPartyMutation(DbConnection connection, IDbTransaction transaction, Guid customerGUID, Guid mutationId)
            => connection.ExecuteAsync("SELECT pg_advisory_xact_lock(hashtextextended(@LockKey, 0))",
                new { LockKey = $"party-mutation:{customerGUID:D}:{mutationId:D}" }, transaction);

        private static Task<bool?> GetPartyMutationReceipt(DbConnection connection, IDbTransaction transaction,
            Guid customerGUID, Guid mutationId, int characterId)
            => connection.QuerySingleOrDefaultAsync<bool?>(
                @"SELECT Committed FROM PartyMutationReceipt
                  WHERE CustomerGUID = @CustomerGUID AND MutationId = @MutationId AND CharacterID = @CharacterID",
                new { CustomerGUID = customerGUID, MutationId = mutationId, CharacterID = characterId }, transaction);

        private static Task RecordPartyMutationReceipt(DbConnection connection, IDbTransaction transaction,
            Guid customerGUID, Guid mutationId, int characterId, bool committed)
            => connection.ExecuteAsync(
                @"INSERT INTO PartyMutationReceipt (CustomerGUID, MutationId, CharacterID, Committed)
                  VALUES (@CustomerGUID, @MutationId, @CharacterID, @Committed)",
                new { CustomerGUID = customerGUID, MutationId = mutationId, CharacterID = characterId, Committed = committed }, transaction);

        private static async Task RecordPartyMutationCommit(DbConnection connection, IDbTransaction transaction,
            Guid customerGUID, Guid? mutationId, IEnumerable<int> memberIds)
        {
            if (mutationId.HasValue)
            {
                foreach (int memberId in memberIds)
                {
                    await RecordPartyMutationReceipt(connection, transaction, customerGUID, mutationId.Value, memberId, true);
                }
            }
        }

        public async Task<PartyToSend> GetInitialPartySettings(Guid customerGUID, string charName)
        {
            using DbConnection connection = CreateConnection();

            IEnumerable<PartyStateRow> rows = await connection.QueryAsync<PartyStateRow>(
                @"SELECT
                    p.PartyGuid::TEXT AS PartyGuid,
                    p.RaidingParty AS RaidingParty,
                    p.PartyName AS PartyName,
                    p.PartyDescription AS PartyDescription,
                    p.ExpDistributionMode AS ExpDistributionMode,
                    p.LootDistributionMode AS LootDistributionMode,
                    c.CharGuid::TEXT AS CharGuid,
                    c.CharName::TEXT AS CharName,
                    pm.PartyLeader AS PartyLeader
                FROM PartyMember actorPm
                INNER JOIN Characters actor ON actor.CustomerGUID = actorPm.CustomerGUID AND actor.CharacterID = actorPm.CharacterID
                INNER JOIN Party p ON p.CustomerGUID = actorPm.CustomerGUID AND p.PartyID = actorPm.PartyID
                INNER JOIN PartyMember pm ON pm.CustomerGUID = p.CustomerGUID AND pm.PartyID = p.PartyID
                INNER JOIN Characters c ON c.CustomerGUID = pm.CustomerGUID AND c.CharacterID = pm.CharacterID
                WHERE actorPm.CustomerGUID = @CustomerGUID AND actor.CharName = @CharName
                ORDER BY pm.PartyLeader DESC, c.CharName",
                new
                {
                    CustomerGUID = customerGUID,
                    CharName = charName
                },
                commandType: CommandType.Text);

            return BuildPartyToSend(customerGUID, PartyAction.MessageTypeCreate, rows);
        }

        public async Task<PartyToSend> LeaveParty(Guid customerGUID, PartyToSend partyRequest)
        {
            if (partyRequest == null)
            {
                throw new ArgumentNullException(nameof(partyRequest));
            }

            if (partyRequest.PartyInfo == null || !Guid.TryParse(partyRequest.PartyInfo.PartyGuid, out Guid partyGuid))
            {
                throw new InvalidOperationException("A valid party GUID is required.");
            }

            PartyMemberInfo actor = partyRequest.PartyAction switch
            {
                PartyAction.MessageTypeKick or PartyAction.MessageTypeDismiss => partyRequest.PartyMembers.FirstOrDefault(member => member.PartyLeader),
                PartyAction.MessageTypeLeave when partyRequest.PartyMembers.Count == 1 => partyRequest.PartyMembers[0],
                PartyAction.MessageTypeLeave => throw new InvalidOperationException("Leave requires exactly the leaving member."),
                _ => GetActorMember(partyRequest)
            };
            if (actor == null || string.IsNullOrWhiteSpace(actor.CharName))
            {
                throw new InvalidOperationException("A party actor is required.");
            }

            using DbConnection connection = CreateConnection();
            await connection.OpenAsync();
            using IDbTransaction transaction = connection.BeginTransaction();

            try
            {
                int? partyId = await LockParty(connection, transaction, customerGUID, partyGuid);
                if (partyId == null)
                {
                    throw new InvalidOperationException("Party was not found.");
                }

                int? actorCharacterId = await GetCharacterId(connection, transaction, customerGUID, null, actor.CharName);
                if (actorCharacterId == null)
                {
                    throw new InvalidOperationException("Party actor character was not found.");
                }

                bool actorIsLeader = await connection.QuerySingleAsync<bool>(
                    @"SELECT EXISTS (
                        SELECT 1 FROM PartyMember
                        WHERE CustomerGUID = @CustomerGUID AND PartyID = @PartyID AND CharacterID = @CharacterID AND PartyLeader = TRUE
                    )",
                    new { CustomerGUID = customerGUID, PartyID = partyId.Value, CharacterID = actorCharacterId.Value },
                    transaction);

                if (partyRequest.PartyAction == PartyAction.MessageTypeDismiss)
                {
                    if (!actorIsLeader)
                    {
                        throw new InvalidOperationException("Only the party leader can disband the party.");
                    }

                    IEnumerable<PartyStateRow> disbandRows = await GetPartyState(connection, transaction, customerGUID, partyGuid);
                    await connection.ExecuteAsync("DELETE FROM PartyMember WHERE CustomerGUID = @CustomerGUID AND PartyID = @PartyID",
                        new { CustomerGUID = customerGUID, PartyID = partyId.Value }, transaction);
                    await connection.ExecuteAsync("DELETE FROM Party WHERE CustomerGUID = @CustomerGUID AND PartyID = @PartyID",
                        new { CustomerGUID = customerGUID, PartyID = partyId.Value }, transaction);
                    transaction.Commit();
                    return BuildPartyToSend(customerGUID, partyRequest.PartyAction, disbandRows);
                }

                IEnumerable<PartyMemberInfo> membersToRemove = partyRequest.PartyAction switch
                {
                    PartyAction.MessageTypeKick => partyRequest.PartyMembers.Where(member => !member.PartyLeader),
                    PartyAction.MessageTypeLeave => new[] { actor },
                    _ => partyRequest.PartyMembers
                };

                IEnumerable<PartyStateRow> rows = Enumerable.Empty<PartyStateRow>();
                foreach (PartyMemberInfo member in membersToRemove)
                {
                    if (string.IsNullOrWhiteSpace(member.CharName))
                    {
                        continue;
                    }

                    int? memberCharacterId = partyRequest.PartyAction == PartyAction.MessageTypeLeave
                        ? actorCharacterId
                        : await GetCharacterId(connection, transaction, customerGUID, TryParseGuid(member.CharGuid), member.CharName);
                    if (memberCharacterId == null)
                    {
                        throw new InvalidOperationException("Party member character was not found.");
                    }

                    if (partyRequest.PartyAction == PartyAction.MessageTypeKick && !actorIsLeader)
                    {
                        throw new InvalidOperationException("Only the party leader can remove other members.");
                    }

                    bool removedMemberWasLeader = await connection.QuerySingleAsync<bool>(
                        @"SELECT COALESCE((
                            SELECT PartyLeader FROM PartyMember
                            WHERE CustomerGUID = @CustomerGUID AND PartyID = @PartyID AND CharacterID = @CharacterID
                        ), FALSE)",
                        new { CustomerGUID = customerGUID, PartyID = partyId.Value, CharacterID = memberCharacterId.Value },
                        transaction);

                    await connection.ExecuteAsync(
                        @"DELETE FROM PartyMember
                        WHERE CustomerGUID = @CustomerGUID AND PartyID = @PartyID AND CharacterID = @CharacterID",
                        new { CustomerGUID = customerGUID, PartyID = partyId.Value, CharacterID = memberCharacterId.Value },
                        transaction);

                    int remainingCount = await connection.QuerySingleAsync<int>(
                        "SELECT COUNT(*) FROM PartyMember WHERE CustomerGUID = @CustomerGUID AND PartyID = @PartyID",
                        new { CustomerGUID = customerGUID, PartyID = partyId.Value },
                        transaction);

                    if (remainingCount == 0)
                    {
                        await connection.ExecuteAsync("DELETE FROM Party WHERE CustomerGUID = @CustomerGUID AND PartyID = @PartyID",
                            new { CustomerGUID = customerGUID, PartyID = partyId.Value }, transaction);
                        rows = Enumerable.Empty<PartyStateRow>();
                        continue;
                    }

                    if (removedMemberWasLeader)
                    {
                        int nextLeaderId = await connection.QuerySingleAsync<int>(
                            @"SELECT CharacterID
                            FROM PartyMember
                            WHERE CustomerGUID = @CustomerGUID AND PartyID = @PartyID
                            ORDER BY CharacterID
                            LIMIT 1",
                            new { CustomerGUID = customerGUID, PartyID = partyId.Value },
                            transaction);

                        await connection.ExecuteAsync(
                            @"UPDATE PartyMember
                            SET PartyLeader = CharacterID = @NextLeaderID,
                                PartyRole = CASE WHEN CharacterID = @NextLeaderID THEN 2 ELSE 0 END
                            WHERE CustomerGUID = @CustomerGUID AND PartyID = @PartyID",
                            new { CustomerGUID = customerGUID, PartyID = partyId.Value, NextLeaderID = nextLeaderId },
                            transaction);
                    }

                    rows = await GetPartyState(connection, transaction, customerGUID, partyGuid);
                }

                transaction.Commit();
                return BuildPartyToSend(customerGUID, partyRequest.PartyAction, rows);
            }
            catch
            {
                transaction.Rollback();
                throw;
            }
        }

        public async Task<PartyToSend> ChangePartyLeader(Guid customerGUID, PartyToSend partyRequest)
        {
            if (partyRequest == null)
            {
                throw new ArgumentNullException(nameof(partyRequest));
            }

            if (partyRequest.PartyInfo == null || !Guid.TryParse(partyRequest.PartyInfo.PartyGuid, out Guid partyGuid))
            {
                throw new InvalidOperationException("A valid party GUID is required.");
            }

            PartyMemberInfo actor = partyRequest.PartyMembers.FirstOrDefault(member => member.PartyLeader);
            PartyMemberInfo newLeader = partyRequest.PartyMembers.FirstOrDefault(member => !member.PartyLeader) ?? partyRequest.PartyMembers.FirstOrDefault();

            if (actor == null || newLeader == null || string.IsNullOrWhiteSpace(actor.CharName) || string.IsNullOrWhiteSpace(newLeader.CharName))
            {
                throw new InvalidOperationException("Current leader and new leader are required.");
            }

            using DbConnection connection = CreateConnection();
            await connection.OpenAsync();
            using IDbTransaction transaction = connection.BeginTransaction();

            try
            {
                int? partyId = await LockParty(connection, transaction, customerGUID, partyGuid);
                if (partyId == null)
                {
                    throw new InvalidOperationException("Party was not found.");
                }

                int? actorCharacterId = await GetCharacterId(connection, transaction, customerGUID, null, actor.CharName);
                int? newLeaderCharacterId = await GetCharacterId(connection, transaction, customerGUID, TryParseGuid(newLeader.CharGuid), newLeader.CharName);

                if (actorCharacterId == null || newLeaderCharacterId == null)
                {
                    throw new InvalidOperationException("Current leader and new leader are required.");
                }

                bool actorIsLeader = await connection.QuerySingleAsync<bool>(
                    @"SELECT EXISTS (
                        SELECT 1 FROM PartyMember
                        WHERE CustomerGUID = @CustomerGUID AND PartyID = @PartyID AND CharacterID = @CharacterID AND PartyLeader = TRUE
                    )",
                    new { CustomerGUID = customerGUID, PartyID = partyId.Value, CharacterID = actorCharacterId.Value },
                    transaction);

                if (!actorIsLeader)
                {
                    throw new InvalidOperationException("Only the party leader can change party leader.");
                }

                bool newLeaderInParty = await connection.QuerySingleAsync<bool>(
                    @"SELECT EXISTS (
                        SELECT 1 FROM PartyMember
                        WHERE CustomerGUID = @CustomerGUID AND PartyID = @PartyID AND CharacterID = @CharacterID
                    )",
                    new { CustomerGUID = customerGUID, PartyID = partyId.Value, CharacterID = newLeaderCharacterId.Value },
                    transaction);

                if (!newLeaderInParty)
                {
                    throw new InvalidOperationException("New party leader is not in this party.");
                }

                await connection.ExecuteAsync(
                    @"UPDATE PartyMember
                    SET PartyLeader = CharacterID = @NewLeaderID,
                        PartyRole = CASE WHEN CharacterID = @NewLeaderID THEN 2 ELSE 0 END
                    WHERE CustomerGUID = @CustomerGUID AND PartyID = @PartyID",
                    new { CustomerGUID = customerGUID, PartyID = partyId.Value, NewLeaderID = newLeaderCharacterId.Value },
                    transaction);

                IEnumerable<PartyStateRow> rows = await GetPartyState(connection, transaction, customerGUID, partyGuid);
                transaction.Commit();
                return BuildPartyToSend(customerGUID, partyRequest.PartyAction, rows);
            }
            catch
            {
                transaction.Rollback();
                throw;
            }
        }

        public async Task<bool> IsPartyNameAvailable(Guid customerGUID, string partyName)
        {
            using DbConnection connection = CreateConnection();
            await connection.OpenAsync();
            return await IsPartyNameAvailable(connection, null, customerGUID, partyName);
        }

        public async Task<string> GenerateAvailablePartyName(Guid customerGUID)
        {
            using DbConnection connection = CreateConnection();
            await connection.OpenAsync();
            return await GenerateAvailablePartyName(connection, null, customerGUID);
        }

        public async Task<PartyToSend> UpdatePartyName(Guid customerGUID, Guid partyGuid, string actorCharName, string actorCharGuid, string partyName)
        {
            if (partyGuid == Guid.Empty)
            {
                throw new InvalidOperationException("A valid party GUID is required.");
            }

            if (string.IsNullOrWhiteSpace(actorCharName) && string.IsNullOrWhiteSpace(actorCharGuid))
            {
                throw new InvalidOperationException("An acting character is required.");
            }

            string normalizedPartyName = PartyNameGenerator.Normalize(partyName);
            if (!PartyNameGenerator.IsValid(normalizedPartyName))
            {
                throw new InvalidOperationException($"Party name must be 1 to {PartyNameGenerator.MaxPartyNameLength} characters.");
            }

            using DbConnection connection = CreateConnection();
            await connection.OpenAsync();
            using IDbTransaction transaction = connection.BeginTransaction();

            try
            {
                int? partyId = await LockParty(connection, transaction, customerGUID, partyGuid);
                if (partyId == null)
                {
                    throw new InvalidOperationException("Party was not found.");
                }

                Guid? actorGuid = string.IsNullOrWhiteSpace(actorCharName) ? TryParseGuid(actorCharGuid) : null;
                int? actorCharacterId = await GetCharacterId(connection, transaction, customerGUID, actorGuid, actorCharName);
                if (actorCharacterId == null)
                {
                    throw new InvalidOperationException("Party actor character was not found.");
                }

                bool actorIsLeader = await connection.QuerySingleAsync<bool>(
                    @"SELECT EXISTS (
                        SELECT 1
                        FROM PartyMember
                        WHERE CustomerGUID = @CustomerGUID
                            AND PartyID = @PartyID
                            AND CharacterID = @CharacterID
                            AND PartyLeader = TRUE
                    )",
                    new { CustomerGUID = customerGUID, PartyID = partyId.Value, CharacterID = actorCharacterId.Value },
                    transaction);

                if (!actorIsLeader)
                {
                    throw new InvalidOperationException("Only the party leader can rename the party.");
                }

                if (!await IsPartyNameAvailable(connection, transaction, customerGUID, normalizedPartyName, partyId.Value))
                {
                    throw new InvalidOperationException("Party name is already in use.");
                }

                await connection.ExecuteAsync(
                    @"UPDATE Party
                    SET PartyName = @PartyName,
                        UpdatedAt = CURRENT_TIMESTAMP
                    WHERE CustomerGUID = @CustomerGUID AND PartyID = @PartyID",
                    new { CustomerGUID = customerGUID, PartyID = partyId.Value, PartyName = normalizedPartyName },
                    transaction);

                IEnumerable<PartyStateRow> rows = await GetPartyState(connection, transaction, customerGUID, partyGuid);
                transaction.Commit();
                return BuildPartyToSend(customerGUID, PartyAction.MessageTypeUpdateInfo, rows);
            }
            catch
            {
                transaction.Rollback();
                throw;
            }
        }

        public async Task<PartyToSend> UpdatePartyDescription(Guid customerGUID, Guid partyGuid, string actorCharName, string actorCharGuid, string partyDescription)
        {
            if (partyGuid == Guid.Empty)
            {
                throw new InvalidOperationException("A valid party GUID is required.");
            }

            if (string.IsNullOrWhiteSpace(actorCharName) && string.IsNullOrWhiteSpace(actorCharGuid))
            {
                throw new InvalidOperationException("An acting character is required.");
            }

            using DbConnection connection = CreateConnection();
            await connection.OpenAsync();
            using IDbTransaction transaction = connection.BeginTransaction();

            try
            {
                int? partyId = await LockParty(connection, transaction, customerGUID, partyGuid);
                if (partyId == null)
                {
                    throw new InvalidOperationException("Party was not found.");
                }

                int? actorCharacterId = await GetCharacterId(connection, transaction, customerGUID, TryParseGuid(actorCharGuid), actorCharName);
                if (actorCharacterId == null)
                {
                    throw new InvalidOperationException("Party actor character was not found.");
                }

                bool actorIsLeader = await connection.QuerySingleAsync<bool>(
                    @"SELECT EXISTS (
                        SELECT 1
                        FROM PartyMember
                        WHERE CustomerGUID = @CustomerGUID
                            AND PartyID = @PartyID
                            AND CharacterID = @CharacterID
                            AND PartyLeader = TRUE
                    )",
                    new { CustomerGUID = customerGUID, PartyID = partyId.Value, CharacterID = actorCharacterId.Value },
                    transaction);

                if (!actorIsLeader)
                {
                    throw new InvalidOperationException("Only the party leader can update party description.");
                }

                string normalizedDescription = string.IsNullOrWhiteSpace(partyDescription)
                    ? null
                    : partyDescription.Trim();

                await connection.ExecuteAsync(
                    @"UPDATE Party
                    SET PartyDescription = @PartyDescription,
                        UpdatedAt = CURRENT_TIMESTAMP
                    WHERE CustomerGUID = @CustomerGUID AND PartyID = @PartyID",
                    new { CustomerGUID = customerGUID, PartyID = partyId.Value, PartyDescription = normalizedDescription },
                    transaction);

                IEnumerable<PartyStateRow> rows = await GetPartyState(connection, transaction, customerGUID, partyGuid);
                transaction.Commit();
                return BuildPartyToSend(customerGUID, PartyAction.MessageTypeUpdateInfo, rows);
            }
            catch
            {
                transaction.Rollback();
                throw;
            }
        }

        public async Task<PartyToSend> UpdatePartyExpDistribution(Guid customerGUID, Guid partyGuid, string actorCharName, string actorCharGuid, int expDistributionMode)
        {
            if (partyGuid == Guid.Empty)
            {
                throw new InvalidOperationException("A valid party GUID is required.");
            }

            if (string.IsNullOrWhiteSpace(actorCharName) && string.IsNullOrWhiteSpace(actorCharGuid))
            {
                throw new InvalidOperationException("An acting character is required.");
            }

            if (expDistributionMode != 0 && expDistributionMode != 1)
            {
                throw new InvalidOperationException("Exp distribution mode must be 0 (Individual) or 1 (Shared).");
            }

            using DbConnection connection = CreateConnection();
            await connection.OpenAsync();
            using IDbTransaction transaction = connection.BeginTransaction();

            try
            {
                int? partyId = await LockParty(connection, transaction, customerGUID, partyGuid);
                if (partyId == null)
                {
                    throw new InvalidOperationException("Party was not found.");
                }

                int? actorCharacterId = await GetCharacterId(connection, transaction, customerGUID, TryParseGuid(actorCharGuid), actorCharName);
                if (actorCharacterId == null)
                {
                    throw new InvalidOperationException("Party actor character was not found.");
                }

                bool actorIsLeader = await connection.QuerySingleAsync<bool>(
                    @"SELECT EXISTS (
                        SELECT 1
                        FROM PartyMember
                        WHERE CustomerGUID = @CustomerGUID
                            AND PartyID = @PartyID
                            AND CharacterID = @CharacterID
                            AND PartyLeader = TRUE
                    )",
                    new { CustomerGUID = customerGUID, PartyID = partyId.Value, CharacterID = actorCharacterId.Value },
                    transaction);

                if (!actorIsLeader)
                {
                    throw new InvalidOperationException("Only the party leader can update exp distribution.");
                }

                await connection.ExecuteAsync(
                    @"UPDATE Party
                    SET ExpDistributionMode = CAST(@ExpDistributionMode AS SMALLINT),
                        UpdatedAt = CURRENT_TIMESTAMP
                    WHERE CustomerGUID = @CustomerGUID AND PartyID = @PartyID",
                    new { CustomerGUID = customerGUID, PartyID = partyId.Value, ExpDistributionMode = expDistributionMode },
                    transaction);

                IEnumerable<PartyStateRow> rows = await GetPartyState(connection, transaction, customerGUID, partyGuid);
                transaction.Commit();
                return BuildPartyToSend(customerGUID, PartyAction.MessageTypeUpdateInfo, rows);
            }
            catch
            {
                transaction.Rollback();
                throw;
            }
        }

        public async Task<PartyToSend> UpdatePartyLootDistribution(Guid customerGUID, Guid partyGuid, string actorCharName, string actorCharGuid, int lootDistributionMode)
        {
            if (partyGuid == Guid.Empty)
            {
                throw new InvalidOperationException("A valid party GUID is required.");
            }

            if (string.IsNullOrWhiteSpace(actorCharName) && string.IsNullOrWhiteSpace(actorCharGuid))
            {
                throw new InvalidOperationException("An acting character is required.");
            }

            if (lootDistributionMode < 0 || lootDistributionMode > 3)
            {
                throw new InvalidOperationException("Loot distribution mode must be 0 (Individual), 1 (Shared), 2 (Leader), or 3 (Keep valuables).");
            }

            using DbConnection connection = CreateConnection();
            await connection.OpenAsync();
            using IDbTransaction transaction = connection.BeginTransaction();

            try
            {
                int? partyId = await LockParty(connection, transaction, customerGUID, partyGuid);
                if (partyId == null)
                {
                    throw new InvalidOperationException("Party was not found.");
                }

                int? actorCharacterId = await GetCharacterId(connection, transaction, customerGUID, TryParseGuid(actorCharGuid), actorCharName);
                if (actorCharacterId == null)
                {
                    throw new InvalidOperationException("Party actor character was not found.");
                }

                bool actorIsLeader = await connection.QuerySingleAsync<bool>(
                    @"SELECT EXISTS (
                        SELECT 1
                        FROM PartyMember
                        WHERE CustomerGUID = @CustomerGUID
                            AND PartyID = @PartyID
                            AND CharacterID = @CharacterID
                            AND PartyLeader = TRUE
                    )",
                    new { CustomerGUID = customerGUID, PartyID = partyId.Value, CharacterID = actorCharacterId.Value },
                    transaction);

                if (!actorIsLeader)
                {
                    throw new InvalidOperationException("Only the party leader can update loot distribution.");
                }

                await connection.ExecuteAsync(
                    @"UPDATE Party
                    SET LootDistributionMode = CAST(@LootDistributionMode AS SMALLINT),
                        UpdatedAt = CURRENT_TIMESTAMP
                    WHERE CustomerGUID = @CustomerGUID AND PartyID = @PartyID",
                    new { CustomerGUID = customerGUID, PartyID = partyId.Value, LootDistributionMode = lootDistributionMode },
                    transaction);

                IEnumerable<PartyStateRow> rows = await GetPartyState(connection, transaction, customerGUID, partyGuid);
                transaction.Commit();
                return BuildPartyToSend(customerGUID, PartyAction.MessageTypeUpdateInfo, rows);
            }
            catch
            {
                transaction.Rollback();
                throw;
            }
        }

        public async Task<GuildToSend> CreateGuildOrAddMember(Guid customerGUID, GuildToSend guildRequest)
        {
            try
            {
                using (Connection)
                {
                    var p = new DynamicParameters();
                    p.Add("@CustomerGUID", customerGUID);
                    p.Add("@GuildName", guildRequest.GuildInfo.GuildName);

                    if (guildRequest.GuildAction == GuildAction.MessageTypeCreate)
                    {
                        
                        guildRequest.GuildInfo = await Connection.QuerySingleAsync<GuildInfo>("AddNewGuild",
                        p,
                        commandType: CommandType.StoredProcedure);
                        
                    }
                    
                    p.Add("@GuildGuid", Guid.Parse(guildRequest.GuildInfo.GuildGuid));

                    IEnumerable<GuildMemberInfo> guildMembersToAdd = guildRequest.GuildMembers.Clone();
                    guildRequest.GuildMembers.Clear();
                    GuildMemberInfo LastGuildMember = guildMembersToAdd.LastOrDefault();
                    foreach (GuildMemberInfo guildMember in guildMembersToAdd)
                    {
                        p.Add("@CharacterName", guildMember.CharName);
                        p.Add("@CharacterGUID", Guid.Parse(guildMember.CharGuid));
                        p.Add("@GuildRank", guildMember.GuildRank);

                        if(guildMember.Equals(LastGuildMember))
                        {
                            guildRequest.GuildMembers.Add(await Connection.QueryAsync<GuildMemberInfo>("AddNewGuildMember",
                            p,
                            commandType: CommandType.StoredProcedure));
                            break;
                        }
                        await Connection.QueryAsync<GuildMemberInfo>("AddNewGuildMember",
                        p,
                        commandType: CommandType.StoredProcedure);
                    }
                    
                }

            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "CreateGuildOrAddMember failed for customer {CustomerGuid}, action {GuildAction}, guild {GuildName}",
                    customerGUID, guildRequest.GuildAction, LogSanitizer.Sanitize(guildRequest.GuildInfo?.GuildName));
                throw;
            }
            return guildRequest;
        }
        public async Task<GuildToSend> GetInitialGuildSettings(Guid customerGUID, string charName)
        {
            GuildToSend guildRequest = new GuildToSend();
            guildRequest.GuildInfo = new GuildInfo();
            guildRequest.GuildAction = GuildAction.MessageTypeInitial;
            guildRequest.GuildAbility = new GuildAbility();
            guildRequest.GuildBank = new GuildStorage();
            try
            {
                using (Connection)
                {
                    var p = new DynamicParameters();
                    p.Add("@CustomerGUID", customerGUID);
                    p.Add("@CharName", charName);

                    
                    int? guildId = await Connection.QuerySingleOrDefaultAsync<int?>(GenericQueries.GetGuildId,
                    p,
                    commandType: CommandType.Text);

                    // Not being in a guild is normal, not a failure to log or report.
                    if (guildId == null)
                    {
                        return guildRequest;
                    }

                    p = new DynamicParameters();
                    p.Add("@CustomerGUID", customerGUID);
                    p.Add("@GuildID", guildId);

                    guildRequest.GuildMembers.Add(await Connection.QueryAsync<GuildMemberInfo>("GetInitialGuildMembers",
                                                p,
                                                commandType: CommandType.StoredProcedure));

                    guildRequest.GuildInfo = await Connection.QuerySingleAsync<GuildInfo>("GetInitialGuildSettings",
                    p,
                    commandType: CommandType.StoredProcedure);

                    guildRequest.GuildAbility.GuildAbilities.Add(await Connection.QueryAsync<int>("GetInitialGuildAbilities",
                    p,
                    commandType: CommandType.StoredProcedure));


                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "GetInitialGuildSettings failed for customer {CustomerGuid}, character {CharacterName}",
                    customerGUID, LogSanitizer.Sanitize(charName));
                guildRequest.GuildError = LoadGuildFailedMessage;
            }
            guildRequest.GuildInfo.GuildGuid = guildRequest.GuildInfo.GuildGuid.Replace("-", "");
            return guildRequest;
        }

        public async Task<GuildToSend> AddGuildAbilities(Guid customerGUID, GuildToSend guildInfo)
        {
            try
            {
                using (Connection)
                {
                    var p = new DynamicParameters();
                    p.Add("@CustomerGUID", customerGUID);
                    p.Add("@GuildGuid", Guid.Parse(guildInfo.GuildInfo.GuildGuid));

                    int LastAbilityId = guildInfo.GuildAbility.GuildAbilities.LastOrDefault();
                    foreach(int GuildAbilityId in guildInfo.GuildAbility.GuildAbilities)
                    {
                        p.Add("@GuildAbilityId", GuildAbilityId);

                        await Connection.QueryAsync<int>("AddNewGuildAbility",
                        p,
                        commandType: CommandType.StoredProcedure);
                        
                    }

                    p = new DynamicParameters();
                    p.Add("@CustomerGUID", customerGUID);
                    p.Add("@GuildGuid", Guid.Parse(guildInfo.GuildInfo.GuildGuid));

                    guildInfo.GuildMembers.Add(await Connection.QueryAsync<GuildMemberInfo>("GetGuildMembers",
                   p,
                   commandType: CommandType.StoredProcedure));
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "AddGuildAbilities failed for customer {CustomerGuid}, guild {GuildGuid}",
                    customerGUID, LogSanitizer.Sanitize(guildInfo.GuildInfo?.GuildGuid));
                throw;
            }
            return guildInfo;
        }

        public async Task AddQuestListToDatabase(Guid customerGUID, IEnumerable<AddQuestListToDabase> addQuestListToDabase)
        {
            using (Connection)
            {
                foreach (AddQuestListToDabase QuestToAdd in addQuestListToDabase)
                {
                    var parameters = new DynamicParameters();
                    parameters.Add("@CustomerGUID", customerGUID);
                    parameters.Add("@QuestIDTag", QuestToAdd.QuestIDTag);
                    parameters.Add("@QuestOverview", QuestToAdd.QuestOverview);
                    parameters.Add("@QuestTasks", QuestToAdd.QuestTasks);
                    parameters.Add("@QuestClassName", QuestToAdd.QuestClassName);
                    parameters.Add("@CustomData", QuestToAdd.CustomData);

                    await Connection.ExecuteAsync(PostgresQueries.AddQuestToDatabase, parameters);
                }
            }
        }

        
        public async Task<IEnumerable<GetQuestsFromDb>> GetQuestsFromDatabase(Guid customerGUID)
        {
            IEnumerable<GetQuestsFromDb> QuestsFromDb;
            using (Connection)
            {
                var parameters = new DynamicParameters();
                parameters.Add("@CustomerGUID", customerGUID);

                QuestsFromDb = await Connection.QueryAsync<GetQuestsFromDb>(GenericQueries.GetAllQuests,
                    parameters,
                    commandType: CommandType.Text);
            }

            return QuestsFromDb;
        }

        ///////////////////////// For abilities

        // public async Task<IEnumerable<Abilities>> GetAbilities(Guid customerGUID)
        // {
        //     IEnumerable<Abilities> outputGetAbilities;

        //     using (Connection)
        //     {
        //         var parameters = new DynamicParameters();
        //         parameters.Add("@CustomerGUID", customerGUID);

        //         outputGetAbilities = await Connection.QueryAsync<Abilities>(GenericQueries.GetAbilities,
        //             parameters,
        //             commandType: CommandType.Text);
        //     }

        //     return outputGetAbilities;
        // }

        public async Task<IEnumerable<CharacterAbilityDto>> GetCharacterAbilities(Guid customerGUID, string characterName)
        {
            IEnumerable<CharacterAbilityDto> outputGetCharacterAbilities;

            using (Connection)
            {
                var parameters = new DynamicParameters();
                parameters.Add("@CustomerGUID", customerGUID);
                parameters.Add("@CharName", characterName);

                outputGetCharacterAbilities = await Connection.QueryAsync<CharacterAbilityDto>(GenericQueries.GetCharacterAbilities,
                    parameters,
                    commandType: CommandType.Text);
            }

            return outputGetCharacterAbilities;
        }

        // public async Task<IEnumerable<GetAbilityBars>> GetAbilityBars(Guid customerGUID, string characterName)
        // {
        //     IEnumerable<GetAbilityBars> outputGetAbilityBars;

        //     using (Connection)
        //     {
        //         var parameters = new DynamicParameters();
        //         parameters.Add("@CustomerGUID", customerGUID);
        //         parameters.Add("@CharName", characterName);

        //         outputGetAbilityBars = await Connection.QueryAsync<GetAbilityBars>(GenericQueries.GetCharacterAbilityBars,
        //             parameters,
        //             commandType: CommandType.Text);
        //     }

        //     return outputGetAbilityBars;
        // }

        // public async Task<IEnumerable<GetAbilityBarsAndAbilities>> GetAbilityBarsAndAbilities(Guid customerGUID, string characterName)
        // {
        //     IEnumerable<GetAbilityBarsAndAbilities> outputGetAbilityBarsAndAbilities;

        //     using (Connection)
        //     {
        //         var parameters = new DynamicParameters();
        //         parameters.Add("@CustomerGUID", customerGUID);
        //         parameters.Add("@CharName", characterName);

        //         outputGetAbilityBarsAndAbilities = await Connection.QueryAsync<GetAbilityBarsAndAbilities>(GenericQueries.GetCharacterAbilityBarsAndAbilities,
        //             parameters,
        //             commandType: CommandType.Text);
        //     }

        //     return outputGetAbilityBarsAndAbilities;
        // }

        public async Task RemoveAbilityFromCharacter(Guid customerGUID, string abilityName, string characterName)
        {
            using (Connection)
            {
                var parameters = new
                {
                    CustomerGUID = customerGUID,
                    AbilityName = abilityName,
                    CharacterName = characterName
                };

                await Connection.ExecuteAsync(PostgresQueries.RemoveAbilityFromCharacter, parameters);
            }
        }

        public async Task UpdateAbilityOnCharacter(Guid customerGUID, string abilityName, string characterName, int abilityLevel, string charHasAbilitiesCustomJSON)
        {
            using (Connection)
            {
                var parameters = new
                {
                    CustomerGUID = customerGUID,
                    AbilityName = abilityName,
                    CharacterName = characterName,
                    AbilityLevel = abilityLevel,
                    CharHasAbilitiesCustomJSON = charHasAbilitiesCustomJSON
                };

                await Connection.ExecuteAsync(PostgresQueries.UpdateAbilityOnCharacter, parameters);
            }
        }

        public async Task<IEnumerable<AdminCharacterSummary>> GetCharactersForUser(Guid customerGUID, Guid userGUID)
        {
            using (Connection)
            {
                var p = new DynamicParameters();
                p.Add("@CustomerGUID", customerGUID);
                p.Add("@UserGUID", userGUID);

                return await Connection.QueryAsync<AdminCharacterSummary>(GenericQueries.GetCharactersForUser,
                    p,
                    commandType: CommandType.Text);
            }
        }

        public async Task<IEnumerable<AdminCharacterSummary>> SearchCharacters(Guid customerGUID, string searchText)
        {
            using (Connection)
            {
                var p = new DynamicParameters();
                p.Add("@CustomerGUID", customerGUID);
                // Passed as a parameter, so the wildcards are data rather than SQL. An empty
                // search matches everything, capped at 200 rows inside the query itself.
                p.Add("@SearchPattern", "%" + (searchText ?? string.Empty).Trim().ToLowerInvariant() + "%");

                return await Connection.QueryAsync<AdminCharacterSummary>(GenericQueries.SearchCharacters,
                    p,
                    commandType: CommandType.Text);
            }
        }

        public async Task<SuccessAndErrorMessage> SetCharacterFlags(Guid customerGUID, int characterID, bool? isAdmin, bool? isModerator, bool? isInternalNetworkTestUser)
        {
            SuccessAndErrorMessage outputObject = new SuccessAndErrorMessage();

            if (!isAdmin.HasValue && !isModerator.HasValue && !isInternalNetworkTestUser.HasValue)
            {
                outputObject.Success = false;
                outputObject.ErrorMessage = "No flags supplied.";

                return outputObject;
            }

            try
            {
                using (Connection)
                {
                    var p = new DynamicParameters();
                    p.Add("@CustomerGUID", customerGUID);
                    p.Add("@CharacterID", characterID);
                    // Explicit DbType: a null bool? otherwise reaches Npgsql as an untyped
                    // DBNull and the COALESCE fails with "could not determine data type".
                    p.Add("@IsAdmin", isAdmin, DbType.Boolean);
                    p.Add("@IsModerator", isModerator, DbType.Boolean);
                    p.Add("@IsInternalNetworkTestUser", isInternalNetworkTestUser, DbType.Boolean);

                    int rowsAffected = await Connection.ExecuteAsync(GenericQueries.UpdateCharacterFlags,
                        p,
                        commandType: CommandType.Text);

                    if (rowsAffected < 1)
                    {
                        outputObject.Success = false;
                        outputObject.ErrorMessage = "Character not found.";

                        return outputObject;
                    }
                }

                outputObject.Success = true;
                outputObject.ErrorMessage = "";

                return outputObject;
            }
            catch (Exception ex)
            {
                outputObject.Success = false;
                outputObject.ErrorMessage = ex.Message;

                return outputObject;
            }
        }
    }
}
