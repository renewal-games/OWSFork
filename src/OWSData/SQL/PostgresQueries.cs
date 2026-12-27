using System;
using System.Collections.Generic;
using System.Text;

namespace OWSData.SQL
{
    public static class PostgresQueries
    {

	    #region To Refactor

	    // Registration retries update configuration while Start and ShutDown own the server's status.
	    public static readonly string AddOrUpdateWorldServerSQL = @"INSERT INTO WorldServers (CustomerGUID, ServerIP, MaxNumberOfInstances, Port, ServerStatus, InternalServerIP,
                          StartingMapInstancePort, ZoneServerGUID, ServerRegion)
    (SELECT @CustomerGUID::UUID           AS CustomerGUID,
            @ServerIP                     AS ServerIP,
            @MaxNumberOfInstances         AS MaxNumberOfInstances,
            8081                          AS Port,
            0                             AS ServerStatus,
            @InternalServerIP             AS InternalServerIP,
            @StartingMapInstancePort      AS StartingMapInstancePort,
            @ZoneServerGUID::UUID         AS ZoneServerGUID,
            @ServerRegion                 AS ServerRegion)
ON CONFLICT ON CONSTRAINT ak_zoneservers
    DO UPDATE SET ServerIP                = @ServerIP,
                  MaxNumberOfInstances    = @MaxNumberOfInstances,
                  Port                    = 8081,
                  InternalServerIP        = @InternalServerIP,
                  StartingMapInstancePort = @StartingMapInstancePort,
                  ZoneServerGUID          = @ZoneServerGUID::UUID,
                  ServerRegion            = @ServerRegion;";

	    public static readonly string GetAbilities = @"SELECT AB.*, AT.AbilityTypeName
				FROM Abilities AB
				INNER JOIN AbilityTypes AT
					ON AT.AbilityTypeID=AB.AbilityTypeID
				WHERE AB.CustomerGUID=@CustomerGUID
				ORDER BY AB.AbilityName";

		// Sessions expire UserSessionMaxAge() after login, so the lookups by UserSessionGUID below filter on it.
		public const string LiveSessionPredicate = "US.LoginDate > LOCALTIMESTAMP - UserSessionMaxAge()";

		public static readonly string GetUserSessionSQL = @"SELECT US.CustomerGUID, US.UserGUID, US.UserSessionGUID, US.LoginDate,
	            (US.LoginDate + UserSessionMaxAge())::TIMESTAMPTZ as ExpiresAt, US.SelectedCharacterName,
	            U.Email, U.FirstName, U.LastName, U.CreateDate, U.LastAccess, U.Role,
	            C.CharacterID, C.CharName, C.X, C.Y, C.Z, C.RX, C.RY, C.RZ, C.MapName as ZoneName
	            FROM UserSessions US
	            INNER JOIN Users U
		            ON U.UserGUID=US.UserGUID
	            LEFT JOIN Characters C
		            ON C.CustomerGUID=US.CustomerGUID
		            AND C.CharName=US.SelectedCharacterName
	            WHERE US.CustomerGUID=@CustomerGUID::UUID
	            AND US.UserSessionGUID=@UserSessionGUID::UUID
	            AND " + LiveSessionPredicate;

        public static readonly string GetUserSessionOnlySQL = @"SELECT US.CustomerGUID, US.UserGUID, US.UserSessionGUID, US.LoginDate, US.SelectedCharacterName
	            FROM UserSessions US
	            WHERE US.CustomerGUID=@CustomerGUID::UUID
	            AND US.UserSessionGUID=@UserSessionGUID
	            AND " + LiveSessionPredicate;

        // Only sessions older than the kept one, ordered by (LoginDate, UserSessionGUID): when two admitted logins
        // overlap, the newer session survives whichever request finishes last.
        public static readonly string EndEarlierSessionsSQL = @"DELETE FROM UserSessions Earlier
	            USING UserSessions Kept
	            WHERE Kept.CustomerGUID=@CustomerGUID::UUID
	            AND Kept.UserSessionGUID=@UserSessionGUID::UUID
	            AND Earlier.CustomerGUID=Kept.CustomerGUID
	            AND Earlier.UserGUID=Kept.UserGUID
	            AND (Earlier.LoginDate, Earlier.UserSessionGUID) < (Kept.LoginDate, Kept.UserSessionGUID)
	            RETURNING Earlier.UserSessionGUID";

        public static readonly string GetAllCharacters = GenericQueries.GetAllCharacters + @"
            AND " + LiveSessionPredicate;

        // Chat and party trust SelectedCharacterName, so only a character of the session's own user can be selected.
        public static readonly string SetSelectedOwnedCharacterSQL = @"UPDATE UserSessions US
	            SET SelectedCharacterName=@SelectedCharacterName
	            WHERE US.CustomerGUID=@CustomerGUID
	            AND US.UserSessionGUID=@UserSessionGUID
	            AND " + LiveSessionPredicate + @"
	            AND EXISTS (SELECT 1 FROM Characters C
	                        WHERE C.CustomerGUID=US.CustomerGUID AND C.UserGUID=US.UserGUID AND C.CharName=@SelectedCharacterName)";

        public static readonly string GetUserSQL = @"SELECT U.Email, U.FirstName, U.LastName, U.CreateDate, U.LastAccess, U.Role
	            FROM Users U
	            WHERE U.CustomerGUID=@CustomerGUID::UUID
	            AND U.UserGUID=@UserGUID";

        public static readonly string GetUserFromEmailSQL = @"SELECT U.Email, U.FirstName, U.LastName, U.CreateDate, U.LastAccess, U.Role
	            FROM Users U
	            WHERE U.CustomerGUID=@CustomerGUID::UUID
	            AND LOWER(TRIM(U.Email))=LOWER(TRIM(@Email))";

