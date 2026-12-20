-- Guild storage becomes a persisted, server-owned transfer (code issue #188).
--
-- OWSGuild kept guild storage in a static in-memory dictionary and trusted the caller's guild, items and
-- quantities. Deposits and withdrawals now move items between CharInventoryItems and this table in one
-- transaction (GuildStorageRepository), so the table has to hold what the bag holds:
--   * a row is one stack taken out of a bag, not a running total per item. Rows are never merged, so a
--     withdrawal gives back stacks no larger than the game itself put in a bag slot;
--   * InstanceId is the bag row's item identity (CharInventoryItems.InstanceId). A whole bag row keeps it through
--     storage and back; a part split off a stack gets none, so no identity is ever held twice;
--   * SourceStackQuantity is the size of the bag stack the row came from. The game caps a bag stack at the item's
--     MaxStacks (at most 65535), so it is evidence of how large a stack of that item may be: a withdrawal packs
--     unidentified items of one kind into bag slots no larger than the largest SourceStackQuantity it takes from;
--   * a stack is matched by ItemIDTag *and* CustomData (refine/star/cards ride in CustomData), and CustomData is
--     TEXT, like CharInventoryItems.CustomData, with '' for "no custom data" so it has no NULLs;
--   * a stored row always has a positive quantity.
-- The lookup index uses md5(CustomData) so a long CustomData cannot exceed the btree row limit.
--
-- Guild.StorageVersion goes up by one with every transfer, under the guild row lock, so storage snapshots sent to
-- the members can be put in commit order.
--
-- A transfer is refused while a zone server may hold the character, and it replaces the character's owner token with
-- one nobody holds (CharacterOwners, creating the row if needed), so an older copy's bag cannot be saved over it. That
-- needs no column here. An earlier draft of this script added Characters.BagSaveNeedsRevision for the same purpose;
-- nothing reads it any more, so it is dropped where that draft ran.
--
-- Characters.GuildStorageTransferSeq counts the character's committed transfers. A character restore compares the
-- backup's count with the live one and refuses when a transfer committed after the backup: putting the bag back would
-- re-mint a deposit (the items are still in storage) or erase a withdrawal (storage was already debited). It is a
-- column on the character, not the receipts, because receipts are pruned and a backup can be older than that.
--
-- GuildStorageTransferReceipts holds one row per committed transfer, keyed by the caller's account and the TransferID
-- the client chose, written in the transfer's transaction. A retry of the same TransferID (a lost response, a passed
-- deadline) finds it and moves nothing; a different request under that ID is refused, and so is the same request for
-- another character of the account, since a session can switch characters before it retries. The receipt outlives its
-- character for the same reason. RequestDigest is the SHA-256 of the guild, direction and normalized stacks. Receipts
-- older than 7 days are pruned per account by that account's later transfers.
--
-- Nothing wrote GuildStorage before this change, so there is no data to carry over; the statements below still
-- keep any existing rows. Idempotent: safe to run more than once, and on a database that ran the earlier draft of
-- this change (GuildStorageTransfers_2026-11-11.sql, never on main).

ALTER TABLE GuildStorage ALTER COLUMN CustomData TYPE TEXT;
UPDATE GuildStorage SET CustomData = '' WHERE CustomData IS NULL;
ALTER TABLE GuildStorage ALTER COLUMN CustomData SET DEFAULT '';
ALTER TABLE GuildStorage ALTER COLUMN CustomData SET NOT NULL;

DELETE FROM GuildStorage WHERE Quantity <= 0;
ALTER TABLE GuildStorage DROP CONSTRAINT IF EXISTS CK_GuildStorage_Quantity;
ALTER TABLE GuildStorage ADD CONSTRAINT CK_GuildStorage_Quantity CHECK (Quantity > 0);

ALTER TABLE GuildStorage DROP CONSTRAINT IF EXISTS guildstorage_pkey;
ALTER TABLE GuildStorage DROP CONSTRAINT IF EXISTS PK_GuildStorage;
ALTER TABLE GuildStorage ADD COLUMN IF NOT EXISTS GuildStorageID BIGINT GENERATED ALWAYS AS IDENTITY;
ALTER TABLE GuildStorage ADD CONSTRAINT PK_GuildStorage PRIMARY KEY (GuildStorageID);

ALTER TABLE GuildStorage ADD COLUMN IF NOT EXISTS InstanceId UUID NULL;

ALTER TABLE GuildStorage ADD COLUMN IF NOT EXISTS SourceStackQuantity INT NULL;
UPDATE GuildStorage SET SourceStackQuantity = Quantity WHERE SourceStackQuantity IS NULL OR SourceStackQuantity < Quantity;
ALTER TABLE GuildStorage ALTER COLUMN SourceStackQuantity SET NOT NULL;
ALTER TABLE GuildStorage DROP CONSTRAINT IF EXISTS CK_GuildStorage_SourceStackQuantity;
ALTER TABLE GuildStorage ADD CONSTRAINT CK_GuildStorage_SourceStackQuantity CHECK (SourceStackQuantity >= Quantity);

-- One row per stored stack, so the lookup key is no longer unique.
DROP INDEX IF EXISTS UX_GuildStorage_Stack;
CREATE INDEX IF NOT EXISTS IX_GuildStorage_Stack
    ON GuildStorage (CustomerGUID, GuildID, ItemIDTag, md5(CustomData));

ALTER TABLE Guild ADD COLUMN IF NOT EXISTS StorageVersion BIGINT NOT NULL DEFAULT 0;

ALTER TABLE Characters DROP COLUMN IF EXISTS BagSaveNeedsRevision;

ALTER TABLE Characters ADD COLUMN IF NOT EXISTS GuildStorageTransferSeq BIGINT NOT NULL DEFAULT 0;

-- An earlier draft of this script, never on main, keyed the receipts by character. Only that draft's transfers wrote them.
DO $$
BEGIN
    IF to_regclass('public.guildstoragetransferreceipts') IS NOT NULL
        AND NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = 'public'
            AND table_name = 'guildstoragetransferreceipts' AND column_name = 'userguid') THEN
        DROP TABLE GuildStorageTransferReceipts;
    END IF;
END $$;

CREATE TABLE IF NOT EXISTS GuildStorageTransferReceipts
(
    CustomerGUID    UUID        NOT NULL,
    UserGUID        UUID        NOT NULL,
    TransferID      UUID        NOT NULL,
    CharacterID     INT         NOT NULL,
    RequestDigest   TEXT        NOT NULL,
    GuildID         INT         NOT NULL,
    StorageVersion  BIGINT      NOT NULL,
    EconomyRevision BIGINT      NOT NULL,
    CreatedAt       TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    CONSTRAINT PK_GuildStorageTransferReceipts PRIMARY KEY (CustomerGUID, UserGUID, TransferID),
    CONSTRAINT FK_GuildStorageTransferReceipts_Users FOREIGN KEY (UserGUID)
        REFERENCES Users (UserGUID) ON DELETE CASCADE
);
