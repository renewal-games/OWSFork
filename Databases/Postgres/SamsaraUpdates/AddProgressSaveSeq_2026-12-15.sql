-- Order for the quests and stats of combined character saves (issue #343).
--
-- UpdateCharacterData writes quests, the bag and stats in one transaction, and two of them take turns on the Characters
-- row lock in the order they reach it, not the order the zone server sent them. InventorySaveSeq
-- (AddInventorySaveSeq_2026-11-14.sql) kept an older save's bag out, but its quests and stats were still written, so
-- level, stats and quest state could go back to the older snapshot.
--
-- The bag order cannot be reused for them: a newer bag-only save (UpdateCharacterInventory) moves InventorySaveSeq past
-- a combined save that still carries the latest quests and stats. ProgressSaveSeq is the SaveSeq of the last combined
-- save whose quests and stats were written with one, and ProgressSaveSeqOwner the CharacterOwners.OwnerToken that sent
-- it (NULL for a save without a token). Same owner rules as the bag order, except that the same SaveSeq sent again is
-- written: only a SaveSeq below the stored one is superseded. Saves without a SaveSeq neither read nor change either
-- column. 0 = no such save yet.
--
-- Idempotent: safe to run more than once.
ALTER TABLE Characters ADD COLUMN IF NOT EXISTS ProgressSaveSeq BIGINT NOT NULL DEFAULT 0;
ALTER TABLE Characters ADD COLUMN IF NOT EXISTS ProgressSaveSeqOwner UUID NULL;