        public static readonly string GetCharacterByNameSQL = @"SELECT C.CharacterID, C.CharName, C.X, C.Y, C.Z, C.RX, C.RY, C.RZ, C.MapName as ZoneName
	            FROM Characters C
	            WHERE C.CustomerGUID=@CustomerGUID::UUID
	            AND C.CharName=@CharacterName";

		public static readonly string GetWorldServerSQL = @"SELECT WorldServerID
				FROM WorldServers
				WHERE CustomerGUID=@CustomerGUID::UUID
				AND ZoneServerGUID=@ZoneServerGUID::UUID";

		public static readonly string UpdateNumberOfPlayersSQL = @"UPDATE MapInstances
				SET NumberOfReportedPlayers = @NumberOfReportedPlayers,
				ServerFrameMsAvg = @ServerFrameMsAvg,
				ServerFrameMsMax = @ServerFrameMsMax,
				ServerCpuPct = @ServerCpuPct,
				MemoryUsedMB = @MemoryUsedMB,
				UptimeSeconds = @UptimeSeconds,
				BuildCL = @BuildCL,
				LastUpdateFromServer=NOW(),
				LastServerEmptyDate=(CASE WHEN @NumberOfReportedPlayers = 0 AND (NumberOfReportedPlayers > 0 OR LastServerEmptyDate IS NULL) THEN NOW() ELSE (CASE WHEN NumberOfReportedPlayers = 0 AND @NumberOfReportedPlayers > 0 THEN NULL ELSE LastServerEmptyDate END) END),
				Status=2
				WHERE CustomerGUID=@CustomerGUID
					AND MapInstanceID=@ZoneInstanceID
					AND Status <> 3";

		public static readonly string AcquireMapAllocationLock = @"SELECT pg_advisory_xact_lock(hashtextextended(CAST(@CustomerGUID AS text), 0))";

		public static readonly string UpdateWorldServerSQL = @"UPDATE WorldServers
				SET ActiveStartTime=NOW(),
				ServerStatus=1,
				LastHeartbeat=NOW()
				WHERE CustomerGUID=@CustomerGUID::UUID
				AND WorldServerID=@WorldServerID";

        #endregion

        #region Character Queries

        // One statement on AK_CustomCharacterData_CharacterField, so two first writes of a field cannot both insert.
        public static readonly string AddOrUpdateCharacterCustomDataField = @"
        INSERT INTO CustomCharacterData (CustomerGUID, CharacterID, CustomFieldName, FieldValue)
        VALUES (@CustomerGUID, @CharacterID, @CustomFieldName, @FieldValue)
        ON CONFLICT (CustomerGUID, CharacterID, CustomFieldName) DO UPDATE SET FieldValue = EXCLUDED.FieldValue";

        public static readonly string AddAbilityToCharacter = @"
        INSERT INTO CharHasAbilities (CustomerGUID, CharacterID, AbilityID, AbilityLevel, CharHasAbilitiesCustomJSON)
        SELECT @CustomerGUID::UUID,
            (SELECT C.CharacterID FROM Characters C WHERE C.CharName = @CharacterName AND C.CustomerGUID = @CustomerGUID::UUID ORDER BY C.CharacterID LIMIT 1),
            (SELECT A.AbilityID FROM Abilities A WHERE A.AbilityName = @AbilityName AND A.CustomerGUID = @CustomerGUID::UUID ORDER BY A.AbilityID LIMIT 1),
            @AbilityLevel,
            @CharHasAbilitiesCustomJSON";

        public static readonly string AddCharacterUsingDefaultCharacterValues = @"
        INSERT INTO Characters (CustomerGUID, UserGUID, Email, CharName, MapName, X, Y, Z, RX, RY, RZ, Perception, Acrobatics, Climb, Stealth, ClassID)
        SELECT @CustomerGUID::UUID, @UserGUID::UUID, '', @CharacterName, DCR.StartingMapName, DCR.X, DCR.Y, DCR.Z, DCR.RX, DCR.RY, DCR.RZ, 0, 0, 0, 0, 0
        FROM DefaultCharacterValues DCR
        WHERE DCR.CustomerGUID = @CustomerGUID::UUID
            AND DCR.DefaultSetName = @DefaultSetName
        RETURNING CharacterID";

        public static readonly string RemoveAbilityFromCharacter = @"
        DELETE FROM CharHasAbilities
        WHERE CustomerGUID = @CustomerGUID::UUID
            AND CharacterID = (SELECT C.CharacterID FROM Characters C WHERE C.CharName = @CharacterName ORDER BY C.CharacterID LIMIT 1)
            AND AbilityID = (SELECT A.AbilityID FROM Abilities A WHERE A.AbilityName = @AbilityName ORDER BY A.AbilityID LIMIT 1)";

        public static readonly string RemoveCharactersFromAllInactiveInstances = @"
        DELETE FROM CharOnMapInstance
        WHERE CustomerGUID = @CustomerGUID::UUID
        AND CharacterID IN (
            SELECT C.CharacterID
            FROM Characters C
            INNER JOIN Users U ON U.CustomerGUID = C.CustomerGUID AND U.UserGUID = C.UserGUID
            WHERE U.LastAccess < NOW() - (@CharacterMinutes || ' minutes')::INTERVAL AND C.CustomerGUID = @CustomerGUID::UUID
        )";

