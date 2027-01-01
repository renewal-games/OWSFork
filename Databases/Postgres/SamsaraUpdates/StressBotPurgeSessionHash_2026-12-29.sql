-- Login and logout audit rows now carry the SHA-256 of the session GUID ('sessionHash') instead of the GUID
-- ('userSessionGuid'), which is a bearer credential that every moderator could read. This script rewrites the rows
-- already stored and makes PurgeStressBots find the bots' user_logout rows by the hash.
--
-- HashAuditSessionGuids replaces the GUID in the public API's login and logout rows with what the handlers now write:
-- 'sessionHash' and 'session', its first 8 characters ('none' and null for a refused login). Other fields stay. Returns
-- the number of rows changed. An older public API that is still running after this script adds rows with the GUID, so
-- run it once more when the new one has replaced it: SELECT HashAuditSessionGuids();
--
-- Idempotent: safe to run more than once.
CREATE OR REPLACE FUNCTION HashAuditSessionGuids()
    RETURNS BIGINT
    LANGUAGE plpgsql
AS
$$
DECLARE
    _Count BIGINT;
BEGIN
    -- The hash is GrpcSessionAuth.SessionHash: of the GUID in lowercase with hyphens, in lowercase hex.
    UPDATE AuditLog A
    SET Detail = ((O.Detail - 'userSessionGuid')
        || jsonb_build_object('session', COALESCE(LEFT(O.SessionHash, 8), 'none'), 'sessionHash', O.SessionHash))::TEXT
    FROM (SELECT J.AuditLogID, J.Detail,
                 ENCODE(SHA256(CONVERT_TO(NULLIF(NULLIF(LOWER(J.Detail ->> 'userSessionGuid'), ''),
                                                 '00000000-0000-0000-0000-000000000000'), 'UTF8')), 'hex') AS SessionHash
          FROM (SELECT L.AuditLogID, SamsaraTryJsonb(L.Detail) AS Detail
                FROM AuditLog L
                WHERE L.Source = 'publicapi'
                  AND L.Action IN ('user_login', 'user_logout')
                  AND L.Detail LIKE '%"userSessionGuid"%') J
          WHERE J.Detail ? 'userSessionGuid') O
    WHERE A.AuditLogID = O.AuditLogID;
    GET DIAGNOSTICS _Count = ROW_COUNT;
    RETURN _Count;
END
$$;

SELECT HashAuditSessionGuids();

-- Replaces AddStressBotPurge_2026-11-04's PurgeStressBots. Two things change. It matches logout rows by the session hash
-- as well as by the GUID, which rows from an older public API can still hold; the 8-character 'session' is for people to
-- read, as 32 bits are too few to delete by. And a login row is a bot's only when it is a password login: a Steam
-- login's Actor is the player's display name, which can be anything, a bot's email included.
--
-- PurgeStressBots removes the zone stress test's bot accounts and every row they own or wrote, in one transaction.
-- The stress test seeds them before a run and purges them after it (ragna-remake
-- Tools/Agent/Plans/2026-11-03-zone-stress-test.md).
--
-- Bot accounts: email @stressbots.invalid with first name Stress, and the legacy headless bots
-- (ss_bot<N>@samsara.local, first name Headless, last name Bot<N>). Characters are selected by owner account only.
-- Name-keyed rows match (CustomerGUID, lower name), as character names are unique per customer ignoring case.
-- Audit rows match a bot only where the actor or target is a character name, or by the bot's session GUID or its hash.
-- Rows real players wrote stay: a whisper to a bot, a report about a bot. A party that keeps a real member keeps its
-- row, and leadership passes to its lowest remaining CharacterID as RemoveCharacter does. There is no orphan or
-- empty-party sweep; those touch other owners' rows. A real buyer's purchase in a bot's shop goes with the shop,
-- as in PurgePIEAccounts.
--
-- Raises, and removes nothing, when a selected account's role is not Player or a Stress account owns a character
-- whose name is not SSBot<digits>. Tables an older schema lacks are skipped. Returns a row count per step.
--
-- Idempotent: safe to run more than once.
CREATE OR REPLACE FUNCTION PurgeStressBots()
    RETURNS TABLE (What TEXT, Removed BIGINT)
    LANGUAGE plpgsql
AS
$$
DECLARE
    _Step  TEXT[];
    _Count BIGINT;
    _Bad   TEXT;
