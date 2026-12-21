-- Order for the quest rows a reward claim writes (issue #388).
--
-- CommitRewardClaim writes the bag and a few quest rows. Its SaveSeq moved Characters.InventorySaveSeq, so an older
-- combined save (UpdateCharacterData) landing after it had its bag skipped, but nothing ordered the quest rows: the
-- older save put the journal back to before the claim.
--
-- Characters.ProgressSaveSeq (AddProgressSaveSeq_2026-12-15.sql) cannot be moved by a claim: a claim carries no stats
-- and only its own quests, so the older save it outranks may still hold the newest of everything else. The order is
-- kept on the claimed rows instead. ClaimSaveSeq is the SaveSeq of the last claim that wrote the row with one, and
-- ClaimSaveSeqOwner the CharacterOwners.OwnerToken that sent it (NULL for a claim without a token). A combined save
-- the claim outranks skips that row only. NULL ClaimSaveSeq = no such claim wrote the row.
--
-- Idempotent: safe to run more than once.
ALTER TABLE CharQuests ADD COLUMN IF NOT EXISTS ClaimSaveSeq BIGINT NULL;
ALTER TABLE CharQuests ADD COLUMN IF NOT EXISTS ClaimSaveSeqOwner UUID NULL;
