namespace OWSData.Models.Composites
{
    public class UpdateCharacterDataResponse : SuccessAndErrorMessage
    {
        // The inventory half's UpdateCharacterInventoryResponse fields, so a caller that sent
        // ExpectedRevision can adopt the bumped revision (or resync on "stale_revision") exactly as it
        // would from UpdateCharacterInventory. 0 when the inventory write was not attempted.
        public long NewEconomyRevision { get; set; }

        // "" on success. "stale_owner" when the owner token no longer owns the character (nothing was written),
        // "stale_zone" when another zone instance owns the character (nothing was written),
        // "bad_request" when a section is missing or the character does not exist, "no_inventory" when the
        // character has no CharInventory row and "multiple_inventories" when it has more than one, which the
        // whole-bag save does not support (nothing was written either way). "stale_revision" / "revision_required"
        // when the economy revision guard refused the bag: quests and stats were still saved, unless superseded.
        // "superseded", with Success true, when the request sent a SaveSeq and a newer bag is already stored
        // (see UpdateCharacterInventoryResponse), so the bag was skipped. Quests and stats are ordered on their
        // own (Characters.ProgressSaveSeq), whatever this code says: they are skipped when the owner that replaced this
        // one saved them, or when the request has no owner token and a higher SaveSeq saved them, and saved otherwise,
        // except for a quest a newer reward claim wrote (CharQuests.ClaimSaveSeq), which keeps the claim's journal,
        // and a single quest or stat that a newer save already wrote (ICharactersRepository.UpdateCharacterData).
        // A token claimed with SequencedSaves has only the last of these, by SaveSequence, for its quests and stats.
        // "save_sequence_required" when a token claimed with SequencedSaves sent no SaveSequence (nothing was written).
        public string ReasonCode { get; set; } = "";

        // As UpdateCharacterInventoryResponse.InventorySaveSeq, for the bag half.
        public long InventorySaveSeq { get; set; }
    }
}