        public static readonly string UpdateAbilityOnCharacter = @"
        INSERT INTO CharAbilities (
            CustomerGUID,
            CharacterID,
            AbilityIDTag,
            CurrentAbilityLevel,
            ActualAbilityLevel,
            CustomData
        )
        SELECT
            @CustomerGUID::UUID,
            C.CharacterID,
            @AbilityIDTag,
            @CurrentAbilityLevel,
            @ActualAbilityLevel,
            @CustomData
        FROM Characters C
        WHERE C.CharName = @CharName
        AND C.CustomerGUID = @CustomerGUID::UUID
        ON CONFLICT (CustomerGUID, CharacterID, AbilityIDTag)
        DO UPDATE SET
            CurrentAbilityLevel = EXCLUDED.CurrentAbilityLevel,
            ActualAbilityLevel = EXCLUDED.ActualAbilityLevel,
            CustomData = EXCLUDED.CustomData";

        // Save order for the per-key stat, quest and ability upserts (issue #247). The character row lock orders these
        // saves but not their snapshots, so a save built first that reached the lock last used to put back older values.
        // Each row keeps the version of the save that last wrote it (owner token, the caller's SaveSequence if it sent
        // one, and when CharacterPersistence received the save), and a save writes a key only if:
        //  - it has no owner token (only possible while the character has no owner at all: last write wins), or
        //  - the row has no version yet (a combined save known to be older than a stored one leaves it alone, since the row
        //    may be from that one: SaveOrder.AsReceivedFirst, SaveReceivedAt = -infinity), or
        //  - the row was written by the same token and this save is newer (below), or
        //  - the row was written by another token that is not the current owner. The current owner's save wins over the
        //    replaced owner's; a replaced owner's late save during the handover cannot undo a key the new owner wrote.
        //    A new token is a new count, so a zone server that restarts (and claims again) starts its sequence afresh.
        // Each save runs this with the character row locked, which claims take too, so the current owner cannot change
        // between this check and the write. The version parameters are all null without an owner token, and
        // @SaveSequence is null when the caller sent none. For a token claimed without SequencedSaves it is the SaveSeq of
        // a combined save or reward claim instead, and null for every other save (SaveOrderForTokenUnderLock).
        //
        // Newer, within one token. SaveSequence is the number of the save that last wrote the row, null if it had none;
        // HighestSaveSequence is the highest number that ever wrote it or lost to it (RecordSupersededStatSave), which a save
        // without one leaves alone:
        //  - a number below the highest is older, also when a save without a number has written the row since;
        //  - a number above the last writer's is newer, whatever the receipt times;
        //  - the highest number again is that save sent again. For a SequencedSaves token (@SaveSequenced) its values are
        //    already stored, and a changed snapshot needs a new number. For any other token it writes again, as
        //    Characters.ProgressSaveSeq lets it, if it was received later and the last writer is not an unnumbered save;
        //  - anything else has a save without a number on one side, and is ordered by receipt.
        private static string SaveOrderSet(string row) => $@"
            SaveOwnerToken = CASE WHEN EXCLUDED.SaveOwnerToken IS NULL THEN {row}.SaveOwnerToken ELSE EXCLUDED.SaveOwnerToken END,
            SaveSequence   = CASE WHEN EXCLUDED.SaveOwnerToken IS NULL THEN {row}.SaveSequence ELSE EXCLUDED.SaveSequence END,
            SaveReceivedAt = CASE WHEN EXCLUDED.SaveOwnerToken IS NULL THEN {row}.SaveReceivedAt ELSE EXCLUDED.SaveReceivedAt END,
            HighestSaveSequence = CASE WHEN EXCLUDED.SaveOwnerToken IS NULL THEN {row}.HighestSaveSequence
                                       WHEN {row}.SaveOwnerToken = EXCLUDED.SaveOwnerToken
                                       THEN GREATEST({row}.HighestSaveSequence, EXCLUDED.HighestSaveSequence)
                                       ELSE EXCLUDED.HighestSaveSequence END
        WHERE EXCLUDED.SaveOwnerToken IS NULL
           OR ({row}.SaveOwnerToken IS NULL AND EXCLUDED.SaveReceivedAt > '-infinity')
           OR ({row}.SaveOwnerToken = EXCLUDED.SaveOwnerToken
               AND CASE WHEN EXCLUDED.SaveSequence < {row}.HighestSaveSequence THEN false
                        WHEN EXCLUDED.SaveSequence > {row}.SaveSequence THEN true
                        WHEN EXCLUDED.SaveSequence = {row}.HighestSaveSequence
                            AND (@SaveSequenced::boolean OR {row}.SaveSequence IS NULL) THEN false
                        ELSE COALESCE({row}.SaveReceivedAt < EXCLUDED.SaveReceivedAt, true) END)
           OR ({row}.SaveOwnerToken <> EXCLUDED.SaveOwnerToken
               AND {row}.SaveOwnerToken IS DISTINCT FROM (SELECT CO.OwnerToken FROM CharacterOwners CO
                   WHERE CO.CustomerGUID = {row}.CustomerGUID AND CO.CharacterID = {row}.CharacterID))";

        // Whether this owner token was claimed with SequencedSaves: its saves are then ordered by SaveSequence, and one
        // without a number is refused ("save_sequence_required"). The replaced owner of a handover keeps the mode it was
        // claimed with. False for any other token, and for a character nobody has claimed. Run under the character row
        // lock, which claims take before changing either column.
        public const string OwnerTokenHasSequencedSaves = @"
        SELECT COALESCE((SELECT CASE WHEN CO.OwnerToken = @SaveOwnerToken::uuid THEN CO.SequencedSaves
                                     WHEN CO.PreviousOwnerToken = @SaveOwnerToken::uuid THEN CO.PreviousOwnerSequencedSaves
                                     ELSE FALSE END
                         FROM CharacterOwners CO
                         WHERE CO.CustomerGUID = @CustomerGUID AND CO.CharacterID = @CharacterID), FALSE)";

