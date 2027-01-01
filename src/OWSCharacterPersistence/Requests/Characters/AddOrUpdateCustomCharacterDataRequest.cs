using OWSData.Models.StoredProcs;
using OWSData.Repositories.Interfaces;
using OWSShared.Interfaces;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace OWSCharacterPersistence.Requests.Characters
{
    public class AddOrUpdateCustomDataRequest : IOwnedCharacterWrite
    {
        public AddOrUpdateCustomCharacterData addOrUpdateCustomCharacterData { get; set; }
        public Guid? OwnerToken { get; set; }
        // Order of this owner's saves of the same field, see UpdateCharacterStatsRequest.SaveSeq.
        public long? SaveSeq { get; set; }
        string IOwnedCharacterWrite.OwnedCharacterName => addOrUpdateCustomCharacterData?.CharacterName;

        private Guid customerGUID;
        private ICharactersRepository charactersRepository;

        public void SetData(ICharactersRepository charactersRepository, IHeaderCustomerGUID customerGuid)
        {
            this.charactersRepository = charactersRepository;
            customerGUID = customerGuid.CustomerGUID;
        }

        // Null when written, superseded or the character is unknown; "stale_owner" when the owner check refused the write.
        public async Task<string> Handle()
        {
            string refusal = await charactersRepository.AddOrUpdateOwnedCustomCharacterData(customerGUID, addOrUpdateCustomCharacterData, OwnerToken, SaveSeq > 0 ? SaveSeq : null);

            return refusal == "stale_owner" ? refusal : null;
        }
    }
}