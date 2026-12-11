using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using OWSData.Models.Composites;

namespace OWSData.Repositories.Interfaces
{
    /// <summary>
    /// One owning session per character (Postgres only): the zone server claims a character with a join ticket and
    /// gets the token its saves must carry.
    /// </summary>
    public interface ICharacterOwnersRepository
    {
        // sequencedSaves fixes how the new token's stats, quest and ability saves are ordered, for the token's whole life
        // (issue #247): true, by the SaveSequence every one of them must then carry (a save without one is refused with
        // "save_sequence_required"); false, by when CharacterPersistence received them, and a SaveSequence is not used.
        // Pass true only once every writer of those saves on the zone server sends SaveSequence.
        Task<ClaimCharacterResult> ClaimWithTicket(Guid customerGUID, Guid ticketGUID, int mapInstanceID, bool sequencedSaves = false);
        Task<ClaimCharacterResult> ClaimByName(Guid customerGUID, string characterName, int mapInstanceID, bool sequencedSaves = false);
        Task<CancelJoinTicketResult> CancelTicket(Guid customerGUID, Guid ticketGUID);
        Task<List<StaleCharacterOwner>> GetStaleOwners(Guid customerGUID, IEnumerable<CharacterOwnerCheck> owners);
        // True when the character has an owner and ownerToken is not it. A character with no owner row is not stale.
        // The owner a running handover replaced still writes, unless allowPreviousOwner is false.
        Task<bool> IsStaleOwnerWrite(Guid customerGUID, string characterName, Guid? ownerToken, bool allowPreviousOwner = true);
        Task<bool> IsStaleOwnerWrite(Guid customerGUID, int characterID, Guid? ownerToken);
        // The owner logged out: a login right after it needs no handover.
        Task EndOwnerSession(Guid customerGUID, string characterName, Guid? ownerToken);
    }
}