        // The supplied stats only; omitted ones are kept. Ordered as SaveOrderSet describes.
        public static readonly string UpsertManyCharacterStatsOrdered = @"
        INSERT INTO CharStats AS T (CustomerGUID, CharacterID, StatIdentifier, Value, SaveOwnerToken, SaveSequence, SaveReceivedAt,
            HighestSaveSequence)
        SELECT @CustomerGUID::uuid, @CharacterID, S.StatIdentifier, S.StatValue, @SaveOwnerToken::uuid, @SaveSequence::bigint,
               @SaveReceivedAt::timestamptz, @SaveSequence::bigint
        FROM unnest(@StatIdentifiers::varchar[], @StatValues::int[]) AS S(StatIdentifier, StatValue)
        ON CONFLICT (CustomerGUID, CharacterID, StatIdentifier)
        DO UPDATE SET
            Value = EXCLUDED.Value," + SaveOrderSet("T");

        // Run after a numbered save of this token lost some of @Keys (SaveOrderSet): the rows keep their values and their last
        // writer, and remember the number, so the same save sent again is known to be older however late it is received. Rows
        // the save did write already have it.
        private static string RecordSupersededSave(string table, string keyColumn) => $@"
        UPDATE {table}
        SET HighestSaveSequence = @SaveSequence
        WHERE CustomerGUID = @CustomerGUID AND CharacterID = @CharacterID AND {keyColumn} = ANY(@Keys)
          AND SaveOwnerToken = @SaveOwnerToken
          AND (HighestSaveSequence IS NULL OR HighestSaveSequence < @SaveSequence)";

        public static readonly string RecordSupersededStatSave = RecordSupersededSave("CharStats", "StatIdentifier");
        public static readonly string RecordSupersededQuestSave = RecordSupersededSave("CharQuests", "QuestIDTag");

        // The supplied abilities only; omitted ones are kept. Ordered as SaveOrderSet describes.
        public static readonly string UpsertCharacterAbilitiesJson = @"
        WITH abil AS (
            SELECT
                @CustomerGUID                             ::uuid   AS customerguid,
                C.characterid                                       AS characterid,
                J->>'abilityIdTag'                                  AS abilityidtag,
                (J->>'currentAbilityLevel')::int4                   AS currentabilitylevel,
                (J->>'actualAbilityLevel') ::int4                   AS actualabilitylevel,
                COALESCE(J->>'customData','')                       AS customdata,
                @SaveOwnerToken                           ::uuid   AS saveownertoken,
                @SaveSequence                             ::bigint AS savesequence,
                @SaveReceivedAt                      ::timestamptz AS savereceivedat,
                @SaveSequence                             ::bigint AS highestsavesequence
            FROM   jsonb_array_elements(@AbilitiesJson::jsonb) J
            JOIN   characters C
                   ON  C.customerguid = @CustomerGUID
                   AND C.charname     = @CharName
        )
        INSERT INTO charabilities AS T
               (customerguid,
                characterid,
                abilityidtag,
                currentabilitylevel,
                actualabilitylevel,
                customdata,
                saveownertoken,
                savesequence,
                savereceivedat,
                highestsavesequence)
        SELECT  *
        FROM   abil
        ON CONFLICT (customerguid, characterid, abilityidtag)
        DO UPDATE
           SET currentabilitylevel = EXCLUDED.currentabilitylevel,
               actualabilitylevel  = EXCLUDED.actualabilitylevel,
               customdata          = EXCLUDED.customdata," + SaveOrderSet("T");

        public static readonly string AddQuestToDatabase = @"
        INSERT INTO Quest (
            CustomerGUID,
            QuestIDTag,
            QuestOverview,
            QuestTasks,
            QuestClassName,
            CustomData
        )
        SELECT
            @CustomerGUID::UUID,
            @QuestIDTag,
            @QuestOverview,
            @QuestTasks,
            @QuestClassName,
            @CustomData
        WHERE NOT EXISTS (
            SELECT 1 FROM Quest
            WHERE Quest.QuestIDTag = @QuestIDTag
            AND Quest.CustomerGUID = @CustomerGUID::UUID
        )";

        // Postgres form of GenericQueries.UpdateCharacterQuest, which is T-SQL (IF EXISTS / UPDATE alias
        // FROM) and errors out here. Upserts on the CharQuests primary key, so repeat saves cannot
        // duplicate rows. Ordered as SaveOrderSet describes.
        public static readonly string UpdateCharacterQuest = @"
        INSERT INTO CharQuests AS T (
            CustomerGUID,
            CharacterID,
            QuestIDTag,
            QuestJournalTagContainer,
            CustomData,
            SaveOwnerToken,
            SaveSequence,
            SaveReceivedAt,
            HighestSaveSequence
        )
        SELECT
            @CustomerGUID::UUID,
            C.CharacterID,
            @QuestIDTag,
            @QuestJournalTagContainer,
            @CustomData,
            @SaveOwnerToken::uuid,
            @SaveSequence::bigint,
            @SaveReceivedAt::timestamptz,
            @SaveSequence::bigint
        FROM Characters C
        WHERE C.CharName = @CharName
        AND C.CustomerGUID = @CustomerGUID::UUID
        ON CONFLICT (CustomerGUID, CharacterID, QuestIDTag)
        DO UPDATE SET
            QuestJournalTagContainer = EXCLUDED.QuestJournalTagContainer,
            CustomData               = EXCLUDED.CustomData," + SaveOrderSet("T");

        #endregion

        #region User Queries

        public static readonly string UpdateUserLastAccess = @"UPDATE Users
				SET LastAccess = NOW()
                WHERE CustomerGUID = @CustomerGUID
                AND UserGUID IN (
                    SELECT C.UserGUID
                      FROM Characters C
                      WHERE C.CustomerGUID = @CustomerGUID AND C.CharName = @CharName)";

		#endregion

		#region Zone Queries