BEGIN
    PERFORM set_config('client_min_messages', 'warning', true);
    DROP TABLE IF EXISTS StressUsers, StressChars, StressSessions, StressSessionHashes, StressShops, StressShopOps, StressParties;

    CREATE TEMP TABLE StressUsers ON COMMIT DROP AS
    SELECT U.CustomerGUID, U.UserGUID, LOWER(TRIM(U.Email)) AS Email, U.FirstName, U.Role
    FROM Users U
    WHERE (LOWER(TRIM(U.Email)) LIKE '%@stressbots.invalid' AND U.FirstName = 'Stress')
       OR (LOWER(TRIM(U.Email)) ~ '^ss_bot[0-9]+@samsara\.local$' AND U.FirstName = 'Headless'
           AND U.LastName ~ '^Bot[0-9]+$');

    SELECT string_agg(Email, ', ') INTO _Bad FROM StressUsers WHERE LOWER(TRIM(Role)) <> 'player';
    IF _Bad IS NOT NULL THEN
        RAISE EXCEPTION 'PurgeStressBots: refusing; these accounts are not Players: %', _Bad;
    END IF;

    CREATE TEMP TABLE StressChars ON COMMIT DROP AS
    SELECT C.CustomerGUID, C.CharacterID, LOWER(C.CharName) AS CharName, S.FirstName
    FROM Characters C
             JOIN StressUsers S ON S.CustomerGUID = C.CustomerGUID AND S.UserGUID = C.UserGUID;

    SELECT string_agg(CharName, ', ') INTO _Bad
    FROM StressChars
    WHERE FirstName = 'Stress' AND CharName !~ '^ssbot[0-9]+$';
    IF _Bad IS NOT NULL THEN
        RAISE EXCEPTION 'PurgeStressBots: refusing; stress accounts own characters not named SSBot<N>: %', _Bad;
    END IF;

    -- The bots' sessions: the live ones, plus every one their password logins recorded in the audit log. A refused
    -- login records the empty GUID, which other accounts' logouts share, or no hash.
    CREATE TEMP TABLE StressSessions ON COMMIT DROP AS
    SELECT S.CustomerGUID, S.UserSessionGUID::TEXT AS SessionGUID
    FROM UserSessions S
    WHERE S.UserGUID IN (SELECT UserGUID FROM StressUsers)
    UNION
    SELECT A.CustomerGUID, LOWER(SamsaraTryJsonb(A.Detail) ->> 'userSessionGuid')
    FROM AuditLog A
    WHERE A.Action = 'user_login'
      AND A.Target = 'password'
      AND (A.CustomerGUID, LOWER(TRIM(A.Actor))) IN (SELECT CustomerGUID, Email FROM StressUsers)
      AND SamsaraTryJsonb(A.Detail) ->> 'userSessionGuid' NOT IN ('', '00000000-0000-0000-0000-000000000000');

    -- The same sessions as hashes: GrpcSessionAuth.SessionHash, the SHA-256 of the GUID in lowercase hex. A session's
    -- login row can still hold the GUID while its logout row holds the hash.
    CREATE TEMP TABLE StressSessionHashes ON COMMIT DROP AS
    SELECT S.CustomerGUID, ENCODE(SHA256(CONVERT_TO(S.SessionGUID, 'UTF8')), 'hex') AS SessionHash
    FROM StressSessions S
    UNION
    SELECT A.CustomerGUID, SamsaraTryJsonb(A.Detail) ->> 'sessionHash'
    FROM AuditLog A
    WHERE A.Action = 'user_login'
      AND A.Target = 'password'
      AND (A.CustomerGUID, LOWER(TRIM(A.Actor))) IN (SELECT CustomerGUID, Email FROM StressUsers)
      AND SamsaraTryJsonb(A.Detail) ->> 'sessionHash' <> '';

    CREATE TEMP TABLE StressShops ON COMMIT DROP AS
    SELECT S.PlayerShopID
    FROM PlayerShops S
             JOIN StressUsers U ON U.CustomerGUID = S.CustomerGUID AND U.UserGUID = S.OwnerUserGUID;

    -- Shop replay records: purchases by id, shop opens and closes by the shop id in their result.
    CREATE TEMP TABLE StressShopOps ON COMMIT DROP AS
    SELECT P.CustomerGUID, P.OperationId
    FROM PlayerShopPurchases P
    WHERE P.PlayerShopID IN (SELECT PlayerShopID FROM StressShops)
       OR (P.CustomerGUID, P.BuyerCharacterID) IN (SELECT CustomerGUID, CharacterID FROM StressChars)
    UNION
    SELECT O.CustomerGUID, O.OperationId
    FROM PlayerShopOperations O
    WHERE O.OpType IN ('CreateShop', 'CloseShop')
      AND SamsaraTryJsonb(O.ResultJson) ->> 'PlayerShopID' IN (SELECT PlayerShopID::TEXT FROM StressShops);

    -- Parties whose members are all bots; a party with a real member keeps its row.
    CREATE TEMP TABLE StressParties ON COMMIT DROP AS
    SELECT DISTINCT M.CustomerGUID, M.PartyID
    FROM PartyMember M
             JOIN StressChars C ON C.CustomerGUID = M.CustomerGUID AND C.CharacterID = M.CharacterID
    WHERE NOT EXISTS (SELECT 1
                      FROM PartyMember O
                      WHERE O.CustomerGUID = M.CustomerGUID
                        AND O.PartyID = M.PartyID
                        AND NOT EXISTS (SELECT 1 FROM StressChars B
                                        WHERE B.CustomerGUID = O.CustomerGUID AND B.CharacterID = O.CharacterID));

    -- {table that must exist, label, statement}, in foreign-key order. A step whose table is missing is skipped.
    FOREACH _Step SLICE 1 IN ARRAY ARRAY [
        ['PlayerShopPurchases', 'PlayerShopPurchases', $q$DELETE FROM PlayerShopPurchases
            WHERE PlayerShopID IN (SELECT PlayerShopID FROM StressShops)
               OR (CustomerGUID, BuyerCharacterID) IN (SELECT CustomerGUID, CharacterID FROM StressChars)$q$],
        ['PlayerShopOperations', 'PlayerShopOperations', $q$DELETE FROM PlayerShopOperations
            WHERE (CustomerGUID, OperationId) IN (SELECT CustomerGUID, OperationId FROM StressShopOps)$q$],
        ['PlayerShopItems', 'PlayerShopItems', $q$DELETE FROM PlayerShopItems WHERE PlayerShopID IN (SELECT PlayerShopID FROM StressShops)$q$],
        ['PlayerShops', 'PlayerShops', $q$DELETE FROM PlayerShops WHERE PlayerShopID IN (SELECT PlayerShopID FROM StressShops)$q$],
        ['CharAbilityBarAbilities', 'CharAbilityBarAbilities', $q$DELETE FROM CharAbilityBarAbilities
            WHERE (CustomerGUID, CharAbilityBarID) IN
                  (SELECT B.CustomerGUID, B.CharAbilityBarID FROM CharAbilityBars B
                   JOIN StressChars C ON C.CustomerGUID = B.CustomerGUID AND C.CharacterID = B.CharacterID)$q$],
        ['CharAbilityBars', 'CharAbilityBars', $q$DELETE FROM CharAbilityBars WHERE (CustomerGUID, CharacterID) IN (SELECT CustomerGUID, CharacterID FROM StressChars)$q$],
        ['CharHasAbilities', 'CharHasAbilities', $q$DELETE FROM CharHasAbilities WHERE (CustomerGUID, CharacterID) IN (SELECT CustomerGUID, CharacterID FROM StressChars)$q$],
        ['CharHasItems', 'CharHasItems', $q$DELETE FROM CharHasItems WHERE (CustomerGUID, CharacterID) IN (SELECT CustomerGUID, CharacterID FROM StressChars)$q$],
        ['CharEquipmentItems', 'CharEquipmentItems', $q$DELETE FROM CharEquipmentItems WHERE (CustomerGUID, CharacterID) IN (SELECT CustomerGUID, CharacterID FROM StressChars)$q$],
        ['CharInventoryCurrency', 'CharInventoryCurrency', $q$DELETE FROM CharInventoryCurrency
            WHERE CharInventoryID IN (SELECT I.CharInventoryID FROM CharInventory I
                                      JOIN StressChars C ON C.CustomerGUID = I.CustomerGUID AND C.CharacterID = I.CharacterID)$q$],
        ['CharInventoryItems', 'CharInventoryItems', $q$DELETE FROM CharInventoryItems
            WHERE (CustomerGUID, CharInventoryID) IN
                  (SELECT I.CustomerGUID, I.CharInventoryID FROM CharInventory I
                   JOIN StressChars C ON C.CustomerGUID = I.CustomerGUID AND C.CharacterID = I.CharacterID)$q$],
        ['CharInventory', 'CharInventory', $q$DELETE FROM CharInventory WHERE (CustomerGUID, CharacterID) IN (SELECT CustomerGUID, CharacterID FROM StressChars)$q$],
        ['CharOnMapInstance', 'CharOnMapInstance', $q$DELETE FROM CharOnMapInstance WHERE (CustomerGUID, CharacterID) IN (SELECT CustomerGUID, CharacterID FROM StressChars)$q$],
        ['ChatGroupUsers', 'ChatGroupUsers', $q$DELETE FROM ChatGroupUsers WHERE (CustomerGUID, CharacterID) IN (SELECT CustomerGUID, CharacterID FROM StressChars)$q$],
        ['CustomCharacterData', 'CustomCharacterData', $q$DELETE FROM CustomCharacterData WHERE (CustomerGUID, CharacterID) IN (SELECT CustomerGUID, CharacterID FROM StressChars)$q$],
        ['PlayerGroupCharacters', 'PlayerGroupCharacters', $q$DELETE FROM PlayerGroupCharacters WHERE (CustomerGUID, CharacterID) IN (SELECT CustomerGUID, CharacterID FROM StressChars)$q$],
        ['PlayerGroupMember', 'PlayerGroupMember', $q$DELETE FROM PlayerGroupMember WHERE (CustomerGUID, CharacterID) IN (SELECT CustomerGUID, CharacterID FROM StressChars)$q$],
        ['GuildMember', 'GuildMember', $q$DELETE FROM GuildMember WHERE (CustomerGUID, CharacterID) IN (SELECT CustomerGUID, CharacterID FROM StressChars)$q$],
        ['PartyMember', 'PartyMember leaders handed over', $q$UPDATE PartyMember M
            SET PartyLeader = (M.CharacterID = H.NextLeader),
                PartyRole   = CASE WHEN M.CharacterID = H.NextLeader THEN 2 ELSE 0 END
            FROM (SELECT L.CustomerGUID, L.PartyID, MIN(O.CharacterID) AS NextLeader
                  FROM PartyMember L
                           JOIN StressChars B ON B.CustomerGUID = L.CustomerGUID AND B.CharacterID = L.CharacterID
                           JOIN PartyMember O ON O.CustomerGUID = L.CustomerGUID AND O.PartyID = L.PartyID
                  WHERE L.PartyLeader
                    AND NOT EXISTS (SELECT 1 FROM StressChars X
                                    WHERE X.CustomerGUID = O.CustomerGUID AND X.CharacterID = O.CharacterID)
                  GROUP BY L.CustomerGUID, L.PartyID) H
            WHERE M.CustomerGUID = H.CustomerGUID AND M.PartyID = H.PartyID$q$],
        ['PartyMember', 'PartyMember', $q$DELETE FROM PartyMember WHERE (CustomerGUID, CharacterID) IN (SELECT CustomerGUID, CharacterID FROM StressChars)$q$],
        ['Party', 'Party', $q$DELETE FROM Party P
            WHERE EXISTS (SELECT 1 FROM StressParties S WHERE S.CustomerGUID = P.CustomerGUID AND S.PartyID = P.PartyID)$q$],
        ['CharStats', 'CharStats', $q$DELETE FROM CharStats WHERE (CustomerGUID, CharacterID) IN (SELECT CustomerGUID, CharacterID FROM StressChars)$q$],
        ['CharAbilities', 'CharAbilities', $q$DELETE FROM CharAbilities WHERE (CustomerGUID, CharacterID) IN (SELECT CustomerGUID, CharacterID FROM StressChars)$q$],
        ['CharQuests', 'CharQuests', $q$DELETE FROM CharQuests WHERE (CustomerGUID, CharacterID) IN (SELECT CustomerGUID, CharacterID FROM StressChars)$q$],
        ['JoinTickets', 'JoinTickets', $q$DELETE FROM JoinTickets WHERE (CustomerGUID, UserGUID) IN (SELECT CustomerGUID, UserGUID FROM StressUsers)$q$],
        ['CharacterOwners', 'CharacterOwners', $q$DELETE FROM CharacterOwners WHERE (CustomerGUID, CharacterID) IN (SELECT CustomerGUID, CharacterID FROM StressChars)$q$],
        ['LivePositions', 'LivePositions', $q$DELETE FROM LivePositions
            WHERE (CustomerGUID, LOWER(CharacterName)) IN (SELECT CustomerGUID, CharName FROM StressChars)$q$],
        ['GameEvents', 'GameEvents', $q$DELETE FROM GameEvents
            WHERE (CustomerGUID, LOWER(CharacterName)) IN (SELECT CustomerGUID, CharName FROM StressChars)$q$],
        ['ZoneCommands', 'ZoneCommands', $q$DELETE FROM ZoneCommands
            WHERE (CustomerGUID, LOWER(CharacterName)) IN (SELECT CustomerGUID, CharName FROM StressChars)$q$],
        ['ChatLog', 'ChatLog', $q$DELETE FROM ChatLog
            WHERE SenderUserGUID IN (SELECT UserGUID FROM StressUsers)
               OR (SenderUserGUID IS NULL
                   AND (CustomerGUID, LOWER(SenderName)) IN (SELECT CustomerGUID, CharName FROM StressChars))$q$],
        ['PlayerReports', 'PlayerReports', $q$DELETE FROM PlayerReports
            WHERE ReporterUserGUID IN (SELECT UserGUID FROM StressUsers)
               OR (ReporterUserGUID IS NULL
                   AND (CustomerGUID, LOWER(ReporterName)) IN (SELECT CustomerGUID, CharName FROM StressChars))$q$],
        ['AccountSanctions', 'AccountSanctions', $q$DELETE FROM AccountSanctions WHERE UserGUID IN (SELECT UserGUID FROM StressUsers)$q$],
        -- user_login with Target "password": Actor is the typed email. zone_join, trade_completed: Actor (and trade
        -- Target) are characters. user_logout: the session GUID or its hash in Detail ties it to the bot; Actor
        -- ("unknown" after an expired session, for players too) and Target may not.
        ['AuditLog', 'AuditLog', $q$DELETE FROM AuditLog A
            WHERE (A.Action = 'user_login'
                   AND A.Target = 'password'
                   AND (A.CustomerGUID, LOWER(TRIM(A.Actor))) IN (SELECT CustomerGUID, Email FROM StressUsers))
               OR (A.Action IN ('zone_join', 'trade_completed')
                   AND (A.CustomerGUID, LOWER(A.Actor)) IN (SELECT CustomerGUID, CharName FROM StressChars))
               OR (A.Action = 'trade_completed'
                   AND (A.CustomerGUID, LOWER(A.Target)) IN (SELECT CustomerGUID, CharName FROM StressChars))
               OR (A.Action = 'user_logout'
                   AND (A.CustomerGUID, LOWER(SamsaraTryJsonb(A.Detail) ->> 'userSessionGuid'))
                       IN (SELECT CustomerGUID, SessionGUID FROM StressSessions))
               OR (A.Action = 'user_logout'
                   AND (A.CustomerGUID, SamsaraTryJsonb(A.Detail) ->> 'sessionHash')
                       IN (SELECT CustomerGUID, SessionHash FROM StressSessionHashes))$q$],
        ['Characters', 'Characters', $q$DELETE FROM Characters WHERE (CustomerGUID, CharacterID) IN (SELECT CustomerGUID, CharacterID FROM StressChars)$q$],
        ['LoginQueue', 'LoginQueue', $q$DELETE FROM LoginQueue WHERE UserGUID IN (SELECT UserGUID FROM StressUsers)$q$],
        ['LoginFailures', 'LoginFailures', $q$DELETE FROM LoginFailures
            WHERE (CustomerGUID, LOWER(TRIM(Email))) IN (SELECT CustomerGUID, Email FROM StressUsers)$q$],
        ['UserSessions', 'UserSessions', $q$DELETE FROM UserSessions WHERE UserGUID IN (SELECT UserGUID FROM StressUsers)$q$],
        ['UsersInQueue', 'UsersInQueue', $q$DELETE FROM UsersInQueue WHERE UserGUID IN (SELECT UserGUID FROM StressUsers)$q$],
        ['Users', 'Users', $q$DELETE FROM Users WHERE UserGUID IN (SELECT UserGUID FROM StressUsers)$q$]
        ]
        LOOP
            IF to_regclass(_Step[1]) IS NOT NULL THEN
                EXECUTE _Step[3];
                GET DIAGNOSTICS _Count = ROW_COUNT;
                What := _Step[2];
                Removed := _Count;
                RETURN NEXT;
            END IF;
        END LOOP;
END
$$;
