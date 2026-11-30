namespace OWSData.Models.Composites
{
    /// <summary>
    /// The Samsara zone server's bag, for backend writes that change a bag outside the zone server (guild storage).
    /// The zone server gives every character UInventoryComponent::CurrentUnlockedInventorySlots bag slots
    /// (InventoryComponent.h, 100, never changed per character) and persists equipped items at
    /// SSConstants::EquipmentPersistSlotBase (1000) and up. It never reads CharInventory.InventorySize, which character
    /// creation still seeds with the legacy 16, so that column is not the bag's size. Change these with the zone server.
    /// </summary>
    public static class BagLayout
    {
        /// <summary>Bag slots are 0 to BagSlots - 1. The zone server places a row outside them in any free slot.</summary>
        public const int BagSlots = 100;

        /// <summary>Rows at or above this slot are equipped items, never bag contents.</summary>
        public const int EquipmentSlotBase = 1000;
    }
}