		//A launcher's heartbeat is stamped each time its health monitor fetches its zone instance list
		//(RunServerHealthMonitoringFrequencyInSeconds, 30 by default), so this is about three missed cycles. Keep it
		//well above that setting, or every launcher looks dead between cycles.
		public const int LauncherHeartbeatTimeoutSeconds = 90;

		//Bound with @LauncherHeartbeatTimeoutSeconds. A crashed launcher keeps ServerStatus = 1 (only a graceful
		//shutdown clears it) and, once CleanUpInstances reaps its rows, has the fewest instances, so without the
		//heartbeat filter it would be picked first and its spin-up sent to a queue nobody reads. A NULL heartbeat
		//(never checked in since the column was added) is treated as dead.
		public static readonly string GetActiveWorldServersByLoad = @"SELECT WS.WorldServerID, WS.ServerIP, WS.InternalServerIP, WS.Port, WS.MaxNumberOfInstances, WS.StartingMapInstancePort
                FROM WorldServers WS
                LEFT JOIN MapInstances MI ON MI.WorldServerID = WS.WorldServerID AND MI.CustomerGUID = WS.CustomerGUID
                WHERE WS.CustomerGUID = @CustomerGUID
                  AND WS.ServerStatus = 1
                  AND WS.ActiveStartTime IS NOT NULL
                  AND WS.LastHeartbeat >= NOW() - @LauncherHeartbeatTimeoutSeconds * INTERVAL '1 second'
                  --Region routing: only hosts tagged with the player's region are candidates. Fails
                  --closed (no rows) rather than falling back to another region's hosts.
                  AND WS.ServerRegion = @ServerRegion
                GROUP BY WS.WorldServerID, WS.ServerIP, WS.InternalServerIP, WS.Port, WS.MaxNumberOfInstances, WS.StartingMapInstancePort
                ORDER BY COALESCE (COUNT(MI.MapInstanceID),0)";

		public static readonly string RecordWorldServerHeartbeat = @"UPDATE WorldServers
				SET LastHeartbeat = NOW()
				WHERE CustomerGUID = @CustomerGUID
				  AND WorldServerID = @WorldServerID";

		//Only a row still waiting for its server (Status 1) goes: one that reached Status 2 has a live server on it.
		public static readonly string RemoveUnstartedMapInstance = @"DELETE FROM MapInstances
				WHERE CustomerGUID = @CustomerGUID
				  AND MapInstanceID = @MapInstanceID
				  AND Status = 1
				RETURNING MapInstanceID";

		public static readonly string RemoveAllCharactersFromMapInstance = @"DELETE FROM CharOnMapInstance
				WHERE CustomerGUID = @CustomerGUID
				  AND MapInstanceID = @MapInstanceID";

		//GetZoneInstance: the instance row plus its map's names, which the UE plugin's zone-server boot reads (it needs ZoneName).
		//LEFT JOIN so an instance whose Maps row is missing still comes back, as it did when this read MapInstances alone.
		public static readonly string GetZoneInstance = @"SELECT MI.*, M.MapName, M.ZoneName, M.WorldCompContainsFilter, M.WorldCompListFilter
				FROM MapInstances MI
				LEFT JOIN Maps M ON M.MapID = MI.MapID AND M.CustomerGUID = MI.CustomerGUID
				WHERE MI.CustomerGUID = @CustomerGUID
				  AND MI.MapInstanceID = @MapInstanceID";

		public static readonly string AddMapInstance = @"INSERT INTO MapInstances (CustomerGUID, WorldServerID, MapID, Port, Status, PlayerGroupID, LastUpdateFromServer)
		VALUES (@CustomerGUID, @WorldServerID, @MapID, @Port, 1, @PlayerGroupID, NOW())
		RETURNING mapinstanceid";

		public static readonly string GetAllInactiveMapInstances = @"SELECT MapInstanceID
                FROM MapInstances
                WHERE LastUpdateFromServer < CURRENT_TIMESTAMP - (@MapMinutes || ' minutes')::INTERVAL AND CustomerGUID = @CustomerGUID";

		public static readonly string GetMapInstancesByWorldServerID = @"SELECT MI.*, M.SoftPlayerCap, M.HardPlayerCap, M.MapName, M.MapMode, M.MinutesToShutdownAfterEmpty,
		       COALESCE(FLOOR(EXTRACT(EPOCH FROM NOW()::TIMESTAMP - MI.LastServerEmptyDate) / 60), 0)::INT  AS MinutesServerHasBeenEmpty,
		       COALESCE(FLOOR(EXTRACT(EPOCH FROM NOW()::TIMESTAMP - MI.LastUpdateFromServer) / 60), 0)::INT AS MinutesSinceLastUpdate
				FROM Maps M
				INNER JOIN MapInstances MI ON MI.MapID = M.MapID
				WHERE M.CustomerGUID = @CustomerGUID
				AND MI.WorldServerID = @WorldServerID";

        public static readonly string GetLiveZoneInstances = @"SELECT MI.MapInstanceID,
                    MI.WorldServerID,
                    WS.ServerRegion,
                    M.ZoneName,
                    MI.Port,
                    MI.Status,
                    MI.NumberOfReportedPlayers,
                    MI.LastUpdateFromServer,
                    MI.ServerFrameMsAvg,
                    MI.ServerFrameMsMax,
                    MI.ServerCpuPct,
                    MI.MemoryUsedMB,
                    MI.UptimeSeconds,
                    MI.BuildCL,
                    (SELECT STRING_AGG(C.CharName, ', ' ORDER BY C.CharName)
                        FROM CharOnMapInstance CMI
                        INNER JOIN Characters C ON C.CharacterID = CMI.CharacterID AND C.CustomerGUID = CMI.CustomerGUID
                        WHERE CMI.CustomerGUID = MI.CustomerGUID AND CMI.MapInstanceID = MI.MapInstanceID) AS OnlineCharacters
                FROM MapInstances MI
                INNER JOIN Maps M ON M.MapID = MI.MapID AND M.CustomerGUID = MI.CustomerGUID
                INNER JOIN WorldServers WS ON WS.WorldServerID = MI.WorldServerID AND WS.CustomerGUID = MI.CustomerGUID
                WHERE MI.CustomerGUID = @CustomerGUID
                ORDER BY M.ZoneName, MI.MapInstanceID";

