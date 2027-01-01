-- Order for the standalone stats, quests, abilities, currency and custom data saves.
--
-- Each of these requests runs on its own connection and takes the Characters row lock in the order it reaches it, not
-- the order the zone server sent it. A save that timed out on the zone server can still be waiting here, so it could
-- commit after the newer save the zone sent in its place, and the next login then loaded the older data.
--
-- One row per character and part of it that is saved on its own: 'stats', 'quests', 'abilities',
-- 'currency' or 'custom:<CustomFieldName>'. SaveSeq is that of the last save written with one, and OwnerToken the
-- CharacterOwners.OwnerToken that sent it (NULL for a save without a token). The rule is the bag's
-- (AddInventorySaveSeq_2026-11-14.sql): a save from the same owner whose SaveSeq is not above the stored one writes
-- nothing, and owners are ordered by their claim. The parts are ordered apart from each other because a save carries
-- one of them only. Saves without a SaveSeq neither read nor change this table.
--
-- Idempotent: safe to run more than once.
CREATE TABLE IF NOT EXISTS CharacterSaveOrders
(
    CustomerGUID UUID   NOT NULL,
    CharacterID  INT    NOT NULL,
    SavedPart    TEXT   NOT NULL,
    SaveSeq      BIGINT NOT NULL,
    OwnerToken   UUID   NULL,
    CONSTRAINT PK_CharacterSaveOrders PRIMARY KEY (CustomerGUID, CharacterID, SavedPart),
    CONSTRAINT FK_CharacterSaveOrders_Characters FOREIGN KEY (CustomerGUID, CharacterID)
        REFERENCES Characters (CustomerGUID, CharacterID) ON DELETE CASCADE
);
