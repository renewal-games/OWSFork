using OWSData.Models.Composites;
using OWSData.Models.StoredProcs;
using OWSData.Repositories.Interfaces;
using OWSShared.Interfaces;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace OWSCharacterPersistence.Requests.Characters
{
    // A reward the player may claim once (a finished quest's items, a dialogue item, the tutorial starter weapon): the bag
    // with the reward, the quest rows it finishes or records (none for a plain dialogue item) and the custom data field
    // that holds the claim are saved together or not at all.
    public class CommitRewardClaimRequest : IOwnedCharacterWrite
    {
        public string CharacterName { get; set; }
        public Guid? OwnerToken { get; set; }
        string IOwnedCharacterWrite.OwnedCharacterName => CharacterName;

        // Chosen by the zone server per claim and sent again unchanged on a retry.
        public Guid OperationId { get; set; }

        public long? ExpectedRevision { get; set; }

        // Same counter and contract as UpdateCharacterInventoryRequest.SaveSeq, except that a superseded claim is refused.
        public long? SaveSeq { get; set; }

        public IEnumerable<UpdateCharacterInventory> Inventory { get; set; }

        public IEnumerable<UpdateCharacterQuest> CharacterQuests { get; set; }

        public string CustomFieldName { get; set; }

        public string FieldValue { get; set; }

        private Guid customerGUID;
        private ICharactersRepository charactersRepository;

        public void SetData(ICharactersRepository charactersRepository, IHeaderCustomerGUID customerGuid)
        {
            this.charactersRepository = charactersRepository;
            customerGUID = customerGuid.CustomerGUID;
        }

        public async Task<UpdateCharacterDataResponse> Handle()
        {
            try
            {
                long? expectedRevision = ExpectedRevision >= 0 ? ExpectedRevision : null;
                long? saveSeq = SaveSeq > 0 ? SaveSeq : null;
                return await charactersRepository.CommitRewardClaim(customerGUID, CharacterName, OperationId,
                    Inventory, CharacterQuests, CustomFieldName, FieldValue, OwnerToken, expectedRevision, saveSeq);
            }
            catch (Exception ex)
            {
                // "error" is not a refusal: the claim may have committed, so the caller sends the same OperationId again.
                return new UpdateCharacterDataResponse
                {
                    Success = false,
                    ErrorMessage = ex.Message,
                    ReasonCode = "error"
                };
            }
        }
    }
}