        public static readonly string GetZoneInstancesOfZone = @"SELECT M.MapID,
                    M.MapName,
                    M.ZoneName,
                    M.WorldCompContainsFilter,
                    M.WorldCompListFilter,
                    CAST(M.MapMode AS VARCHAR) AS MapMode,
                    M.SoftPlayerCap,
                    M.HardPlayerCap,
                    M.MinutesToShutdownAfterEmpty,
                    MI.MapInstanceID,
                    MI.WorldServerID,
                    MI.Port,
                    MI.Status,
                    MI.PlayerGroupID,
                    MI.NumberOfReportedPlayers,
                    MI.LastUpdateFromServer,
                    MI.LastServerEmptyDate
                FROM Maps M
                LEFT JOIN MapInstances MI ON MI.MapID = M.MapID AND MI.CustomerGUID = M.CustomerGUID
                WHERE M.CustomerGUID = @CustomerGUID
                  AND M.ZoneName = @ZoneName
                ORDER BY MI.MapInstanceID";

        public static readonly string GetZoneInstancesByZoneAndGroup = @"SELECT WS.ServerIP AS ServerIP
					, WS.InternalServerIP AS WorldServerIP
					, WS.Port AS WorldServerPort
					, MI.Port
     				, MI.MapInstanceID
     				, WS.WorldServerID
     				, MI.Status AS MapInstanceStatus
				FROM WorldServers WS
				INNER JOIN MapInstances MI
					ON MI.WorldServerID = WS.WorldServerID
					AND MI.CustomerGUID = WS.CustomerGUID
				LEFT JOIN CharOnMapInstance CMI
					ON CMI.MapInstanceID = MI.MapInstanceID
					AND CMI.CustomerGUID = MI.CustomerGUID
				WHERE MI.MapID = @MapID
				AND WS.ActiveStartTime IS NOT NULL
				AND WS.CustomerGUID = @CustomerGUID
				--Region routing: an instance already running on another region's host must not be reused,
				--or this path would silently bypass the region filter that spin-up applies.
				AND WS.ServerRegion = @ServerRegion
				AND MI.Status IN (1, 2)
				--Ready servers heartbeat every ~10s (UpdateNumberOfPlayers, which is also what sets Status=2), so a
				--quiet ready row is a frozen server; without this filter players are routed to it until the 2-minute
				--CleanUpInstances sweep deletes the row. Spawning rows (Status 1) have no heartbeat yet and pass through.
				AND (MI.Status <> 2 OR MI.LastUpdateFromServer >= NOW() - INTERVAL '30 seconds')
				--Group 0 means public instances only. It is not a wildcard: that would route a player into another
				--party's or guild's private instance. A public instance has PlayerGroupID 0 (AddMapInstance) or NULL.
				AND COALESCE(MI.PlayerGroupID, 0) = @PlayerGroupID
				GROUP BY MI.MapInstanceID, WS.ServerIP, MI.Port, WS.WorldServerID, WS.InternalServerIP, WS.Port, MI.Status, MI.NumberOfReportedPlayers
				HAVING GREATEST(COALESCE(MI.NumberOfReportedPlayers, 0), COUNT(DISTINCT CMI.CharacterID)) < @HardPlayerCap
					OR COUNT(DISTINCT CASE WHEN CMI.CharacterID = @CharacterID THEN CMI.CharacterID END) > 0
				ORDER BY CASE WHEN MI.Status = 2 THEN 0 ELSE 1 END,
					GREATEST(COALESCE(MI.NumberOfReportedPlayers, 0), COUNT(DISTINCT CMI.CharacterID)),
					MI.MapInstanceID
				LIMIT 1";

		//Postgres needs = ANY(@MapInstances), not the GenericQueries "IN @MapInstances" form. Dapper only
		//text-expands an enumerable parameter into "(@p1,@p2,...)" for providers without array support; for
		//Npgsql it binds the list as a single native array and leaves the SQL untouched, so "IN @MapInstances"
		//reaches Postgres verbatim as "IN $1" and fails to parse.
		public static readonly string RemoveCharacterFromInstances = @"DELETE FROM CharOnMapInstance WHERE CustomerGUID = @CustomerGUID AND MapInstanceID = ANY(@MapInstances)";

		public static readonly string RemoveMapInstances = @"DELETE FROM MapInstances WHERE CustomerGUID = @CustomerGUID AND MapInstanceID = ANY(@MapInstances)";

        public static readonly string GetZoneInstanceStatusForShutdown = @"SELECT Status
                FROM MapInstances
                WHERE CustomerGUID = @CustomerGUID
                  AND MapInstanceID = @ZoneInstanceID
                FOR UPDATE";

        public static readonly string AddZone = @"INSERT INTO Maps
                (CustomerGUID, MapName, MapData, Width, Height, ZoneName, WorldCompContainsFilter, WorldCompListFilter, SoftPlayerCap, HardPlayerCap, MapMode, MinutesToShutdownAfterEmpty)
                VALUES
                (@CustomerGUID, @MapName, @MapData, 1, 1, @ZoneName, COALESCE(@WorldCompContainsFilter, ''), COALESCE(@WorldCompListFilter, ''), @SoftPlayerCap, @HardPlayerCap, @MapMode, @MinutesToShutdownAfterEmpty)";

