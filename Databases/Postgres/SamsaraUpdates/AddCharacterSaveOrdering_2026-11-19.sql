-- Save ordering for stats, quests and abilities (issue #247).
--
-- These saves upsert only the keys they carry, and each one locks the character row, checks the owner and zone, then
-- writes. The lock orders the writes but not the snapshots: a save that was built first but reached the lock last
-- replaced the newer values of every key it carried.
--
-- Each row now records the save that last wrote it: the caller's CharacterOwners token, the SaveSequence the caller
-- gave its snapshot (if it sends one), and when CharacterPersistence received the save. A later save from the same
-- token writes a key only if it is newer: by SaveSequence when both saves carry one, else by receipt time. A save from
-- a different token writes it unless the stored token is the current owner's (a replaced owner's late save during the
-- handover window cannot undo the new owner's write). Rows written before this script have no version, so the next
-- save writes them. See PostgresQueries.SaveOrderSet.
--
-- Whether a token's saves are ordered by SaveSequence is fixed when the zone server claims the character
-- (ClaimCharacter with SequencedSaves) and kept for the token's life, through a handover too: SequencedSaves for the
-- current OwnerToken, PreviousOwnerSequencedSaves for PreviousOwnerToken. A sequenced token's saves without a
-- SaveSequence are refused; a token claimed without it (every token claimed before this script) has its saves ordered
-- by receipt, and any SaveSequence it sends is not used. Its combined saves and reward claims store their SaveSeq in the
-- SaveSequence column instead, and two of those are ordered by it, as Characters.ProgressSaveSeq orders combined saves
-- (AddProgressSaveSeq_2026-12-15.sql). HighestSaveSequence keeps the highest number that wrote the row or lost to
-- it: a later save without a number clears SaveSequence, and a combined save older than the one before it, or sent again
-- after losing the row, must still be told apart. A combined save older than one its token already stored has
-- SaveReceivedAt -infinity on the rows it writes, since its receipt time says nothing about its place in the order.
--
-- Idempotent: safe to run more than once.
ALTER TABLE CharStats ADD COLUMN IF NOT EXISTS SaveOwnerToken UUID NULL;
ALTER TABLE CharStats ADD COLUMN IF NOT EXISTS SaveSequence BIGINT NULL;
ALTER TABLE CharStats ADD COLUMN IF NOT EXISTS SaveReceivedAt TIMESTAMPTZ NULL;
ALTER TABLE CharStats ADD COLUMN IF NOT EXISTS HighestSaveSequence BIGINT NULL;

ALTER TABLE CharQuests ADD COLUMN IF NOT EXISTS SaveOwnerToken UUID NULL;
ALTER TABLE CharQuests ADD COLUMN IF NOT EXISTS SaveSequence BIGINT NULL;
ALTER TABLE CharQuests ADD COLUMN IF NOT EXISTS SaveReceivedAt TIMESTAMPTZ NULL;
ALTER TABLE CharQuests ADD COLUMN IF NOT EXISTS HighestSaveSequence BIGINT NULL;

ALTER TABLE CharAbilities ADD COLUMN IF NOT EXISTS SaveOwnerToken UUID NULL;
ALTER TABLE CharAbilities ADD COLUMN IF NOT EXISTS SaveSequence BIGINT NULL;
ALTER TABLE CharAbilities ADD COLUMN IF NOT EXISTS SaveReceivedAt TIMESTAMPTZ NULL;
ALTER TABLE CharAbilities ADD COLUMN IF NOT EXISTS HighestSaveSequence BIGINT NULL;

ALTER TABLE CharacterOwners ADD COLUMN IF NOT EXISTS SequencedSaves BOOLEAN NOT NULL DEFAULT FALSE;
ALTER TABLE CharacterOwners ADD COLUMN IF NOT EXISTS PreviousOwnerSequencedSaves BOOLEAN NOT NULL DEFAULT FALSE;