        public static readonly string UpdateZone = @"UPDATE Maps
                SET MapName = @MapName,
                    MapData = @MapData,
                    ZoneName = @ZoneName,
                    WorldCompContainsFilter = COALESCE(@WorldCompContainsFilter, ''),
                    WorldCompListFilter = COALESCE(@WorldCompListFilter, ''),
                    SoftPlayerCap = @SoftPlayerCap,
                    HardPlayerCap = @HardPlayerCap,
                    MapMode = @MapMode,
                    MinutesToShutdownAfterEmpty = @MinutesToShutdownAfterEmpty
                WHERE CustomerGUID = @CustomerGUID
                  AND MapID = @MapID";

        //Idle shutdown, rechecked at the moment of the transition: the launcher decides from a snapshot that can be a
        //whole monitor tick old, and a player routed here since then holds a CharOnMapInstance reservation that the
        //zone server has not reported yet. The idle test matches ServerLauncherHealthMonitoring.ShouldShutdownZoneInstance.
        public static readonly string BeginIdleZoneInstanceShutdown = @"UPDATE MapInstances MI
                SET Status = 3
                FROM Maps M
                WHERE MI.CustomerGUID = @CustomerGUID
                  AND MI.MapInstanceID = @MapInstanceID
                  AND M.CustomerGUID = MI.CustomerGUID
                  AND M.MapID = MI.MapID
                  AND MI.Status = 2
                  AND MI.NumberOfReportedPlayers = 0
                  AND M.MinutesToShutdownAfterEmpty > 0
                  AND MI.LastServerEmptyDate IS NOT NULL
                  AND MI.LastServerEmptyDate <= NOW()::TIMESTAMP - make_interval(mins => M.MinutesToShutdownAfterEmpty)
                  AND NOT EXISTS (
                      SELECT 1
                      FROM CharOnMapInstance CMI
                      WHERE CMI.CustomerGUID = MI.CustomerGUID
                        AND CMI.MapInstanceID = MI.MapInstanceID
                  )";

        public static readonly string RemoveCharactersFromZoneInstance = @"DELETE FROM CharOnMapInstance
                WHERE CustomerGUID = @CustomerGUID
                  AND MapInstanceID = @ZoneInstanceID
                  AND EXISTS (
                      SELECT 1
                      FROM MapInstances
                      WHERE CustomerGUID = @CustomerGUID
                        AND MapInstanceID = @ZoneInstanceID
                        AND Status = 3
                  )";

        public static readonly string RemoveZoneInstance = @"DELETE FROM MapInstances
                WHERE CustomerGUID = @CustomerGUID
                  AND MapInstanceID = @ZoneInstanceID
                  AND Status = 3";

		#endregion

        #region Action House

        public static readonly string GetActionHousePlayerItems = @"WITH character_check AS (
            SELECT CharacterID,
                CASE
                    WHEN CharacterID IS NULL THEN 'Character not found'
                    ELSE NULL
                END AS ErrorMessage
            FROM Characters
            WHERE CustomerGUID = @CustomerGUID AND CharName = @CharacterName
        ),
        action_house_items AS (
            SELECT
                AHPI.SlotIndex,
                AHPI.ItemIDTag,
                AHPI.InProgressQuantity,
                AHPI.TotalQuantity,
                AHPI.SetPrice,
                AHPI.TotalItemQuantityInStorage,
                AHPI.TotalCurrencyInStorage,
                AHPI.ActionHouseActionID
            FROM ActionHousePlayerItem AHPI
            JOIN character_check cc ON AHPI.CharacterID = cc.CharacterID
            WHERE AHPI.CustomerGUID = @CustomerGUID
        )
        SELECT
            CASE
                WHEN cc.ErrorMessage IS NOT NULL THEN cc.ErrorMessage
                WHEN NOT EXISTS (SELECT 1 FROM action_house_items) THEN 'No items found'
                ELSE NULL
            END AS ErrorMessage,
            CASE
                WHEN cc.ErrorMessage IS NULL AND EXISTS (SELECT 1 FROM action_house_items) THEN 'Items retrieved successfully'
                ELSE NULL
            END AS SuccessMessage,
            ahi.*
        FROM character_check cc
        LEFT JOIN action_house_items ahi ON 1=1;";

        // True when another instance holds the character and the caller holds no row of its own. A join reserves
        // the destination's row while the source's stays, so until AddCharacterToMapInstanceByCharName swaps them
        // the source still owns the character and its saves land.
        public static string IsCharacterOwnedByOtherZoneInstance = @"
            SELECT EXISTS (
                SELECT 1
                FROM CharOnMapInstance COMI
                INNER JOIN Characters C
                    ON C.CharacterID = COMI.CharacterID
                   AND C.CustomerGUID = COMI.CustomerGUID
                WHERE C.CustomerGUID = @CustomerGUID
                  AND C.CharName = @CharName
                  AND COMI.MapInstanceID <> @CallerZoneInstanceID
                  AND NOT EXISTS (
                      SELECT 1
                      FROM CharOnMapInstance Own
                      WHERE Own.CustomerGUID = COMI.CustomerGUID
                        AND Own.CharacterID = COMI.CharacterID
                        AND Own.MapInstanceID = @CallerZoneInstanceID)
            );";

        public static readonly string GetCharGuidByCharName = @"SELECT C.CharGuid::TEXT AS CharGuid
                FROM Characters C
                WHERE C.CharName = @CharName
                  AND C.CustomerGUID = @CustomerGUID";

        // InstanceId goes back to UE in its own 32-digit form (FGuid Digits).
        public static readonly string GetCharInventoryByCharName = @"SELECT CII.ItemIDTag, CII.Quantity, CII.InSlotNumber, CII.CustomData,
                UPPER(REPLACE(CII.InstanceId::TEXT, '-', '')) AS InstanceId
                FROM CharInventoryItems CII
                INNER JOIN Characters C ON C.CustomerGUID = CII.CustomerGUID AND C.CharName = @CharName
                INNER JOIN CharInventory CI ON CI.CustomerGUID = C.CustomerGUID AND CI.CharacterID = C.CharacterID
                WHERE CII.CharInventoryID = CI.CharInventoryID
                AND CII.CUstomerGUID = @CustomerGUID";

        // Makes one inventory's items equal to the given arrays (one element per item) and writes only the slots that
        // differ: an unchanged bag writes no row. Run it with the Characters row locked, as every bag write does.
        // A slot given twice must fail as a unique violation on CharInventoryItems: CreateShop and VendorTrade catch
        // that one. So the insert is a plain one, not ON CONFLICT (which raises 21000, or nothing when both copies equal
        // the stored row), and Copies sends every copy of such a slot to it whatever is stored there.
        // The three writes see the rows as they were before the statement and never touch the same slot.
        public static readonly string ReplaceInventoryItems = @"WITH Incoming AS (
                    SELECT I.InSlotNumber, I.ItemIDTag, I.Quantity, I.CustomData, I.InstanceId,
                        COUNT(*) OVER (PARTITION BY I.InSlotNumber) AS Copies
                    FROM unnest(@InSlotNumbers::int[], @ItemIDTags::text[], @Quantities::int[], @CustomDatas::text[], @InstanceIds::uuid[])
                        AS I(InSlotNumber, ItemIDTag, Quantity, CustomData, InstanceId)
                ), Removed AS (
                    DELETE FROM CharInventoryItems CII
                    WHERE CII.CustomerGUID = @CustomerGUID AND CII.CharInventoryID = @CharInventoryID
                        AND NOT EXISTS (SELECT 1 FROM Incoming I WHERE I.InSlotNumber = CII.InSlotNumber)
                ), Changed AS (
                    UPDATE CharInventoryItems CII
                    SET ItemIDTag = I.ItemIDTag, Quantity = I.Quantity, CustomData = I.CustomData, InstanceId = I.InstanceId
                    FROM Incoming I
                    WHERE CII.CustomerGUID = @CustomerGUID AND CII.CharInventoryID = @CharInventoryID
                        AND CII.InSlotNumber = I.InSlotNumber AND I.Copies = 1
                        AND (CII.ItemIDTag, CII.Quantity, CII.CustomData, CII.InstanceId)
                            IS DISTINCT FROM (I.ItemIDTag, I.Quantity, I.CustomData, I.InstanceId)
                )
                INSERT INTO CharInventoryItems
                    (CustomerGUID, CharInventoryID, ItemIDTag, Quantity, InSlotNumber, CustomData, InstanceId)
                SELECT @CustomerGUID, @CharInventoryID, I.ItemIDTag, I.Quantity, I.InSlotNumber, I.CustomData, I.InstanceId
                FROM Incoming I
                WHERE I.Copies > 1
                    OR NOT EXISTS (SELECT 1 FROM CharInventoryItems CII
                        WHERE CII.CustomerGUID = @CustomerGUID AND CII.CharInventoryID = @CharInventoryID
                            AND CII.InSlotNumber = I.InSlotNumber)";

        // Save order: the bag's (Characters.InventorySaveSeq and InventorySaveSeqOwner, AddInventorySaveSeq_2026-11-14.sql)
        // and that of UpdateCharacterData's quests and stats (ProgressSaveSeq and ProgressSaveSeqOwner,
        // AddProgressSaveSeq_2026-12-15.sql). All run with the Characters row locked FOR UPDATE by the same transaction,
        // so the values read are the ones the write is decided against: saves, claims and restore all take that lock
        // before changing any of them. Only a save that sends a SaveSeq runs them: a save without one touches neither
        // the columns nor these queries. CurrentOwner is NULL for a character nobody has claimed.
        public static readonly string GetSaveOrder = @"SELECT C.InventorySaveSeq, C.InventorySaveSeqOwner,
                    C.ProgressSaveSeq, C.ProgressSaveSeqOwner, CO.OwnerToken AS CurrentOwner
                FROM Characters C
                LEFT JOIN CharacterOwners CO ON CO.CustomerGUID = C.CustomerGUID AND CO.CharacterID = C.CharacterID
                WHERE C.CustomerGUID = @CustomerGUID AND C.CharacterID = @CharacterID";

        public static readonly string SetInventorySaveOrder = @"UPDATE Characters
                SET InventorySaveSeq = @SaveSeq, InventorySaveSeqOwner = @OwnerToken
                WHERE CustomerGUID = @CustomerGUID AND CharacterID = @CharacterID";

        public static readonly string SetProgressSaveOrder = @"UPDATE Characters
                SET ProgressSaveSeq = @SaveSeq, ProgressSaveSeqOwner = @OwnerToken
                WHERE CustomerGUID = @CustomerGUID AND CharacterID = @CharacterID";

        // The order of the quest rows a reward claim wrote, kept per row because a claim carries no other quests and no
        // stats (AddQuestClaimSaveSeq_2026-12-20.sql). Same row lock and same SaveSeq rule as the orders above.
        public static readonly string GetQuestClaimOrders = @"SELECT QuestIDTag, ClaimSaveSeq, ClaimSaveSeqOwner
                FROM CharQuests
                WHERE CustomerGUID = @CustomerGUID AND CharacterID = @CharacterID AND ClaimSaveSeq IS NOT NULL";

        public static readonly string SetQuestClaimOrder = @"UPDATE CharQuests
                SET ClaimSaveSeq = @SaveSeq, ClaimSaveSeqOwner = @OwnerToken
                WHERE CustomerGUID = @CustomerGUID AND CharacterID = @CharacterID AND QuestIDTag = ANY(@QuestIDTags)";
        }

        #endregion
}
